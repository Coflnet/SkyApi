using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Description.Tests;

/// <summary>Tests for <see cref="AdvisorPurchases"/> and its use in the bazaar panel and the goal guide.</summary>
[TestFixture]
public class AdvisorPurchasesTests
{
    private Mock<IRecommendationApi> api;
    private Mock<IVerifiedMcNames> verified;
    private Mock<IBoosterCookieService> cookies;
    private FakeTimeProvider time;
    private AdvisorPurchases purchases;

    /// <summary>Creates the service with a verified name and a mocked client.</summary>
    [SetUp]
    public void Setup()
    {
        api = new Mock<IRecommendationApi>();
        verified = new Mock<IVerifiedMcNames>();
        verified.Setup(v => v.IsVerified("u1", "Ekwav")).ReturnsAsync(true);
        cookies = new Mock<IBoosterCookieService>();
        cookies.Setup(c => c.Get("Ekwav")).ReturnsAsync(CookieState.Active);
        time = new FakeTimeProvider();
        purchases = new AdvisorPurchases(api.Object, verified.Object, cookies.Object, time, NullLogger<AdvisorPurchases>.Instance);
    }

    private static GuideStep Step(string status, string tag, string name, int? amount, string market)
        => new() { Status = status, Purchase = new StepPurchase { Tag = tag, Name = name, Amount = amount, Market = market } };

