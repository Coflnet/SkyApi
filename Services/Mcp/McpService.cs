using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services.Ai;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>What the search and execute tools do.</summary>
public class McpService
{
    private const int MaxFunctionResults = 12;
    private const int MaxDocResults = 4;
    private const int MaxDocLength = 700;

    private readonly McpCatalog catalog;
    private readonly McpSandbox sandbox;
    private readonly McpGuard guard;
    private readonly IServiceScopeFactory scopes;
    private readonly ILogger<McpService> logger;

    /// <summary>Creates a new instance.</summary>
    public McpService(McpCatalog catalog, McpSandbox sandbox, McpGuard guard, IServiceScopeFactory scopes, ILogger<McpService> logger)
    {
        this.catalog = catalog;
        this.sandbox = sandbox;
        this.guard = guard;
        this.scopes = scopes;
        this.logger = logger;
    }

    /// <summary>Function reference and documentation matching the query, as compact text.</summary>
    public async Task<string> Search(McpPrincipal principal, string query, CancellationToken cancellationToken)
    {
        await guard.CountCall(principal.User.Id);
        var stopwatch = Stopwatch.StartNew();
        var words = Words(query);
        var matching = catalog.All
            .Select(f => (function: f, score: Score(f, words)))
            .Where(m => words.Count == 0 || m.score > 0)
            .OrderByDescending(m => m.score)
            .Take(words.Count == 0 ? int.MaxValue : MaxFunctionResults)
            .Select(m => m.function)
            .ToList();

        var text = new StringBuilder();
        var allowed = matching.Where(f => principal.Allows(f.Group)).ToList();
        var locked = matching.Where(f => !principal.Allows(f.Group)).ToList();
        if (allowed.Count > 0)
        {
            text.AppendLine("## Functions for execute");
            foreach (var function in allowed)
            {
                text.AppendLine($"- {function.Signature}");
                text.AppendLine($"  {function.Description}");
                text.AppendLine($"  Returns: {function.Returns}{(function.Access == null ? "" : $" | Needs: {function.Access}")}");
            }
        }
        if (locked.Count > 0)
        {
            text.AppendLine("## Turned off for this client (the user can enable them in the MCP settings on sky.coflnet.com)");
            foreach (var group in locked.GroupBy(f => f.Group))
                text.AppendLine($"- {group.Key}: {string.Join(", ", group.Select(f => f.Name))}");
        }

        if (words.Count > 0)
        {
            var docs = await SearchDocs(query, cancellationToken);
            if (docs.Count > 0)
            {
                text.AppendLine("## Documentation");
                foreach (var doc in docs)
                {
                    var content = doc.Content.Length > MaxDocLength ? doc.Content[..MaxDocLength] + "…" : doc.Content;
                    text.AppendLine($"### {doc.Title} ({doc.Url})");
                    text.AppendLine(content.Trim());
                }
            }
        }
        if (text.Length == 0)
            text.AppendLine("Nothing found, search with other words or with an empty query to list all functions.");

        await LogQuietly(principal, new McpActivity(DateTime.UtcNow, principal.ClientId, "search", new(), stopwatch.ElapsedMilliseconds, null));
        return text.ToString();
    }

    /// <summary>Runs an agent script for the user.</summary>
    public async Task<McpExecuteResult> Execute(McpPrincipal principal, string code, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new CoflnetException("invalid_argument", "code is empty");
        await guard.CountCall(principal.User.Id);
        await using var _ = await guard.LockExecute(principal.User.Id);
        using var scope = scopes.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<TokenService>().CreateToken(principal.User.Email
            ?? throw new CoflnetException("no_email", "Your account has no email address, log in on sky.coflnet.com once"));
        var call = new McpCall(principal, scope.ServiceProvider, token, cancellationToken);
        var result = await sandbox.Run(call, code);
        await LogQuietly(principal, new McpActivity(DateTime.UtcNow, principal.ClientId, "execute",
            McpGuard.Summarize(result.Functions), (long)result.Duration.TotalMilliseconds, result.Error));
        return result;
    }

    /// <summary>Execute tool description listing the functions this client may call.</summary>
    public string DescribeExecute(McpPrincipal principal)
    {
        var text = new StringBuilder("""
            Run JavaScript against SkyCofl's Hypixel SkyBlock data (prices, auctions, bazaar, flips). The code is the body of an async function:
            call the functions below directly (they are synchronous), filter and combine the data inside the script, and `return` only what you need.
            The result is JSON, cut off after 16000 characters. One script may make 50 calls and run 25 seconds, console.log lines are returned too.
            Failed calls throw an Error with a code, e.g. premium_required.
            Use the search tool for returned fields, needed tiers, filter names and documentation.
            Example: const [item] = items.search('hyperion'); return prices.summary(item.id, { Rarity: 'LEGENDARY' });
            Available functions:
            """);
        text.AppendLine();
        foreach (var function in catalog.All.Where(f => principal.Allows(f.Group)))
            text.AppendLine($"- {function.Signature}");
        return text.ToString();
    }

    private async Task<IReadOnlyList<Models.Ai.KnowledgeResult>> SearchDocs(string query, CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var knowledge = scope.ServiceProvider.GetRequiredService<KnowledgeService>();
            var results = await knowledge.SearchAsync(query, null, MaxDocResults + 4, cancellationToken);
            // raw api endpoints are not callable from execute, the functions replace them
            return results.Where(r => r.Source != "api").Take(MaxDocResults).ToList();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "MCP documentation search failed");
            return [];
        }
    }

    private async Task LogQuietly(McpPrincipal principal, McpActivity activity)
    {
        try
        {
            await guard.Log(principal.User.Id, activity);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not write MCP activity of user {UserId}", principal.User.Id);
        }
    }

    internal static List<string> Words(string query)
        => (query ?? "").ToLowerInvariant().Split(new[] { ' ', ',', '.', '(', ')', '?', '!', '\'', '"' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 1).Distinct().ToList();

    internal static int Score(McpFunction function, List<string> words)
    {
        var name = function.Name.ToLowerInvariant();
        var text = (function.Description + " " + string.Join(' ', function.Keywords)).ToLowerInvariant();
        return words.Sum(w => (name.Contains(w) ? 3 : 0) + (text.Contains(w) ? 1 : 0));
    }
}
