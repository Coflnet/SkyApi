using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;
using FlipSettings = Coflnet.Sky.Commands.Shared.FlipSettings;

namespace Coflnet.Sky.Api.Services;

#pragma warning disable CS1591
public class McpToolsTests
{
    private static async Task<(bool error, string text)> Call(string tool, string key = "active", string tier = "premium", FlipSettings filter = null)
    {
        var keys = new Mock<ApiKeyService>(null!);
        keys.Setup(k => k.GetKeyInfo(It.IsAny<HttpRequest>())).ReturnsAsync((HttpRequest r) => r.Headers["X-Api-Key"].ToString() switch
        {
            "active" => new ModCommands.Client.Model.ApiKeyInfoResponse { UserId = "7", IsActive = true },
            "inactive" => new ModCommands.Client.Model.ApiKeyInfoResponse { UserId = "7", IsActive = false },
            "broken" => throw new Exception("GET /ApiKey/validate/broken failed"),
            _ => throw new CoflnetException("unauthorized", "Invalid API key")
        });
        var tiers = new Mock<PremiumTierService>(null!, null!);
        tiers.Setup(t => t.GetTier(It.Is<GoogleUser>(u => u.Id == 7))).ReturnsAsync(tier);
        var crafts = new Mock<ICraftsApi>();
        crafts.Setup(c => c.GetProfitableAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(
            Enumerable.Range(1, 30).Select(i => new ProfitableCraft { ItemId = "ITEM_" + i, SellPrice = i * 100, CraftCost = 50 }).ToList());
        var settings = new Mock<ISettingsApi>();
        settings.Setup(s => s.GetSettingWithHttpInfoAsync("7", "flipSettings", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, JsonConvert.SerializeObject(JsonConvert.SerializeObject(filter))));

        using var host = await new HostBuilder().ConfigureWebHost(builder => builder
            .UseTestServer().UseContentRoot(Directory.GetCurrentDirectory())
            .UseSetting("REDIS_HOST", "localhost").UseSetting("PREMIUM_CLIENT_IDS", "mcp-test")
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new ConfigurationBuilder().AddJsonFile(Path.GetFullPath("appsettings.json")).Build()
                .AsEnumerable().Where(s => s.Key.EndsWith("_BASE_URL"))))
            .UseStartup<Startup>().ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton(keys.Object);
                services.AddSingleton(tiers.Object);
                services.AddSingleton(crafts.Object);
                services.AddSingleton(new SettingsService(Mock.Of<IConfiguration>(), NullLogger<SettingsService>.Instance, settings.Object));
            })).StartAsync();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new()
        {
            Endpoint = new Uri("http://localhost/api/mcp"),
            AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = key, ["X-ClientId"] = "mcp-test" }
        }, host.GetTestClient()));
        var result = await client.CallToolAsync(tool, new Dictionary<string, object>());
        return (result.IsError == true, string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text)));
    }

    [TestCase("wrong", "premium", "Invalid API key")]
    [TestCase("inactive", "premium", "not active")]
    [TestCase("broken", "premium", "could not be checked")]
    [TestCase("active", "starter_premium", "needs Premium")]
    [TestCase("active", "logged_in", "needs Premium")]
    public async Task Only_active_keys_of_premium_users_get_data(string key, string tier, string message)
    {
        var (error, text) = await Call("craft_flips", key, tier);
        Assert.That(error, Is.True);
        Assert.That(text, Does.Contain(message).And.Not.Contain("ITEM_").And.Not.Contain("/validate/"));
    }

    [TestCase("premium")]
    [TestCase("premium_plus")]
    public async Task Returns_the_best_crafts_first(string tier)
    {
        var (error, text) = await Call("craft_flips", tier: tier);
        Assert.That(error, Is.False, text);
        var crafts = JsonConvert.DeserializeObject<List<ProfitableCraft>>(text);
        Assert.That(crafts.Count, Is.EqualTo(20));
        Assert.That(crafts[0].ItemId, Is.EqualTo("ITEM_30"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Lists_of_a_bought_config_stay_hidden(bool bought)
    {
        var (error, text) = await Call("my_flip_filter", filter: new FlipSettings
        {
            MinProfit = 1234, BlockExport = bought,
            BlackList = [new ListEntry { ItemTag = "SECRET" }], WhiteList = [new ListEntry { ItemTag = "SECRET" }]
        });
        Assert.That(error, Is.False, text);
        Assert.That(text, Does.Contain("1234"));
        Assert.That(text.Contains("SECRET"), Is.EqualTo(!bought));
    }
}
