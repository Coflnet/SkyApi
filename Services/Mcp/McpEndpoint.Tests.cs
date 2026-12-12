using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mcp;

#pragma warning disable CS1591
/// <summary>Talks MCP over http to the real endpoint, only authentication, limits and functions are faked.</summary>
public class McpEndpointTests
{
    private WebApplication app;
    private HttpClient client;

    [OneTimeSetUp]
    public async Task Start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string> { ["JWT_SECRET"] = "test-secret-test-secret-test-secret" });
        builder.Services.AddControllers().AddNewtonsoftJson();
        builder.Services.AddSkyMcp();
        builder.Services.AddSingleton<TokenService>();
        builder.Services.AddSingleton<IMcpKeyValueStore, MemoryMcpKeyValueStore>();
        builder.Services.AddSingleton(new McpSettingsStore(null, new MemoryMcpKeyValueStore()));
        builder.Services.AddScoped<McpAuthenticator, FakeAuthenticator>();
        builder.Services.AddSingleton<McpGuard>(new NoLimits());
        builder.Services.AddSingleton(new McpCatalog(new[]
        {
            new McpFunction("prices.summary", McpGroups.Market, "prices.summary(tag: string)", "price", "{ tag }", null,
                (_, a) => Task.FromResult<object>(new { tag = a.String(0, "tag") })),
            new McpFunction("me.account", McpGroups.Account, "me.account()", "account", "{ id }", null,
                (call, _) => Task.FromResult<object>(new { id = call.Principal.User.Id })),
        }));
        app = builder.Build();
        app.UseRouting();
        app.UseSkyMcpAuthentication();
        app.UseEndpoints(endpoints => endpoints.MapSkyMcp());
        await app.StartAsync();
        client = app.GetTestClient();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client.Dispose();
        await app.DisposeAsync();
    }

    [Test]
    public async Task Requests_without_a_valid_key_are_refused()
    {
        using var response = await Post(null, "tools/list", new JObject());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(JObject.Parse(await response.Content.ReadAsStringAsync())["error"]!.Value<string>(), Is.EqualTo("unauthorized"));
    }

    [Test]
    public async Task Tool_list_describes_only_the_functions_of_this_client()
    {
        var market = await Rpc("market-key", "tools/list", new JObject());
        var full = await Rpc("account-key", "tools/list", new JObject());

        Assert.That(market["tools"]!.Select(t => t["name"]!.Value<string>()), Is.EquivalentTo(new[] { "search", "execute" }));
        var marketExecute = Describe(market, "execute");
        Assert.That(marketExecute, Does.Contain("prices.summary(tag: string)").And.Not.Contain("me.account"));
        Assert.That(Describe(full, "execute"), Does.Contain("me.account()"));
    }

    [Test]
    public async Task Execute_runs_the_script_as_the_calling_user()
    {
        var result = await Rpc("account-key", "tools/call", new JObject
        {
            ["name"] = "execute",
            ["arguments"] = new JObject { ["code"] = "return [prices.summary('HYPERION').tag, me.account().id];" }
        });

        Assert.That(result["isError"]?.Value<bool>() ?? false, Is.False);
        Assert.That(result["content"]![0]!["text"]!.Value<string>(), Is.EqualTo("[\"HYPERION\",42]"));
    }

    [Test]
    public async Task Script_errors_are_tool_errors()
    {
        var result = await Rpc("market-key", "tools/call", new JObject
        {
            ["name"] = "execute",
            ["arguments"] = new JObject { ["code"] = "return me.account();" }
        });

        Assert.That(result["isError"]!.Value<bool>(), Is.True);
        Assert.That(result["content"]![0]!["text"]!.Value<string>(), Does.Contain("me is not defined"));
    }

    [Test]
    public async Task Search_lists_locked_functions_separately()
    {
        var result = await Rpc("market-key", "tools/call", new JObject
        {
            ["name"] = "search",
            ["arguments"] = new JObject { ["query"] = "" }
        });

        var text = result["content"]![0]!["text"]!.Value<string>();
        Assert.That(text, Does.Contain("prices.summary(tag: string)").And.Contain("Turned off").And.Contain("account: me.account"));
    }

    private static string Describe(JObject list, string tool)
        => list["tools"]!.First(t => t["name"]!.Value<string>() == tool)["description"]!.Value<string>();

    private async Task<JObject> Rpc(string key, string method, JObject parameters)
    {
        using var response = await Post(key, method, parameters);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, body);
        // answered either as plain json or as a server sent event
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        var message = JObject.Parse(json);
        Assert.That(message["error"], Is.Null, json);
        return (JObject)message["result"];
    }

    private Task<HttpResponseMessage> Post(string key, string method, JObject parameters)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, McpServerSetup.Path)
        {
            Content = new StringContent(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters }.ToString(),
                Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (key != null)
            request.Headers.Add("X-Api-Key", key);
        return client.SendAsync(request);
    }

    private sealed class FakeAuthenticator() : McpAuthenticator(null, null, null, null)
    {
        public override Task<McpPrincipal> Authenticate(HttpContext context)
        {
            var groups = context.Request.Headers["X-Api-Key"].ToString() switch
            {
                "market-key" => new HashSet<string>(),
                "account-key" => new HashSet<string> { McpGroups.Account },
                _ => throw new McpAuthException(401, "unauthorized", "no key")
            };
            return Task.FromResult(new McpPrincipal(new GoogleUser { Id = 42, Email = "flipper@example.com" }, "premium", "api-key:test", groups));
        }
    }

    private sealed class NoLimits() : McpGuard(null)
    {
        public override Task CountCall(int userId) => Task.CompletedTask;
        public override Task<IAsyncDisposable> LockExecute(int userId) => Task.FromResult<IAsyncDisposable>(new Nothing());
        public override Task Log(int userId, McpActivity activity) => Task.CompletedTask;

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
