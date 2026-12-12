using System;
using System.Collections.Generic;
using System.Collections.Immutable;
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

    /// <summary>Regression: the snapshot amount is shown as is (SkyUserState subtracts open orders), a new amount shows after five seconds.</summary>
    [Test]
    public async Task SnapshotAmount_ShownAsIs_RefreshedAfterFiveSeconds()
    {
        AdvisorPurchases.CacheDuration.Should().Be(TimeSpan.FromSeconds(5));
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(12);

        Stored(Step("todo", "MOONDEW", "Moondew", 7, "bazaar"));
        time.Advance(TimeSpan.FromSeconds(5) + TimeSpan.FromMilliseconds(1));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7);
    }

    /// <summary>An amount of 0 means nothing to order: no entry and no name verification.</summary>
    [Test]
    public async Task ZeroAmount_IsNothingToOrder()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 0, "bazaar"));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Should().BeEmpty();
        verified.Verify(v => v.IsVerified(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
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

    /// <summary>Regression: when the name cache is full a new account is not admitted, so the per account name cap can not be skipped.</summary>
    [Test]
    public async Task FullNameCache_DoesNotAdmitNewAccounts()
    {
        purchases = new AdvisorPurchases(api.Object, verified.Object, cookies.Object, time, NullLogger<AdvisorPurchases>.Instance, maxEntries: 2);

        await purchases.GetOpen("u1", "n1", "bazaar");
        await purchases.GetOpen("u2", "n2", "bazaar");
        await purchases.GetOpen("u3", "n3", "bazaar");

        api.Verify(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("n2", 0, It.IsAny<CancellationToken>()), Times.Once);
        api.Verify(a => a.RecommendationPlayerPlayerIdFocusStoredGetAsync("n3", 0, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public void OnOrder_IsReadFromTheSnapshot()
    {
        var waiting = new StepPurchase { Tag = "MOONDEW", Name = "Moondew", Amount = 0, OnOrder = 24 };
        var none = new StepPurchase { Tag = "MOONDEW", Name = "Moondew", Amount = 12 };

        AdvisorItem.From(waiting).Should().Be(new AdvisorItem("MOONDEW", "Moondew", 0, 24));
        AdvisorItem.From(waiting).IsWaiting.Should().BeTrue();
        AdvisorItem.From(none).Should().Be(new AdvisorItem("MOONDEW", "Moondew", 12, 0));
    }

    /// <summary>Amount 0 with an open order waits for it and buys the unfilled rest, amount 0 without one is nothing to do.</summary>
    [TestCase(12, 5, false, false, 12)]
    [TestCase(0, 5, true, false, 5)]
    [TestCase(0, 0, false, true, 0)]
    [TestCase(null, 0, false, false, 0)]
    public void AdvisorItem_States(int? amount, int onOrder, bool waiting, bool nothing, int buy)
    {
        var item = new AdvisorItem("MOONDEW", "Moondew", amount, onOrder);

        item.IsWaiting.Should().Be(waiting);
        item.NothingToDo.Should().Be(nothing);
        item.BuyAmount.Should().Be(buy);
    }

    private static readonly IReadOnlyDictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice> MoondewPrices
        = Prices(sellPrice: 100_000, buyPrice: 112_000);

    private static IReadOnlyDictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice> Prices(double sellPrice, double buyPrice)
        => new Dictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice>
        {
            ["MOONDEW"] = new() { SellPrice = sellPrice, BuyPrice = buyPrice }
        };

    private static string Strip(string text) => System.Text.RegularExpressions.Regex.Replace(text ?? "", "§.", "");

    /// <summary>An order pays the top buy order (SellPrice), an instant buy the lowest sell offer (BuyPrice).</summary>
    [Test]
    public void BuyCost_OrderUsesTopBuyOrder_InstantUsesLowestOffer()
    {
        var cost = BazaarBuyCost.Of(MoondewPrices, "MOONDEW", 12);

        cost.Order.Should().Be(1_200_000);
        cost.Instant.Should().Be(1_344_000);
        cost.Extra.Should().Be(144_000);
        cost.ExtraPercent.Should().Be(12);
        Strip(cost.Comparison()).Should().Be("Order: ~1.2M (waits for sellers) · Instant: 1.3M (+12%, +144.0K)");
    }

    /// <summary>A missing price leaves its part out instead of showing 0.</summary>
    [Test]
    public void BuyCost_MissingPrice_IsLeftOut()
    {
        Strip(BazaarBuyCost.Of(Prices(0, 112_000), "MOONDEW", 12).Comparison()).Should().Be("Instant: 1.3M");
        Strip(BazaarBuyCost.Of(Prices(100_000, 0), "MOONDEW", 12).Comparison()).Should().Be("Order: ~1.2M (waits for sellers)");
        BazaarBuyCost.Of(MoondewPrices, "OTHER", 12).Comparison().Should().BeNull();
        BazaarBuyCost.Of(null, "MOONDEW", 12).Comparison().Should().BeNull();
        BazaarBuyCost.Of(MoondewPrices, "MOONDEW", 0).Should().Be(BazaarBuyCost.None);
    }

    /// <summary>A crossed book (instant cheaper than the order) shows a negative difference.</summary>
    [Test]
    public void BuyCost_InstantCheaper_ShowsNegativeDifference()
        => BazaarBuyCost.Of(Prices(110, 100), "MOONDEW", 10).ExtraText.Should().Be("-9%, -100");

    /// <summary>Regression: an order total of 0 or an instant buy above ten times the order shows no prices.</summary>
    [TestCase(0.01, 1.0, 12)]
    [TestCase(100, 1_001, 1)]
    public void BuyCost_ImplausiblePrices_AreNone(double sellPrice, double buyPrice, long amount)
        => BazaarBuyCost.Of(Prices(sellPrice, buyPrice), "MOONDEW", amount).Should().Be(BazaarBuyCost.None);

    /// <summary>Regression: the percent text is capped and huge totals never overflow.</summary>
    [Test]
    public void BuyCost_PercentCapped_NoOverflow()
    {
        new BazaarBuyCost(1, 100_000).ExtraPercentText.Should().Be(">999%");
        new BazaarBuyCost(1, long.MaxValue).ExtraPercent.Should().Be(1000);
        BazaarBuyCost.Of(Prices(1e300, 1e300), "MOONDEW", 12).Should().Be(BazaarBuyCost.None);
        BazaarBuyCost.Of(Prices(100, 1_000), "MOONDEW", 1).ExtraPercentText.Should().Be("+900%");
    }

    private static List<LoreComponent> Components(IEnumerable<DescModification> lines)
        => lines.Select(l => l.Value).Where(v => v.StartsWith("[")).SelectMany(v => System.Text.Json.JsonSerializer.Deserialize<List<LoreComponent>>(v)).ToList();

    private static List<string> Texts(IEnumerable<DescModification> lines)
        => lines.Select(l => l.Value.StartsWith("[") ? string.Concat(System.Text.Json.JsonSerializer.Deserialize<List<LoreComponent>>(l.Value).Select(c => c.Text)) : l.Value)
            .Select(Strip).ToList();

    /// <summary>Each item gets the order entry, the cost comparison and a separate instant buy entry that opens the product page.</summary>
    [Test]
    public void Panel_OrderComparisonAndInstantEntry()
    {
        var lines = AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", 12, 0)], true, MoondewPrices);

        Texts(lines).Should().Equal(
            "For your advisor task:",
            "● order 12x Moondew",
            "  Order: ~1.2M (waits for sellers) · Instant: 1.3M (+12%, +144.0K)",
            "  » buy 12x instantly");
        var clicks = Components(lines).Select(c => c.OnClick).ToList();
        clicks.Should().Equal("/cofl bzorder 12 Moondew", null, "/cofl bazaarsearch Moondew");
    }

    /// <summary>Without a cookie the order entry uses the search flow, the instant entry stays the same.</summary>
    [Test]
    public void Panel_NoCookie_OrderSearchesFirst()
    {
        var clicks = Components(AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", 12, 0)], false, MoondewPrices)).Select(c => c.OnClick);

        clicks.Should().Contain("/cofl bzorder search 12 Moondew").And.Contain("/cofl bazaarsearch Moondew");
    }

    /// <summary>Without prices there is no comparison line, never a 0.</summary>
    [Test]
    public void Panel_WithoutPrices_SkipsComparison()
    {
        var texts = Texts(AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", 12, 0)], true, null));

        texts.Should().Equal("For your advisor task:", "● order 12x Moondew", "  » buy 12x instantly");
    }

    /// <summary>Amount 0 is nothing to order: no entry and no header.</summary>
    [Test]
    public void Panel_ZeroAmount_ShowsNothing()
        => AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", 0, 0)], true, MoondewPrices).Should().BeEmpty();

    /// <summary>While the buy order fills, the entry says so and offers buying the rest instantly.</summary>
    [Test]
    public void Panel_WaitingForOrder_OffersInstantRest()
    {
        var lines = AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", 0, 5)], true, MoondewPrices);

        Texts(lines).Should().Equal("For your advisor task:", "● Moondew: Waiting for your buy order: 5 left · buy the rest now for 560.0K (+12%)");
        Components(lines).Single().OnClick.Should().Be("/cofl bazaarsearch Moondew");
        Components(lines).Single().Hover.Should().Contain(AdvisorPanel.CancelOrderNote);
    }

    /// <summary>Without an amount the entry only searches.</summary>
    [Test]
    public void Panel_UnknownAmount_UsesSearch()
    {
        var lines = AdvisorPanel.Lines([new AdvisorItem("MOONDEW", "Moondew", null, 0)], true, MoondewPrices);

        Texts(lines).Should().Equal("For your advisor task:", "● search Moondew");
        Components(lines).Single().OnClick.Should().Be("/cofl bazaarsearch Moondew");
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

        Rendered(shown).Should().Contain("For your advisor task:").And.Contain("order 12x Moondew").And.Contain("/cofl bzorder 12 ")
            .And.Contain("instantly").And.Contain("/cofl bazaarsearch Moondew");
        Rendered(empty).Should().NotContain("advisor");
    }

    /// <summary>The panel prices the entries from the bazaar prices of the request.</summary>
    [Test]
    public void Apply_PanelUsesBazaarPrices()
    {
        var data = PanelData(LoadedJson(12, CookieState.Active));
        data.bazaarPrices = MoondewPrices.ToImmutableDictionary();

        new BazaarInfo().Apply(data);

        Texts(data.mods.SelectMany(l => l)).Should().Contain("  Order: ~1.2M (waits for sellers) · Instant: 1.3M (+12%, +144.0K)");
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

    /// <summary>Regression: a confirm screen no longer changes the purchases, the snapshot (orders tracked from chat) decides.</summary>
    [Test]
    public async Task Modifier_ConfirmScreen_KeepsSnapshotAmount()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();

        modifier.Apply(GuideScreen("Confirm Buy Order", "§7Order: §a5§7x §fMoondew", (13, "Moondew", "MOONDEW"), (11, "Confirm", null)));

        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(12);
    }

    private async Task<GoalGuideModifier> LoadedModifier()
    {
        var modifier = Modifier();
        var pre = PreRequest(PremPlus);
        modifier.Modify(pre);
        await pre.ToLoad["goalGuide"];
        return modifier;
    }

    private static DataContainer WithPrices(DataContainer data)
    {
        data.bazaarPrices = MoondewPrices.ToImmutableDictionary();
        return data;
    }

    /// <summary>The guide's panel lines as the player reads them.</summary>
    private static string PanelText(DataContainer data) => string.Join("\n", Texts(data.mods.Skip(54).SelectMany(l => l)));

    private static bool IsHighlighted(DataContainer data, int slot) => data.mods[slot].Any(m => m.Type == DescModification.ModType.HIGHLIGHT);

    private static string AppendedLore(DataContainer data, int slot)
        => Strip(data.mods[slot].SingleOrDefault(m => m.Type == DescModification.ModType.APPEND)?.Value);

    /// <summary>The product page outlines both ways to buy, each with its price.</summary>
    [Test]
    public async Task Modifier_ProductPage_OffersOrderAndInstant()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = WithPrices(GuideScreen("Farming ➜ Moondew", (10, "§aBuy Instantly", null), (13, "§aMoondew", "MOONDEW"), (15, "§6Create Buy Order", null)));

        modifier.Apply(data);

        IsHighlighted(data, 10).Should().BeTrue();
        IsHighlighted(data, 15).Should().BeTrue();
        AppendedLore(data, 15).Should().Be("Advisor: ~1.2M, cheaper but waits for sellers");
        AppendedLore(data, 10).Should().Be("Advisor: right away for 1.3M (+12%, +144.0K)");
        PanelText(data).Should().Contain("Step: Create Buy Order (12x Moondew, ~1.2M) or Buy Instantly (1.3M, +12%, +144.0K)");
    }

    /// <summary>Without prices the product page still offers both, without made up numbers.</summary>
    [Test]
    public async Task Modifier_ProductPageWithoutPrices_OffersBothWithoutNumbers()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = GuideScreen("Farming ➜ Moondew", (10, "§aBuy Instantly", null), (13, "§aMoondew", "MOONDEW"), (15, "§6Create Buy Order", null));

        modifier.Apply(data);

        PanelText(data).Should().Contain("Create Buy Order (12x Moondew) or Buy Instantly").And.NotContain("Buy Instantly (");
        AppendedLore(data, 10).Should().Be("Advisor: right away");
    }

    /// <summary>The Instant Buy screen follows the instant buy flow: Custom Amount with the advisor amount, capped by the menu.</summary>
    [Test]
    public async Task Modifier_InstantBuyScreen_FillsCappedAmount()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var capped = GuideScreen("Moondew ➜ Instant Buy", "§7Buy up to §a8§7x", (16, "§aCustom Amount", null), (13, "Moondew", "MOONDEW"));

        modifier.Apply(capped);

        IsHighlighted(capped, 16).Should().BeTrue();
        PanelText(capped).Should().Contain("Custom Amount -> enter 8");
    }

    /// <summary>The order screens keep the buy order flow.</summary>
    [Test]
    public async Task Modifier_OrderScreen_KeepsBuyOrderFlow()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = GuideScreen("How many do you want?", (16, "§aCustom Amount", null), (13, "Moondew", "MOONDEW"));

        modifier.Apply(data);

        IsHighlighted(data, 16).Should().BeTrue();
        PanelText(data).Should().Contain("Custom Amount -> enter 12");
    }

    private static DataContainer WithProducts(DataContainer data, params string[] tags)
    {
        data.bazaarPrices = tags.ToImmutableDictionary(t => t, _ => new Coflnet.Sky.Bazaar.Client.Model.ItemPrice { SellPrice = 10, BuyPrice = 11 });
        return data;
    }

    /// <summary>Regression: the Instant Buy screen of a longer named item ("Moondew Block") is not the advisor item's, nothing is filled.</summary>
    [Test]
    public async Task Modifier_InstantBuyScreenOfLongerName_IsNotFilled()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = GuideScreen("Moondew Block ➜ Instant Buy", (16, "§aCustom Amount", null));

        modifier.Apply(data);

        IsHighlighted(data, 16).Should().BeFalse();
        PanelText(data).Should().NotContain("Custom Amount -> enter");
    }

    /// <summary>Regression: a product page showing another product in its item slot is not offered, even when its title contains the name.</summary>
    [Test]
    public async Task Modifier_ProductPageOfOtherProduct_IsNotOffered()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = WithProducts(GuideScreen("Farming ➜ Moondew Block", (10, "§aBuy Instantly", null), (13, "§aMoondew Block", "MOONDEW_BLOCK"), (15, "§6Create Buy Order", null)),
            "MOONDEW", "MOONDEW_BLOCK");

        modifier.Apply(data);

        IsHighlighted(data, 10).Should().BeFalse();
        IsHighlighted(data, 15).Should().BeFalse();
    }

    /// <summary>Regression: the Confirm Instant Buy screen of another product is not guided as the advisor's purchase.</summary>
    [TestCase("MOONDEW", "Moondew", true)]
    [TestCase("MOONDEW_BLOCK", "Moondew Block", false)]
    public async Task Modifier_ConfirmInstantBuy_OnlyForTheItem(string tag, string name, bool guided)
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        var data = WithProducts(GuideScreen("Confirm Instant Buy", (13, name, tag), (11, "Confirm", null)), "MOONDEW", "MOONDEW_BLOCK");

        modifier.Apply(data);

        PanelText(data).Contains("Confirm the purchase").Should().Be(guided);
    }

    /// <summary>
    /// Regression: the confirm screen is shown before the click, so a cache drop there was re-filled with the old amount.
    /// For ten seconds after a confirm screen every load reads fresh, then normal caching resumes.
    /// </summary>
    [TestCase("Confirm Buy Order")]
    [TestCase("Confirm Instant Buy")]
    public async Task Modifier_ConfirmOfAdvisorItem_ReadsFreshForTenSeconds(string title)
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();
        modifier.Apply(WithProducts(GuideScreen(title, (13, "Moondew", "MOONDEW")), "MOONDEW"));
        // the confirm screen's own next request still sees the pre-purchase snapshot and caches it
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        Stored(Step("todo", "MOONDEW", "Moondew", 7, "bazaar"));
        time.Advance(TimeSpan.FromSeconds(2));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7);
        purchases.GetCachedOpen("u1", "Ekwav", "bazaar").Purchases.Single().Amount.Should().Be(7);
        ApiCalls(Times.Exactly(3));

        time.Advance(AdvisorPurchases.FreshFor);
        await purchases.GetOpen("u1", "Ekwav", "bazaar");
        Stored(Step("todo", "MOONDEW", "Moondew", 3, "bazaar"));
        (await purchases.GetOpen("u1", "Ekwav", "bazaar")).Purchases.Single().Amount.Should().Be(7, "the snapshot is cached again");
        ApiCalls(Times.Exactly(4));
    }

    /// <summary>A confirm screen of another product keeps the cached snapshot.</summary>
    [Test]
    public async Task Modifier_ConfirmOfOtherProduct_KeepsCache()
    {
        Stored(Step("todo", "MOONDEW", "Moondew", 12, "bazaar"));
        var modifier = await LoadedModifier();

        modifier.Apply(WithProducts(GuideScreen("Confirm Buy Order", (13, "Moondew Block", "MOONDEW_BLOCK")), "MOONDEW", "MOONDEW_BLOCK"));
        await purchases.GetOpen("u1", "Ekwav", "bazaar");

        ApiCalls(Times.Once());
    }

    /// <summary>While the buy order fills, the guide only offers buying the rest instantly.</summary>
    [Test]
    public void GuideContext_WaitingForOrder_IsInstantBuyOfTheRest()
    {
        var ctx = AdvisorGuideSource.ToContext(new AdvisorItem("MOONDEW", "Moondew", 0, 5), true);

        ctx.Kind.Should().Be(StepKind.InstaBuy);
        ctx.Quantity.Should().Be(5);
        AdvisorGuideSource.OffersInstantBuy(ctx).Should().BeFalse();
        AdvisorGuideSource.OffersInstantBuy(AdvisorGuideSource.ToContext(new AdvisorItem("MOONDEW", "Moondew", 12, 0), true)).Should().BeTrue();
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
