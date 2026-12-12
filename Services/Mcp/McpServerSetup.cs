using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Registers the SkyCofl MCP server at <see cref="Path"/>.</summary>
public static class McpServerSetup
{
    /// <summary>Where the MCP endpoint is served.</summary>
    public const string Path = "/api/mcp";

    private const string Instructions = """
        SkyCofl (sky.coflnet.com) data for Hypixel SkyBlock: item prices, auctions, bazaar, flips and the user's own account.
        Work in few calls: use search to look up functions and docs, then do the whole task in one execute script and return only the result.
        Everything runs as the connected user with their Premium tier, nothing here can act inside the game.
        """;

    /// <summary>Adds the MCP services.</summary>
    public static IServiceCollection AddSkyMcp(this IServiceCollection services)
    {
        services.AddSingleton<McpCatalog>();
        services.AddSingleton<McpSandbox>();
        services.AddSingleton<McpGuard>();
        services.AddSingleton<McpService>();
        services.AddSingleton<McpSettingsStore>();
        services.AddSingleton<IMcpKeyValueStore, RedisMcpKeyValueStore>();
        services.AddSingleton<McpOAuthService>();
        services.AddScoped<McpAuthenticator>();
        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "skycofl", Version = "1.0.0" };
                options.ServerInstructions = Instructions;
            })
            .WithHttpTransport(options =>
            {
                // every request is authenticated on its own, nothing is kept between requests
                options.Stateless = true;
                options.ConfigureSessionOptions = (context, serverOptions, _) =>
                {
                    var principal = context.Items[McpPrincipal.ItemKey] as McpPrincipal
                        ?? throw new InvalidOperationException("MCP request without principal");
                    var mcp = context.RequestServices.GetRequiredService<McpService>();
                    serverOptions.ToolCollection.Clear();
                    serverOptions.ToolCollection.Add(CreateSearchTool(mcp, principal));
                    serverOptions.ToolCollection.Add(CreateExecuteTool(mcp, principal));
                    return Task.CompletedTask;
                };
            })
            // placeholders so the tools capability is announced, replaced per request above
            .WithTools(new[] { CreateSearchTool(null, null), CreateExecuteTool(null, null) });
        return services;
    }

    /// <summary>Authenticates MCP requests and maps the endpoint.</summary>
    public static void UseSkyMcpAuthentication(this IApplicationBuilder app)
    {
        app.UseWhen(IsMcpRequest, branch => branch.Use(async (context, next) =>
        {
            try
            {
                var authenticator = context.RequestServices.GetRequiredService<McpAuthenticator>();
                context.Items[McpPrincipal.ItemKey] = await authenticator.Authenticate(context);
            }
            catch (McpAuthException e)
            {
                context.Response.StatusCode = e.StatusCode;
                if (e.StatusCode == 401)
                {
                    // tells MCP clients where to find the OAuth login (RFC 9728)
                    var metadata = context.RequestServices.GetRequiredService<McpOAuthService>().ResourceMetadataUrl;
                    var error = e.Code == "invalid_token" ? "error=\"invalid_token\", " : "";
                    context.Response.Headers.WWWAuthenticate = $"Bearer {error}resource_metadata=\"{metadata}\"";
                }
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(JsonConvert.SerializeObject(new { error = e.Code, message = e.Message }));
                return;
            }
            await next();
        }));
    }

    /// <summary>Maps the MCP endpoint, if <see cref="AddSkyMcp"/> registered it (test hosts often don't).</summary>
    public static void MapSkyMcp(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints.ServiceProvider.GetService<McpService>() == null)
            return;
        endpoints.MapMcp(Path);
    }

    /// <summary>Whether the request goes to the MCP endpoint itself, not to its login or settings below it.</summary>
    public static bool IsMcpRequest(HttpContext context)
    {
        var path = context.Request.Path;
        return path.StartsWithSegments(Path, out var rest)
            && !rest.StartsWithSegments("/oauth") && !rest.StartsWithSegments("/settings") && !rest.StartsWithSegments("/.well-known");
    }

    /// <summary>
    /// Whether AI providers call this path from their servers, those requests skip the per IP limits and the scraping ban
    /// because many users share the provider's addresses. The MCP endpoint has its own per user limit, registration a per IP one.
    /// </summary>
    public static bool IsCalledByAiProviders(HttpContext context)
    {
        var path = context.Request.Path;
        return IsMcpRequest(context)
            || path.StartsWithSegments(Path + "/.well-known")
            || path.StartsWithSegments(Path + "/oauth/register")
            || path.StartsWithSegments(Path + "/oauth/token")
            || path.StartsWithSegments("/.well-known/oauth-protected-resource")
            || path.StartsWithSegments("/.well-known/oauth-authorization-server");
    }

    private static McpServerTool CreateSearchTool(McpService mcp, McpPrincipal principal)
        => McpServerTool.Create(
            async ([Description("Words describing what you need, e.g. 'craft flips' or 'pet level filter'. Empty lists all functions.")] string query,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    return Text(await mcp.Search(principal, query, cancellationToken));
                }
                catch (CoflnetException e)
                {
                    return Text($"Error {e.Slug}: {e.Message}", true);
                }
            },
            new McpServerToolCreateOptions
            {
                Name = "search",
                Title = "Search SkyCofl functions and docs",
                Description = "Look up the functions you can call in execute (signature, returned fields, needed tier) and SkyCofl documentation (wiki, flip filters, guides). Use it before execute when unsure about names, fields or filters.",
                ReadOnly = true,
                Idempotent = true,
                OpenWorld = false,
            });

    private static McpServerTool CreateExecuteTool(McpService mcp, McpPrincipal principal)
        => McpServerTool.Create(
            async ([Description("JavaScript body of an async function, ending with return <result>")] string code,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    var result = await mcp.Execute(principal, code, cancellationToken);
                    var logs = result.Logs.Count == 0 ? "" : "\nconsole.log:\n" + string.Join('\n', result.Logs);
                    return result.Error == null
                        ? Text(result.Output + logs)
                        : Text($"Error: {result.Error}{logs}", true);
                }
                catch (CoflnetException e)
                {
                    return Text($"Error {e.Slug}: {e.Message}", true);
                }
            },
            new McpServerToolCreateOptions
            {
                Name = "execute",
                Title = "Run a SkyCofl script",
                Description = principal == null ? "Run JavaScript against SkyCofl data." : mcp.DescribeExecute(principal),
                // read only for now, write functions come with their own permission groups
                ReadOnly = true,
                OpenWorld = false,
            });

    private static CallToolResult Text(string text, bool isError = false)
        => new() { Content = [new TextContentBlock { Text = text }], IsError = isError };
}
