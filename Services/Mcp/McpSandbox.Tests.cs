using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mcp;

#pragma warning disable CS1591
public class McpSandboxTests
{
    private static readonly GoogleUser User = new() { Id = 7, Email = "flipper@example.com" };

    [Test]
    public async Task Returns_what_the_script_returns_as_json()
    {
        var result = await Run("const p = prices.summary('HYPERION', { Rarity: 'EPIC' }); return { tag: p.tag, filters: p.filters, sum: 1 + 2 };");

        Assert.That(result.Error, Is.Null);
        var output = JObject.Parse(result.Output);
        Assert.That(output["tag"]!.Value<string>(), Is.EqualTo("HYPERION"));
        Assert.That(output["filters"]!["Rarity"]!.Value<string>(), Is.EqualTo("EPIC"));
        Assert.That(output["sum"]!.Value<int>(), Is.EqualTo(3));
        Assert.That(result.Functions, Is.EqualTo(new[] { "prices.summary" }));
    }

    [Test]
    public async Task Await_and_undefined_results_work()
    {
        var result = await Run("await Promise.resolve(1);");
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Output, Is.EqualTo("null"));
    }

    [Test]
    public async Task Function_errors_become_catchable_errors_with_their_code()
    {
        var result = await Run("try { premium.only(); } catch (e) { return e.code + ': ' + e.message; }");
        Assert.That(result.Output, Is.EqualTo("\"premium_required: needs premium\""));
    }

    [Test]
    public async Task Uncaught_errors_point_to_the_agents_line()
    {
        var result = await Run("const a = 1;\nthrow new Error('broken');");
        Assert.That(result.Output, Is.Null);
        Assert.That(result.Error, Does.Contain("broken").And.Contain("line 2"));
    }

    [Test]
    public async Task Functions_of_groups_the_client_lacks_do_not_exist()
    {
        var result = await Run("return typeof me;");
        Assert.That(result.Output, Is.EqualTo("\"undefined\""));
    }

    [Test]
    public async Task Calling_a_locked_function_directly_is_refused()
    {
        var result = await Run("return JSON.parse(__call('me.account', '[]')).error.code;");
        Assert.That(result.Output, Is.EqualTo("\"permission_missing\""));
    }

    [Test]
    public async Task Locked_functions_exist_once_the_group_is_granted()
    {
        var result = await Run("return me.account().id;", McpGroups.Account);
        Assert.That(result.Output, Is.EqualTo("7"));
    }

    [Test]
    public async Task Scripts_can_not_reach_dotnet()
    {
        var result = await Run("""
            const p = prices.summary('X');
            return [typeof System, typeof importNamespace, typeof clrHelper, Object.getPrototypeOf(p) === Object.prototype];
            """);
        Assert.That(result.Output, Is.EqualTo("[\"undefined\",\"undefined\",\"undefined\",true]"));
    }

    [Test]
    public async Task Namespaces_are_frozen()
    {
        var result = await Run("prices.summary = () => 1; return 0;");
        Assert.That(result.Error, Does.Contain("read only").Or.Contain("read-only").Or.Contain("Cannot assign"));
    }

    [Test]
    public async Task At_most_fifty_calls_per_script()
    {
        var result = await Run("let n = 0; try { for (;;) { prices.summary('X'); n++; } } catch (e) { return [n, e.code]; }");
        Assert.That(result.Output, Is.EqualTo($"[{McpCall.MaxCalls},\"too_many_calls\"]"));
    }

    [Test]
    public async Task Endless_loops_are_stopped()
    {
        var result = await Run("while (true) {}");
        Assert.That(result.Output, Is.Null);
        Assert.That(result.Error, Does.Contain("stopped"));
    }

    [Test]
    public async Task Long_output_is_cut_off_with_a_hint()
    {
        var result = await Run("return 'x'.repeat(20000);");
        Assert.That(result.Output.Length, Is.LessThan(McpSandbox.MaxOutputLength + 200));
        Assert.That(result.Output, Does.Contain("cut off"));
    }

    [Test]
    public async Task Console_log_lines_are_returned()
    {
        var result = await Run("console.log('hi', { a: 1 }); return 1;");
        Assert.That(result.Logs, Is.EqualTo(new[] { "hi {\"a\":1}" }));
    }

    [Test]
    public void Action_results_are_unwrapped()
    {
        Assert.That(McpSandbox.Unwrap(new ActionResult<int>(5)), Is.EqualTo(5));
        Assert.That(McpSandbox.Unwrap(new ActionResult<string>(new OkObjectResult("ok"))), Is.EqualTo("ok"));
        var error = Assert.Throws<CoflnetException>(() => McpSandbox.Unwrap(new NotFoundObjectResult("auction not found")));
        Assert.That(error.Message, Is.EqualTo("auction not found"));
    }

    /// <summary>The function calls the real controller, so its own premium check decides, with the token of the calling user.</summary>
    [TestCase("plus-token", null)]
    [TestCase("premium-token", "no_premium_plus")]
    public async Task Controller_paywalls_apply_with_the_users_token(string token, string expectedError)
    {
        var services = new ServiceCollection()
            .AddSingleton<PremiumTierService>(new TokenTierService())
            .AddSingleton<ILeaderboardService>(new FakeLeaderboard())
            .BuildServiceProvider();
        var leaderboard = new McpCatalog().Get("leaderboard.profit");
        var sandbox = new McpSandbox(new McpCatalog(new[] { leaderboard }), Options.Create(new MvcNewtonsoftJsonOptions()), NullLogger<McpSandbox>.Instance);
        var call = new McpCall(Principal(), services, token, CancellationToken.None);

        var result = await sandbox.Run(call, "try { return leaderboard.profit(0).length; } catch (e) { return e.code; }");

        Assert.That(result.Output, Is.EqualTo(expectedError == null ? "1" : $"\"{expectedError}\""));
    }

    [Test]
    public void Search_scores_names_above_descriptions()
    {
        var catalog = new McpCatalog();
        var words = McpService.Words("craft flips?");
        var best = catalog.All.OrderByDescending(f => McpService.Score(f, words)).First();
        Assert.That(best.Name, Is.EqualTo("crafts.profitable"));
    }

    private static Task<McpExecuteResult> Run(string code, params string[] groups)
    {
        var catalog = new McpCatalog(new[]
        {
            new McpFunction("prices.summary", McpGroups.Market, "prices.summary(tag)", "", "", null,
                (_, a) => Task.FromResult<object>(new { tag = a.String(0, "tag"), filters = a.StringMap(1) })),
            new McpFunction("premium.only", McpGroups.Market, "premium.only()", "", "", "premium",
                (_, _) => throw new CoflnetException("premium_required", "needs premium")),
            new McpFunction("me.account", McpGroups.Account, "me.account()", "", "", null,
                (call, _) => Task.FromResult<object>(new { id = call.Principal.User.Id })),
        });
        var sandbox = new McpSandbox(catalog, Options.Create(new MvcNewtonsoftJsonOptions()), NullLogger<McpSandbox>.Instance);
        var call = new McpCall(Principal(groups), new ServiceCollection().BuildServiceProvider(), "token", CancellationToken.None);
        return sandbox.Run(call, code);
    }

    private static McpPrincipal Principal(params string[] groups)
        => new(User, "premium", "api-key:test", new HashSet<string>(groups));

    /// <summary>Owns premium plus only for one token, like the real service it reads the GoogleToken header.</summary>
    private sealed class TokenTierService() : PremiumTierService(null, null)
    {
        public override Task<bool> HasPremiumPlus(ControllerBase controller)
            => Task.FromResult(controller.Request.Headers["GoogleToken"] == "plus-token");
    }

    private sealed class FakeLeaderboard : ILeaderboardService
    {
        public Task<IEnumerable<LeaderboardService.LeaderboardEntry>> GetTopFlippers(
            string boardName = "sky-flipers", DateTime weekStartDate = default, int page = 0, int count = 10)
            => Task.FromResult<IEnumerable<LeaderboardService.LeaderboardEntry>>([new() { PlayerId = "uuid", PlayerName = "name", Score = 1 }]);

        public Task HideAccount(string userId, string accountId, DateTime expiresAt) => Task.CompletedTask;

        public Task UnHideAccount(string userId, string accountId) => Task.CompletedTask;
    }
}