    private void Stored(params GuideStep[] steps)
        => api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FocusSnapshot { Focus = new Recommendation { Steps = steps.ToList() } });

    private void ApiCalls(Times times)
        => api.Verify(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync(It.IsAny<string>(), 0, It.IsAny<CancellationToken>()), times);

    private static AccountInfo PremPlus => new() { Tier = AccountTier.PREMIUM_PLUS, ExpiresAt = DateTime.UtcNow.AddDays(1) };

    /// <summary>Open bazaar purchases are returned, done steps and auction purchases are not.</summary>
    [Test]
    public async Task OpenBazaarPurchases_ExcludesDoneAndAuction()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"), Step("done", "SEEDS", "Seeds", 5, "bazaar"),
            Step("doing", "KAT_PET", "Kat Pet", 1, "auction"), new GuideStep { Status = "todo" });

        var result = await purchases.GetOpen("u1", "Ekwav", "bazaar");

        result.Purchases.Select(p => p.Tag).Should().Equal("MOONDEW");
        result.Cookie.Should().Be(CookieState.Active);
    }

    /// <summary>A missing snapshot (204 / null) gives an empty list.</summary>
    [Test]
    public async Task NullSnapshot_ReturnsEmpty()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FocusSnapshot)null);
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>Client failures never surface.</summary>
    [Test]
    public async Task ClientThrows_ReturnsEmpty()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>A hanging client call is cut off at the timeout.</summary>
    [Test]
    public async Task ClientHangs_ReturnsEmptyAfterTimeout()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .Returns<string, int, CancellationToken>(async (_, _, token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                return null;
            });
        var started = DateTime.UtcNow;

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();

        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    /// <summary>The second call within the cache window does not call the client again, a later one does.</summary>
    [Test]
    public async Task SecondCallWithinWindow_UsesCache()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));

        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        (await purchases.GetOpen("u1", "ekwav", "bazaar")).Purchases.Should().HaveCount(1);
        purchases.GetCachedOpen("u1", "Ekwav", "bazaar").Purchases.Should().HaveCount(1);
        ApiCalls(Times.Once());

        time.Advance(AdvisorPurchases.CacheDuration + TimeSpan.FromSeconds(1));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        ApiCalls(Times.Exactly(2));
    }

    /// <summary>A name that is not a verified account of the user is not served to another user from cache.</summary>
    [Test]
    public async Task UnverifiedName_NeverServedFromAnotherUsersCache()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        (await purchases.GetOpen("other", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
        purchases.GetCachedOpen("other", "Ekwav", "bazaar").Purchases.Should().BeEmpty();
    }

    /// <summary>Players without an advisor snapshot (204) never cost a name verification.</summary>
    [Test]
    public async Task NoSnapshot_SkipsVerification_SnapshotVerifiesOnce()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FocusSnapshot)null);
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        verified.Verify(v => v.IsVerified(It.IsAny<string>(), It.IsAny<string>()), Times.Never);

        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        time.Advance(AdvisorPurchases.NoSnapshotDuration + TimeSpan.FromSeconds(1));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        verified.Verify(v => v.IsVerified("u1", "Ekwav"), Times.Once);
    }

    /// <summary>A snapshot of an unverified name shows nothing.</summary>
    [Test]
    public async Task SnapshotOfUnverifiedName_ShowsNothing()
    {
        verified.Setup(v => v.IsVerified("u1", "Ekwav")).ReturnsAsync(false);
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>204 answers are remembered for a minute, errors for ten seconds.</summary>
    [Test]
    public async Task NegativeResults_AreCached()
    {
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync((FocusSnapshot)null);
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        time.Advance(TimeSpan.FromSeconds(30));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        ApiCalls(Times.Once());
        time.Advance(TimeSpan.FromSeconds(31));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        ApiCalls(Times.Exactly(2));

        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("down"));
        time.Advance(AdvisorPurchases.NoSnapshotDuration + TimeSpan.FromSeconds(1));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        ApiCalls(Times.Exactly(3));
        time.Advance(AdvisorPurchases.ErrorDuration + TimeSpan.FromSeconds(1));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        ApiCalls(Times.Exactly(4));
    }

    /// <summary>The panel and the guide load at the same time: one request, and both get the success.</summary>
    [Test]
    public async Task ConcurrentLoads_ShareOneRequest()
    {
        var release = new TaskCompletionSource<FocusSnapshot>();
        api.Setup(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("Ekwav", 0, It.IsAny<CancellationToken>())).Returns(release.Task);

        var loads = Enumerable.Range(0, 5).Select(_ => purchases.GetOpen("u1", "Ekwav", "bazaar")).ToList();
        release.SetResult(new FocusSnapshot { Focus = new Recommendation { Steps = [Step("todo", "MOONDEW", "Moondew", 12, "bazaar")] } });
        var results = await Task.WhenAll(loads);

        ApiCalls(Times.Once());
        results.Should().OnlyContain(r => r.Purchases.Count == 1);
    }

    /// <summary>A hanging booster cookie lookup does not cost the purchases, the search flow is offered.</summary>
    [Test]
    public async Task CookieHangs_KeepsPurchasesWithUnknownCookie()
    {
        cookies.Setup(c => c.Get("Ekwav")).Returns(new TaskCompletionSource<CookieState>().Task);
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var started = DateTime.UtcNow;

        var result = await purchases.GetOpen("u1", "Ekwav", "bazaar");

        result.Purchases.Should().HaveCount(1);
        result.Cookie.Should().Be(CookieState.Unknown);
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    /// <summary>Ordered amounts are subtracted, everything ordered hides the entry.</summary>
    [Test]
    public async Task OrderedAmount_IsSubtracted_AndHidesWhenComplete()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 5);
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7);

        time.Advance(TimeSpan.FromSeconds(5));
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 7);
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>Showing the same confirm screen twice must not count the order twice.</summary>
    [Test]
    public async Task SameOrderNotedTwice_CountsOnce()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 5);
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 5);

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7);
    }

    /// <summary>Regression: a partly filled order must keep hiding what is still open, 40 of 100 received leaves 60 outstanding.</summary>
    [Test]
    public async Task PartialFill_KeepsOutstandingHidden()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 100, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 100);

        Stored(Step("todo", "MOONDEW", "Moondew", 60, "bazaar"));
        time.Advance(AdvisorPurchases.CacheDuration + TimeSpan.FromSeconds(1));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();

        Stored(Step("todo", "MOONDEW", "Moondew", 100, "bazaar"));
        purchases.NoteOrdered("u1", "Ekwav", "OTHER", 1);
        time.Advance(AdvisorPurchases.CacheDuration + TimeSpan.FromSeconds(1));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty("nothing arrived, all 100 are still open");
    }

    /// <summary>Items bought elsewhere (more progress than the order) release the entry.</summary>
    [Test]
    public async Task MoreProgressThanOrdered_ReleasesEntry()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 100, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 30);

        Stored(Step("todo", "MOONDEW", "Moondew", 60, "bazaar"));
        time.Advance(AdvisorPurchases.CacheDuration + TimeSpan.FromSeconds(1));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(60);
    }

    /// <summary>A record from a confirm screen that nothing confirmed ends after ten minutes.</summary>
    [Test]
    public async Task UnverifiedRecord_ExpiresAfterTenMinutes()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 12);
        time.Advance(AdvisorPurchases.UnverifiedFor + TimeSpan.FromSeconds(1));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(12);
    }

    /// <summary>An order overview without an open order for the item means the player backed out: the entry returns, not within the grace time.</summary>
    [Test]
    public async Task OverviewWithoutOrder_CancelsRecord_AfterGrace()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 12);

        purchases.NoteOpenBuyOrders("u1", "Ekwav", [("OTHER", true, 3)]);
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty("the order may not be listed yet");

        time.Advance(CancelGrace);
        purchases.NoteOpenBuyOrders("u1", "Ekwav", [("OTHER", true, 3)]);
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(12);
    }

    private static readonly TimeSpan CancelGrace = AdvisorPurchases.CancelGrace + TimeSpan.FromSeconds(1);

    /// <summary>Several open orders of the item are summed, not overwritten.</summary>
    [Test]
    public async Task MultipleOpenOrders_AreSummed()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOpenBuyOrders("u1", "Ekwav", [("MOONDEW", true, 4), ("MOONDEW", true, 5)]);

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(3);
    }

    /// <summary>Concurrent notes of different orders are all counted.</summary>
    [Test]
    public async Task ConcurrentNotes_AreAllCounted()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 1000, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        Parallel.For(1, 21, i => purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", i));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(1000 - 210);
    }

    /// <summary>One account may only look up a handful of names.</summary>
    [Test]
    public async Task DistinctNamesPerUser_AreCapped()
    {
        foreach (var name in new[] { "n1", "n2", "n3", "n4", "n5" })
            await purchases.GetOpen("u1", name, "bazaar");

        await purchases.GetOpen("u1", "n6", "bazaar");

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("n6", 0, It.IsAny<CancellationToken>()), Times.Never);
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("n5", 0, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An open order for a purchase without amount hides the search entry as well.</summary>
    [Test]
    public async Task UnknownAmount_HiddenByOpenOrder()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", null, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOpenBuyOrders("u1", "Ekwav", [("MOONDEW", true, 5)]);

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>Confirming an order drops the cached purchases so the next load is fresh.</summary>
    [Test]
    public async Task NoteOrdered_DropsPurchaseCache()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 5);

        purchases.GetCachedOpen("u1", "Ekwav", "bazaar").Purchases.Should().BeEmpty();
    }

    /// <summary>An order of unknown size (no amount offered) hides the entry.</summary>
    [Test]
    public async Task OrderWithUnknownAmount_HidesEntry()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", null, "bazaar"));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().HaveCount(1);

        purchases.NoteOrdered("u1", "Ekwav", "MOONDEW", 0);

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>The order overview sets the verified open amount of an offered tag, other tags are ignored.</summary>
    [Test]
    public async Task OpenBuyOrders_HideTheOrderedAmount()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        purchases.NoteOpenBuyOrders("u1", "Ekwav", [("MOONDEW", true, 9), ("OTHER", true, 100), ("MOONDEW", false, 50)]);

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(3);
    }

    /// <summary>The panel entry uses the goal flow's order command with the exact amount.</summary>
    [Test]
    public void BuildAdvisorPanel_UsesBzorderWithAmount()
    {
        var list = new[] { new StepPurchase { Tag = "MOONDEW", Name = "Moondew", Amount = 12, Market = "bazaar" } };

        BazaarInfo.BuildAdvisorPanel(list, true).Entries.Single().Command.Should().StartWith("/cofl bzorder 12 ");
        BazaarInfo.BuildAdvisorPanel(list, false).Entries.Single().Command.Should().StartWith("/cofl bzorder search 12 ");
    }

    /// <summary>Without a known amount nothing is prefilled: the entry only searches.</summary>
    [Test]
    public void BuildAdvisorPanel_UnknownAmount_UsesSearch()
    {
        var list = new[] { new StepPurchase { Tag = "MOONDEW", Name = "Moondew", Amount = null, Market = "bazaar" } };

        var entry = BazaarInfo.BuildAdvisorPanel(list, true).Entries.Single();

        entry.Command.Should().StartWith("/cofl bazaarsearch ").And.NotContain("bzorder");
        entry.Amount.Should().Be(0);
    }

    private static DataContainer PanelData(string panelJson, DescriptionSetting settings = null) => new()
    {
        inventory = new InventoryDataWithSettings { Version = 3, Settings = settings ?? DescriptionSetting.Default },
        bazaarPrices = System.Collections.Immutable.ImmutableDictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice>.Empty,
        allCrafts = new(), itemTagToName = new(), accountInfo = new AccountInfo(), mods = new(),
        Loaded = new()
        {
            [nameof(BazaarInfo)] = Task.FromResult("[]"),
            ["advisorPanel"] = Task.FromResult(panelJson)
        }
    };

    private static string Rendered(DataContainer data) => JsonConvert.SerializeObject(data.mods);

    private static string LoadedJson(int? amount, CookieState cookie) => JsonConvert.SerializeObject(new BazaarInfo.AdvisorPanelLoad
    {
        Purchases = [new StepPurchase { Tag = "MOONDEW", Name = "Moondew", Amount = amount }],
        Cookie = cookie
    });

    /// <summary>The bazaar panel renders the advisor header with the order entry, and nothing without purchases.</summary>
    [Test]
    public void Apply_RendersAdvisorPanel_OnlyWhenPresent()
    {
        var shown = PanelData(LoadedJson(12, CookieState.Active));
        var empty = PanelData("");

        new BazaarInfo().Apply(shown);
        new BazaarInfo().Apply(empty);

        Rendered(shown).Should().Contain("For your advisor task:").And.Contain("order 12x Moondew").And.Contain("/cofl bzorder 12 ");
        Rendered(empty).Should().NotContain("advisor");
    }

    /// <summary>The panel honours the NoCookie setting of the request, and shows "search" without an amount.</summary>
    [Test]
    public void Apply_PanelUsesRequestSettings_AndSearchWithoutAmount()
    {
        var noCookie = PanelData(LoadedJson(12, CookieState.Active), new DescriptionSetting { NoCookie = true, Fields = DescriptionSetting.Default.Fields });
        var unknown = PanelData(LoadedJson(null, CookieState.Active));

        new BazaarInfo().Apply(noCookie);
        new BazaarInfo().Apply(unknown);

        Rendered(noCookie).Should().Contain("/cofl bzorder search 12 ");
        Rendered(unknown).Should().Contain("search Moondew").And.Contain("/cofl bazaarsearch ").And.NotContain("order 0x");
    }

    private Mock<IGoalGuideSource> goals;
    private GoalGuideContext goalContext;

    private AdvisorGuideSource GuideSource()
    {
        goals = new Mock<IGoalGuideSource>();
        goalContext = new GoalGuideContext(new GoalStep(), StepKind.BuyOrder, "Goal Item", "Goal Item", 3, true);
        goals.Setup(g => g.GetGuideContext("Ekwav")).Returns(goalContext);
        return new AdvisorGuideSource(goals.Object, purchases);
    }

    private static GuideRequest Request(string chest = "Bazaar ➜ Farming", AccountInfo account = null, DescriptionSetting settings = null)
        => new("u1", "Ekwav", chest, account ?? PremPlus, settings);

    /// <summary>The guide source feeds the advisor purchase as buy step, and falls back to the goals without one.</summary>
    [Test]
    public async Task GuideSource_AdvisorFirst_ThenGoals()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var source = GuideSource();

        source.GetGuideContext(Request()).Should().BeSameAs(goalContext, "nothing loaded yet");
        await source.EnsureLoaded("u1", "Ekwav", PremPlus, "Bazaar ➜ Farming");
        var ctx = source.GetGuideContext(Request());

        ctx.Kind.Should().Be(StepKind.BuyOrder);
        ctx.Quantity.Should().Be(12);
        ctx.ItemName.Should().Be("Moondew");
        ctx.Step.ItemTag.Should().Be("MOONDEW");
        ctx.Step.Id.Should().Be(AdvisorGuideSource.AdvisorStepId);
        ctx.HasCookie.Should().BeTrue();
    }

    /// <summary>The guide uses the same cookie decision as the panel, including the NoCookie setting.</summary>
    [Test]
    public async Task GuideSource_HonoursNoCookieSetting()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var source = GuideSource();
        await source.EnsureLoaded("u1", "Ekwav", PremPlus, "Bazaar ➜ Farming");

        source.GetGuideContext(Request(settings: new DescriptionSetting { NoCookie = true })).HasCookie.Should().BeFalse();
    }

    /// <summary>Users below prem+ cost nothing and get the goal guide.</summary>
    [Test]
    public async Task GuideSource_NonPremPlus_SkipsAdvisor()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var source = GuideSource();
        var premium = new AccountInfo { Tier = AccountTier.PREMIUM, ExpiresAt = DateTime.UtcNow.AddDays(1) };
        var expired = new AccountInfo { Tier = AccountTier.PREMIUM_PLUS, ExpiresAt = DateTime.UtcNow.AddDays(-1) };

        await source.EnsureLoaded("u1", "Ekwav", premium, "Bazaar ➜ Farming");
        await source.EnsureLoaded("u1", "Ekwav", expired, "Bazaar ➜ Farming");
        await source.EnsureLoaded("u1", "Ekwav", null, "Bazaar ➜ Farming");

        ApiCalls(Times.Never());
        source.GetGuideContext(Request(account: premium)).Should().BeSameAs(goalContext);
    }

    /// <summary>The advisor only takes precedence on bazaar screens, other chests keep the goal guide.</summary>
    [TestCase("Bazaar ➜ Farming", true)]
    [TestCase("Moondew ➜ Instant Buy", true)]
    [TestCase("How many do you want?", true)]
    [TestCase("Confirm Buy Order", true)]
    [TestCase("§aBazaar", true)]
    [TestCase("Large Chest", false)]
    [TestCase("Craft Item", false)]
    [TestCase("Auctions Browser", false)]
    public async Task GuideSource_AdvisorOnlyOnBazaarScreens(string chest, bool advisor)
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var source = GuideSource();
        await source.EnsureLoaded("u1", "Ekwav", PremPlus, "Bazaar ➜ Farming");

        var ctx = source.GetGuideContext(Request(chest));

        (ctx.Step.Id == AdvisorGuideSource.AdvisorStepId).Should().Be(advisor);
    }

    private static DataContainer GuideScreen(string title, params (int slot, string name, string tag)[] slots)
        => GuideScreen(title, "", slots);

    private static DataContainer GuideScreen(string title, string lore, params (int slot, string name, string tag)[] slots)
    {
        var items = Enumerable.Range(0, 54).Select(_ => new Coflnet.Sky.Core.Item()).ToList();
        foreach (var (slot, name, tag) in slots)
            items[slot] = new Coflnet.Sky.Core.Item { ItemName = name, Tag = tag, Description = lore };
        return new DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = title, Version = 4 },
            Items = items,
            auctionRepresent = items.Select(i => (new SaveAuction { ItemName = i.ItemName, Tag = i.Tag }, new string[0])).ToList(),
            mods = Enumerable.Range(0, 54).Select(_ => new List<DescModification>()).ToList(),
            mcName = "Ekwav",
            userId = "u1",
            accountInfo = PremPlus
        };
    }

    private static string Panel(DataContainer data) => string.Join("\n", data.mods.Skip(54).SelectMany(l => l).Select(m => m.Value));

    private GoalGuideModifier Modifier()
    {
        // like the production factory: a new source for every call
        var goalSource = new Mock<IGoalGuideSource>();
        return new GoalGuideModifier(() => new AdvisorGuideSource(goalSource.Object, purchases));
    }

    private static ModDescriptionService.PreRequestContainer PreRequest(AccountInfo account, string chest = "Bazaar ➜ Farming")
    {
        var pre = new ModDescriptionService.PreRequestContainer { mcName = "Ekwav", inventory = new InventoryDataWithSettings { ChestName = chest } };
        pre.userIdSource.SetResult("u1");
        pre.accountInfoSource.SetResult(account);
        return pre;
    }

    /// <summary>Regression: the preload and the apply use different source instances, the advisor still reaches the order screen.</summary>
    [Test]
    public async Task Modifier_FactoryCreatesSourcePerCall_AdvisorReachesGuide()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);

        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];
        var data = GuideScreen("Bazaar ➜ Farming");
        modifier.Apply(data);

        Panel(data).Should().Contain("Step:").And.Contain("/cofl bzorder 12 ");
    }

    /// <summary>Without an amount the guide opens the search, never an order with a made up amount.</summary>
    [Test]
    public async Task Modifier_UnknownAmount_GuidesSearch()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", null, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);
        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];

        var data = GuideScreen("Bazaar ➜ Farming");
        modifier.Apply(data);

        Panel(data).Should().Contain("/cofl bazaarsearch ").And.NotContain("bzorder").And.NotContain("0x");
    }

    /// <summary>Showing the confirm screen of the advisor order remembers it, afterwards the entry is gone.</summary>
    [Test]
    public async Task Modifier_ConfirmScreen_RemembersOrder()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);
        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];

        modifier.Apply(GuideScreen("Confirm Buy Order", (13, "Moondew", "MOONDEW"), (11, "Confirm", null)));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
    }

    /// <summary>The amount the confirm screen shows is recorded, not the guide's.</summary>
    [Test]
    public async Task Modifier_ConfirmScreen_RecordsShownAmount()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);
        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];

        modifier.Apply(GuideScreen("Confirm Buy Order", "§7Order: §a5§7x §fMoondew", (13, "Moondew", "MOONDEW")));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7);
    }

    /// <summary>A confirm screen that does not show the item is never recorded.</summary>
    [Test]
    public async Task Modifier_ConfirmScreenWithoutItem_IsNotRecorded()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);
        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];

        modifier.Apply(GuideScreen("Confirm Buy Order"));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().HaveCount(1);
    }

    /// <summary>Chests that are not bazaar screens never wait for or request the advisor.</summary>
    [Test]
    public async Task Modifier_NonBazaarChest_NoAdvisorRequest()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(PremPlus, "Large Chest");

        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];

        ApiCalls(Times.Never());
    }

    /// <summary>Non prem+ users trigger no advisor request when opening chests.</summary>
    [Test]
    public async Task Modifier_NonPremPlus_NoAdvisorRequest()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = Modifier();
        var pre = PreRequest(new AccountInfo());

        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];
        modifier.Apply(GuideScreen("Bazaar ➜ Farming"));

        ApiCalls(Times.Never());
    }
}
