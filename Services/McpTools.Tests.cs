using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services;

#pragma warning disable CS1591
public class McpToolsTests
{
    private IHost host;
    private HttpClient http;
    private Mock<ICraftsApi> crafts;
    private Mock<PremiumTierService> tiers;
    private string token;
    private Dictionary<RedisKey, RedisValue> grants;

    [SetUp]
    public async Task Start()
    {
        grants = new();
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), When.Always))
            .ReturnsAsync((RedisKey key, RedisValue value, TimeSpan? _, When _) => grants.TryAdd(key, value));
        db.Setup(d => d.StringGetDeleteAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .ReturnsAsync((RedisKey key, CommandFlags _) => grants.Remove(key, out var value) ? value : RedisValue.Null);
        db.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .ReturnsAsync((RedisKey key, CommandFlags _) => grants.GetValueOrDefault(key));
        var redis = new Mock<IConnectionMultiplexer>(MockBehavior.Strict);
        redis.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        tiers = new Mock<PremiumTierService>(null!, null!);
        crafts = new Mock<ICraftsApi>(MockBehavior.Strict);
        var dbOptions = new DbContextOptionsBuilder<HypixelContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        host = await new HostBuilder().ConfigureWebHost(builder => builder
            .UseTestServer().UseContentRoot(Directory.GetCurrentDirectory())
            .UseSetting("REDIS_HOST", "localhost").UseSetting("PREMIUM_CLIENT_IDS", "mcp-test")
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new ConfigurationBuilder().AddJsonFile(Path.GetFullPath("appsettings.json")).Build()
                .AsEnumerable().Where(s => s.Key.EndsWith("_BASE_URL"))))
            .UseStartup<Startup>().ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.RemoveAll<HypixelContext>();
                services.AddScoped(_ => new HypixelContext(dbOptions));
                services.AddSingleton(redis.Object);
                services.AddSingleton(tiers.Object);
                services.AddSingleton(crafts.Object);
            })).StartAsync();
        http = host.GetTestClient();
        http.DefaultRequestHeaders.Add("X-ClientId", "mcp-test");

        using var scope = host.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<HypixelContext>();
        accounts.Users.Add(new GoogleUser { Id = 7, GoogleId = "test", Email = "test@example.org", CreatedAt = DateTime.UnixEpoch });
        await accounts.SaveChangesAsync();

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
        const string callback = "http://127.0.0.1:53687/oauth/callback";
        var oauth = scope.ServiceProvider.GetRequiredService<OAuthTokens>();
        var code = await oauth.IssueCode(7, null, callback, challenge, "read");
        token = (await oauth.Exchange(code, null, callback, verifier)).Value.Token;
    }

    [TearDown]
    public void Stop()
    {
        http?.Dispose();
        host?.Dispose();
    }

    [TestCase("X-Api-Key", "player-key")]
    [TestCase("Authorization", "Bearer website-session")]
    [TestCase("Authorization", "Bearer sky_oat_unknown")]
    [TestCase("GoogleToken", null)]
    public async Task InitializationRequiresOAuthBearer(string header, string value)
    {
        http.DefaultRequestHeaders.Add(header, value ?? token);
        Assert.That(await Initialize(), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task ExpiredGrantCannotCallToolsAfterInitialization()
    {
        await using var client = await Connect();
        grants.Clear();
        using var body = new StringContent("""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"craft_flips","arguments":{}}}
            """, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/api/mcp", body);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        crafts.VerifyNoOtherCalls();
    }

    [Test]
    public async Task RejectsUntrustedBrowserOriginEvenWithReadGrant()
    {
        http.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
        http.DefaultRequestHeaders.Add("Origin", "https://app.example");
        Assert.That(await Initialize(), Is.EqualTo(HttpStatusCode.Forbidden));
    }

    private async Task<HttpStatusCode> Initialize()
    {
        using var body = new StringContent("""
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}
            """, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/api/mcp", body);
        return response.StatusCode;
    }

    [TestCase("premium")]
    [TestCase("premium_plus")]
    [TestCase("starter_premium")]
    [TestCase("logged_in")]
    public async Task ReadGrantOverPostRequiresPremiumForCraftData(string tier)
    {
        tiers.Setup(t => t.GetTier(It.Is<GoogleUser>(u => u.Id == 7))).ReturnsAsync(tier);
        crafts.Setup(c => c.GetProfitableAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            Enumerable.Range(1, 30).Select(i => new ProfitableCraft { ItemId = "ITEM_" + i, SellPrice = i * 100, CraftCost = 50 }).ToList());
        await using var client = await Connect();
        var result = await client.CallToolAsync("craft_flips", new Dictionary<string, object>());
        var text = ((TextContentBlock)result.Content.Single()).Text;
        var premium = tier is "premium" or "premium_plus";
        if (premium)
        {
            Assert.That(result.IsError, Is.Not.True, text);
            var items = JsonConvert.DeserializeObject<List<ProfitableCraft>>(text);
            Assert.That(items, Has.Count.EqualTo(20));
            Assert.That(items[0].ItemId, Is.EqualTo("ITEM_30"));
        }
        else
        {
            Assert.That(result.IsError, Is.True);
            Assert.That(text, Does.Contain("requires Premium"));
        }
        crafts.Verify(c => c.GetProfitableAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), premium ? Times.Once() : Times.Never());
    }

    [TestCase("invalid-auction", 400)]
    [TestCase("1234", 404)]
    public async Task AuctionActionFailureBecomesToolError(string uuid, int status)
    {
        tiers.Setup(t => t.GetTier(It.Is<GoogleUser>(u => u.Id == 7))).ReturnsAsync("premium");
        await using var client = await Connect();
        var result = await client.CallToolAsync("auction", new Dictionary<string, object> { ["uuid"] = uuid });
        Assert.That(result.IsError, Is.True);
        Assert.That(((TextContentBlock)result.Content.Single()).Text, Does.Contain($"HTTP {status}"));
    }

    private Task<McpClient> Connect()
    {
        http.DefaultRequestHeaders.Add("Authorization", "Bearer " + token);
        return McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri(http.BaseAddress, "/api/mcp"),
        }, http));
    }
}
