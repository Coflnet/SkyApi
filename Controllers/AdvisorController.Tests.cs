using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Client;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

/// <summary>Exercise the actual auth gate, route binding, serialization and cache middleware.</summary>
public class AdvisorControllerTests
{
    private const string Id = "123456781234123412341234567890ab";
    private const string Url = "/api/advisor";
    private const string Preferences = Url + "/preferences";
    private const string Player = "?playerId=" + Id;
    private Mock<IRecommendationApi> api;
    private Mock<IVerifiedAccountResolver> accounts;
    private IHost host;
    private HttpClient client;
    private TokenService sessions;
    private string otherAudience;

    [SetUp]
    public void SetUp()
    {
        api = new(MockBehavior.Strict);
        accounts = new(MockBehavior.Strict);
        accounts.Setup(a => a.GetVerifiedUuid(It.IsAny<GoogleUser>())).ReturnsAsync(Id);
        accounts.Setup(a => a.GetName(Id)).ReturnsAsync("Miner");
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["JWT_ISSUER"] = "advisor-test";
        config["JWT_AUDIENCE"] = "website";
        config["JWT_SECRET"] = Guid.NewGuid().ToString();
        sessions = new TokenService(config, NullLogger<TokenService>.Instance);
        config["JWT_AUDIENCE"] = "other-app";
        otherAudience = sessions.CreateToken(1, "premium_plus");
        config["JWT_AUDIENCE"] = "website";
        var premium = new Mock<PremiumTierService>(null, null);
        premium.Setup(p => p.GetUserOrDefault(It.IsAny<ControllerBase>())).Returns((ControllerBase c) =>
        {
            var tier = c.Request.Headers["GoogleToken"] == otherAudience ? "premium_plus" : sessions.GetEmailFromToken(c.Request.Headers["GoogleToken"]);
            return Task.FromResult(new GoogleUser { Email = tier });
        });
        premium.Setup(p => p.GetAdvisorTier(It.IsAny<GoogleUser>(), Id)).ReturnsAsync((GoogleUser user, string _) => user.Email switch
        {
            "premium_plus" => AccountTier.PREMIUM_PLUS,
            "premium" => AccountTier.PREMIUM,
            _ => AccountTier.NONE
        });
        host = FlipControllerCacheTests.CreateHost(out _, builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(sessions);
            services.AddSingleton(premium.Object);
            services.AddSingleton(accounts.Object);
            services.AddSingleton(api.Object);
        }));
        client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-ClientId", "cache-regression-test");
        client.DefaultRequestHeaders.Add("GoogleToken", sessions.CreateToken(1, "premium_plus"));
    }

    [TearDown]
    public void TearDown()
    {
        client.Dispose();
        host.Dispose();
    }

    [Test]
    public async Task PrivatePlanIsNeverReusedAndOnlyTheVerifiedUuidIsSent()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Id, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPlan(checklist: [new Recommendation(title: "Private task")],
                providerStatus: [new RecommendationProviderStatus(state: "failed", error: "internal detail")]));
        api.Setup(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RecommendationKindInfo(kind: "forge")]);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesGetAsync(Id, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences(entries: []));
        var response = await client.GetAsync(Url + "?playerId=aaaa56781234123412341234567890ab");
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
        Assert.That(body, Does.Not.Contain("internal detail"));
        var view = JObject.Parse(body);
        Assert.That(view.Value<string>("playerId"), Is.EqualTo(Id));
        Assert.That(view.Value<string>("playerName"), Is.EqualTo("Miner"));
        Assert.That(view["plan"]["checklist"][0]["title"].ToString(), Is.EqualTo("Private task"));
        Assert.That(view["kinds"][0]["kind"].ToString(), Is.EqualTo("forge"));
        Assert.That(view["preferences"]["entries"], Is.Empty);
        client.DefaultRequestHeaders.Remove("GoogleToken");
        var anonymous = await client.GetAsync(Url + "?playerId=aaaa56781234123412341234567890ab");
        Assert.That(anonymous.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await anonymous.Content.ReadAsStringAsync(), Does.Not.Contain("Private task"));
    }

    [TestCase(null, HttpStatusCode.Unauthorized)]
    [TestCase("starter_premium", HttpStatusCode.Forbidden)]
    [TestCase("other-app", HttpStatusCode.Unauthorized)]
    public async Task ReadAndWriteBothRequirePremium(string token, HttpStatusCode denied)
    {
        client.DefaultRequestHeaders.Remove("GoogleToken");
        if (token != null)
            client.DefaultRequestHeaders.Add("GoogleToken", token == "other-app" ? otherAudience : sessions.CreateToken(1, token));
        Assert.That((await client.GetAsync(Url)).StatusCode, Is.EqualTo(denied));
        var write = await client.PutAsJsonAsync(Preferences + "/forge" + Player, new { disabled = true });
        Assert.That(write.StatusCode, Is.EqualTo(denied), await write.Content.ReadAsStringAsync());
        Assert.That((await client.DeleteAsync(Preferences + Player)).StatusCode, Is.EqualTo(denied));
        if (denied == HttpStatusCode.Forbidden)
            accounts.Verify(a => a.GetVerifiedUuid(It.IsAny<GoogleUser>()), Times.Exactly(3));
        accounts.VerifyNoOtherCalls();
        api.VerifyNoOtherCalls();
    }

    [TestCase("premium", false)]
    [TestCase("premium_plus", true)]
    public async Task PremiumGetsThePlanAndOnlyPremiumPlusTheUpgrades(string token, bool upgrades)
    {
        SignIn(token);
        string[] upgradeKinds = ["upgrade_stat", "upgrade_modifier", "task_unlock"];
        List<Recommendation> Rows(string kind) => upgradeKinds.Append(kind).Select(k => new Recommendation(kind: k, title: k)).ToList();
        api.Setup(a => a.RecommendationPlayerPlayerIdGetAsync(Id, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPlan(activeTask: new Recommendation(kind: "active_task", title: "Mine"),
                checklist: Rows("forge"), investments: Rows("minion_setup"), scans: Rows("minion_collect"),
                suppressed: upgradeKinds.Append("kat").Select(k => new SuppressedRecommendation(kind: k)).ToList(),
                providerStatus: [new(kinds: ["upgrade_stat"], state: "ok"), new(kinds: ["forge"], state: "ok")]));
        api.Setup(a => a.RecommendationKindsGetAsync(0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(upgradeKinds.Append("forge").Select(k => new RecommendationKindInfo(kind: k)).ToList());
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesGetAsync(Id, 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences(entries: upgradeKinds.Append("forge").Select(k => new RecommendationPreference(kind: k)).ToList()));

        var response = await client.GetAsync(Url);
        var body = await response.Content.ReadAsStringAsync();

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
        foreach (var kind in upgradeKinds)
            Assert.That(body.Contains(kind), Is.EqualTo(upgrades), body);
        var view = JObject.Parse(body);
        Assert.That(view["plan"]["activeTask"]["title"].ToString(), Is.EqualTo("Mine"));
        Assert.That(view["plan"]["checklist"].Last["kind"].ToString(), Is.EqualTo("forge"));
        Assert.That(view["plan"]["investments"].Last["kind"].ToString(), Is.EqualTo("minion_setup"));
        Assert.That(view["plan"]["scans"].Last["kind"].ToString(), Is.EqualTo("minion_collect"));
        Assert.That(view["plan"]["suppressed"].Last["kind"].ToString(), Is.EqualTo("kat"));
        Assert.That(view["plan"]["providerStatus"].Count(), Is.EqualTo(upgrades ? 2 : 1));
        Assert.That(view["kinds"].Last["kind"].ToString(), Is.EqualTo("forge"));
        Assert.That(view["preferences"]["entries"].Last["kind"].ToString(), Is.EqualTo("forge"));
    }

    [Test]
    public async Task PremiumChangesOnlyPreferencesOfItsOwnKinds()
    {
        SignIn("premium");
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindPutAsync(Id, "forge", It.IsAny<RecommendationPreferenceUpdate>(), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RecommendationPreferences(entries: [new(kind: "forge"), new(kind: "upgrade_stat", itemId: "upgrade_stat:from before the downgrade")]));
        var saved = await (await client.PutAsJsonAsync(Preferences + "/forge" + Player, new { disabled = true })).EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        Assert.That(saved, Does.Contain("forge").And.Not.Contain("upgrade_stat"));

        var write = await client.PutAsJsonAsync(Preferences + "/upgrade_stat" + Player, new { disabled = true });
        Assert.That(write.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await write.Content.ReadAsStringAsync(), Does.Contain("premium_plus_required"));
        Assert.That((await client.DeleteAsync(Preferences + "/task_unlock" + Player)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        api.VerifyAll();
        api.VerifyNoOtherCalls();
    }

    private void SignIn(string token)
    {
        client.DefaultRequestHeaders.Remove("GoogleToken");
        client.DefaultRequestHeaders.Add("GoogleToken", sessions.CreateToken(1, token));
    }

    [Test]
    public async Task NoVerifiedAccountOrStaleTargetNeverChangesPreferences()
    {
        Assert.That((await client.PutAsJsonAsync(Preferences + "/forge" + Player, new { })).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await client.DeleteAsync(Preferences)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await client.DeleteAsync(Preferences + "?playerId=aaaa56781234123412341234567890ab")).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        accounts.Setup(a => a.GetVerifiedUuid(It.IsAny<GoogleUser>())).ThrowsAsync(new CoflnetException("no_verified_account", "none"));
        Assert.That((await client.DeleteAsync(Preferences + Player)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        api.VerifyNoOtherCalls();
    }

    [Test]
    public async Task PreferencesKeepKindItemAndResetScopesSeparate()
    {
        const string item = "active_task:Red Sand";
        const string kindUrl = Preferences + "/active_task" + Player;
        const string itemUrl = kindUrl + "&itemId=active_task%3ARed%20Sand";
        var saved = new RecommendationPreferences(entries: []);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(Id, "active_task", item,
            It.Is<RecommendationPreferenceUpdate>(u => u.SnoozeMinutes == 60), 0, It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindPutAsync(Id, "active_task",
            It.Is<RecommendationPreferenceUpdate>(u => u.Disabled), 0, It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindItemIdDeleteAsync(Id, "active_task", item, 0, It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesKindDeleteAsync(Id, "active_task", 0, It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesDeleteAsync(Id, 0, It.IsAny<CancellationToken>())).ReturnsAsync(saved);
        (await client.PutAsJsonAsync(itemUrl, new { disabled = false, snoozeMinutes = 60 })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync(kindUrl, new { disabled = true })).EnsureSuccessStatusCode();
        (await client.DeleteAsync(itemUrl)).EnsureSuccessStatusCode();
        (await client.DeleteAsync(kindUrl)).EnsureSuccessStatusCode();
        (await client.DeleteAsync(Preferences + Player)).EnsureSuccessStatusCode();
        api.VerifyAll();
    }

    [TestCase(400, 400)]
    [TestCase(404, 404)]
    [TestCase(409, 409)]
    [TestCase(504, 503)]
    public async Task UpstreamErrorsKeepUsefulStatusAndHidePrivateDetails(int upstream, int expected)
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdPreferencesDeleteAsync(Id, 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(upstream, "internal detail"));
        var response = await client.DeleteAsync(Preferences + Player);
        Assert.That((int)response.StatusCode, Is.EqualTo(expected));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain("internal detail"));
    }
}
