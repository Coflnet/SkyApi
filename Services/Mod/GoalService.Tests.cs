using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mod.Tests;

/// <summary>Tests for <see cref="GoalService"/>.</summary>
[TestFixture]
public class GoalServiceTests
{
    private Mock<IModUserPublisher> publisher;
    private Mock<ISettingsApi> settingsApi;
    private Mock<ICraftsApi> craftsApi;
    private Mock<IForgeApi> forgeApi;
    private GoalList list;
    private GoalService service;

    /// <summary>Builds a service with an in-memory goal list.</summary>
    [SetUp]
    public void Setup()
    {
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create();
    }

    /// <summary>Creates a service wired to mocks, shared with the controller tests.</summary>
    internal static (GoalService, Mock<IModUserPublisher>, Mock<ISettingsApi>, Mock<ICraftsApi>, Mock<IForgeApi>, GoalList) Create(CookieState cookie = CookieState.Unknown, IPlayerStateApi stateApi = null)
    {
        var publisher = new Mock<IModUserPublisher>();
        var settingsApi = new Mock<ISettingsApi>();
        settingsApi.Setup(s => s.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(HttpStatusCode.NoContent, null));
        var settings = new SettingsService(new Mock<IConfiguration>().Object, Mock.Of<ILogger<SettingsService>>(), settingsApi.Object);
        var cookies = new Mock<IBoosterCookieService>();
        cookies.Setup(c => c.Get(It.IsAny<string>())).ReturnsAsync(cookie);
        var crafts = new Mock<ICraftsApi>();
        var forge = new Mock<IForgeApi>();
        var list = new GoalList();
        var service = new GoalService(settings, publisher.Object, cookies.Object, stateApi ?? Mock.Of<IPlayerStateApi>(),
            new GoalPlanner(crafts.Object, forge.Object), new ServiceCollection().BuildServiceProvider(),
            Mock.Of<ILogger<GoalService>>())
        {
            HolderFactory = _ => Task.FromResult(new GoalListHolder(() => list)),
            BazaarTagSource = () => new HashSet<string> { "BZ" }
        };
        return (service, publisher, settingsApi, crafts, forge, list);
    }

    private static Item I(string tag, int count) => new() { Tag = tag, Count = (byte)count };

    private static List<Item> Inventory(int size, params (int index, string tag, int count)[] items)
    {
        var result = Enumerable.Range(0, size).Select(_ => new Item()).ToList();
        foreach (var (index, tag, count) in items)
            result[index] = I(tag, count);
        return result;
    }

    private static Goal BuyGoal(string tag = "X", long qty = 2) => new()
    {
        Title = "g",
        RootItemTag = tag,
        Quantity = qty,
        Root = new GoalStep { Kind = StepKind.BuyOrder, ItemTag = tag, Quantity = qty }
    };

    /// <summary>A 46 slot screen only counts the player slots 9..44.</summary>
    [Test]
    public void ExtractCounts_SmallInventory_UsesSlots9To44()
    {
        var items = Inventory(46, (5, "A", 1), (9, "B", 2), (44, "B", 3), (45, "C", 4), (10, "SKYBLOCK_MENU", 1));
        GoalService.ExtractCounts(items).Should().BeEquivalentTo(new Dictionary<string, long> { ["B"] = 5 });
    }

    /// <summary>A container screen only counts the last 36 slots.</summary>
    [Test]
    public void ExtractCounts_Container_UsesLast36()
    {
        var items = Inventory(90, (10, "A", 1), (53, "A", 9), (54, "B", 2), (89, "B", 3));
        GoalService.ExtractCounts(items).Should().BeEquivalentTo(new Dictionary<string, long> { ["B"] = 5 });
    }

    /// <summary>DoneAt is stored once and an unchanged inventory is not pushed again.</summary>
    [Test]
    public async Task OnInventory_PersistsDoneOnce_PushesOnce()
    {
        list.Goals.Add(BuyGoal());
        list.FocusId = list.Goals[0].Id;
        var items = Inventory(46, (10, "X", 2));

        await service.OnInventory("u1", "Steve", items);
        await service.OnInventory("u1", "Steve", items);

        list.Goals[0].Root.DoneAt.Should().NotBeNull();
        settingsApi.Verify(s => s.UpdateSettingAsync("u1", "goals", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Once);
    }

    /// <summary>Without goals nothing is evaluated or pushed.</summary>
    [Test]
    public async Task OnInventory_NoGoals_DoesNothing()
    {
        await service.OnInventory("u1", "Steve", Inventory(46, (10, "X", 2)));
        publisher.Verify(p => p.DisplayForUser(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
    }

    /// <summary>Only unfinished forge steps require a player-state lookup.</summary>
    [TestCase(false, false, 0)]
    [TestCase(true, false, 1)]
    [TestCase(true, true, 0)]
    public async Task OnInventory_OnlyLoadsPlayerStateForPendingForge(bool forge, bool completed, int calls)
    {
        var state = new Mock<IPlayerStateApi>();
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create(stateApi: state.Object);
        var goal = BuyGoal();
        goal.Root.Kind = StepKind.Craft;
        goal.Root.Children.Add(new GoalStep { Kind = forge ? StepKind.Forge : StepKind.BuyOrder,
            ItemTag = "PART", Quantity = 1, DoneAt = completed ? DateTime.UtcNow : null });
        list.Goals.Add(goal);

        await service.OnInventory("u1", "Steve", Inventory(46));

        state.Verify(s => s.PlayerStatePlayerIdExtractedGetAsync("Steve", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(calls));
    }

    /// <summary>Reuse request settings without another HTTP lookup, including the NoCookie override.</summary>
    [Test]
    public async Task OnInventory_ReusesLoadedDescriptionSettingsForCookieGuidance()
    {
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create(CookieState.Active);
        list.Goals.Add(BuyGoal("BZ"));

        await service.OnInventory("u1", "Steve", Inventory(46), description: new() { NoCookie = true });

        settingsApi.Verify(s => s.GetSettingWithHttpInfoAsync("u1", "description", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        service.GetGuideContext("Steve").HasCookie.Should().BeFalse();
    }

    /// <summary>A subscription replacement during a lookup must not be overwritten with the old list.</summary>
    [Test]
    public async Task OnInventory_PersistsCurrentListWhenSubscriptionReplacesItDuringForgeLookup()
    {
        var state = new Mock<IPlayerStateApi>();
        var lookup = new TaskCompletionSource<PlayerState.Client.Model.ExtractedInfo>();
        state.Setup(s => s.PlayerStatePlayerIdExtractedGetAsync("Steve", It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(lookup.Task);
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create(stateApi: state.Object);
        var old = BuyGoal();
        old.Root.Kind = StepKind.Forge;
        var current = new GoalList { Goals = { old } };
        service.HolderFactory = _ => Task.FromResult(new GoalListHolder(() => current));
        var refresh = service.OnInventory("u1", "Steve", Inventory(46, (10, "X", 2)));
        var replacement = BuyGoal();
        current = new GoalList { Goals = { replacement } };

        lookup.SetResult(new());
        await refresh;

        replacement.Root.DoneAt.Should().NotBeNull();
        settingsApi.Verify(s => s.UpdateSettingAsync("u1", "goals",
            It.Is<string>(json => json.Contains(replacement.Id) && !json.Contains(old.Id)),
            It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Reset cannot make two active flips claim the same item orders.</summary>
    [Test]
    public async Task Reset_RejectsAnotherActiveBazaarFlipForSameItem()
    {
        var goal = BuyGoal();
        goal.BazaarFlip = new();
        var other = BuyGoal();
        other.BazaarFlip = new();
        list.Goals.AddRange(new[] { goal, other });
        var created = goal.CreatedAt;

        var reset = () => service.Reset("u1", goal.Id);

        (await reset.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be("bazaar_goal_active");
        goal.CreatedAt.Should().Be(created);
        settingsApi.Verify(s => s.UpdateSettingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Open buy orders mark the matching todo buy step as ordered.</summary>
    [Test]
    public async Task OnBazaarOrders_SetsOrderedAt()
    {
        var goal = BuyGoal("X", 5);
        list.Goals.Add(goal);
        await service.OnBazaarOrders("u1", new[] { ("X", true, 5L), ("Y", false, 1L) });
        goal.Root.OrderedAt.Should().NotBeNull();
        settingsApi.Verify(s => s.UpdateSettingAsync("u1", "goals", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Sell orders do not count as ordered.</summary>
    [Test]
    public async Task OnBazaarOrders_SellOrder_Ignored()
    {
        var goal = BuyGoal("X", 5);
        list.Goals.Add(goal);
        await service.OnBazaarOrders("u1", new[] { ("X", false, 5L) });
        goal.Root.OrderedAt.Should().BeNull();
    }

    /// <summary>Removing the last goal clears the hud.</summary>
    [Test]
    public async Task Remove_LastGoal_PushesClear()
    {
        var goal = BuyGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;

        (await service.Remove("u1", goal.Id)).Should().BeTrue();

        list.Goals.Should().BeEmpty();
        publisher.Verify(p => p.DisplayForUser("u1", It.Is<InfoDisplayDto>(d => d.Clear && d.Id == 3)), Times.Once);
    }

    /// <summary>Unknown ids are reported.</summary>
    [Test]
    public async Task Remove_Unknown_ReturnsFalse()
    {
        (await service.Remove("u1", "nope")).Should().BeFalse();
    }

    /// <summary>The panel lists the actionable bazaar steps of the focus goal with the search command.</summary>
    [Test]
    public async Task GetPanel_ListsActionableBazaarSteps()
    {
        var goal = BuyGoal("X", 7);
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));

        var panel = service.GetPanel("Steve");

        panel.Entries.Should().ContainSingle();
        panel.Entries[0].Amount.Should().Be(7);
        panel.Entries[0].Command.Should().StartWith("/cofl bzorder search 7 ");
    }

    private static Goal TwoSameItemGoal() => new()
    {
        Title = "g",
        RootItemTag = "R",
        Quantity = 1,
        Root = new GoalStep
        {
            Kind = StepKind.Craft,
            ItemTag = "R",
            Quantity = 1,
            Children =
            {
                new GoalStep { Id = "s1", Kind = StepKind.BuyOrder, ItemTag = "X", Quantity = 15 },
                new GoalStep { Id = "s2", Kind = StepKind.BuyOrder, ItemTag = "X", Quantity = 17 },
            }
        }
    };

    /// <summary>Two actionable steps of one item show as one panel row with the summed amount.</summary>
    [Test]
    public async Task GetPanel_MergesSameItem()
    {
        var goal = TwoSameItemGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));

        var panel = service.GetPanel("Steve");

        panel.Entries.Should().ContainSingle();
        panel.Entries[0].Amount.Should().Be(32);
        panel.Entries[0].Command.Should().StartWith("/cofl bzorder search 32 ");
    }

    /// <summary>The guide context carries the merged quantity and the id of a real step.</summary>
    [Test]
    public async Task GetGuideContext_UsesMergedQuantity()
    {
        var goal = TwoSameItemGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));

        var ctx = service.GetGuideContext("Steve");

        ctx.Quantity.Should().Be(32);
        ctx.Step.Id.Should().Be("s1");
    }

    /// <summary>Ordering the merged line marks every merged step, but not steps that are not actionable.</summary>
    [Test]
    public async Task MarkOrdered_MarksMergedStepsOnly()
    {
        var goal = TwoSameItemGoal();
        goal.Root.Children.Add(new GoalStep { Id = "s3", Kind = StepKind.BuyOrder, ItemTag = "X", Quantity = 4, DoneAt = DateTime.UtcNow });
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));
        settingsApi.Invocations.Clear();

        await service.MarkOrdered("Steve", "s1");

        goal.Root.Children[0].OrderedAt.Should().NotBeNull();
        goal.Root.Children[1].OrderedAt.Should().NotBeNull();
        goal.Root.Children[2].OrderedAt.Should().BeNull();
        settingsApi.Verify(s => s.UpdateSettingAsync("u1", "goals", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>An unchanged hud is pushed again after the refresh interval, without a new expectation.</summary>
    [Test]
    public async Task OnInventory_RepushesUnchangedHudAfterInterval()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        service.Now = () => now;
        var goal = BuyGoal("X", 7);
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        var items = Inventory(46);

        await service.OnInventory("u1", "Steve", items);
        now = now.AddSeconds(10);
        await service.OnInventory("u1", "Steve", items);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Once);

        now = now.AddSeconds(GoalService.HudRefreshInterval.TotalSeconds + 1);
        await service.OnInventory("u1", "Steve", items);

        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Exactly(2));
        publisher.Verify(p => p.ExpectForUser("u1", It.IsAny<string>(), It.IsAny<int>()), Times.Once);
    }

    /// <summary>An awaited inventory evaluation makes the matching next step available to description guides.</summary>
    [Test]
    public async Task OnInventory_UpdatesGuideBeforeReturning()
    {
        var goal = new Goal
        {
            Title = "Craft X", RootItemTag = "CRAFTED_X", Quantity = 1,
            Root = new GoalStep
            {
                Kind = StepKind.Craft, ItemTag = "CRAFTED_X", Quantity = 1,
                Children = { new GoalStep { Kind = StepKind.BuyOrder, ItemTag = "X", Quantity = 2 } }
            }
        };
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));
        service.GetGuideContext("Steve").Kind.Should().Be(StepKind.BuyOrder);
        await service.OnInventory("u1", "Steve", Inventory(46, (10, "X", 2)));
        service.GetGuideContext("Steve").Kind.Should().Be(StepKind.Craft);
    }

    /// <summary>A reconnect restores identical HUD and expected command immediately; regular uploads stay deduplicated.</summary>
    [Test]
    public async Task OnInventory_ForcedRefreshRepushesHudAndExpectedCommandBeforeInterval()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        service.Now = () => now;
        var goal = BuyGoal("X", 7);
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        var items = Inventory(46);

        await service.OnInventory("u1", "Steve", items);
        await service.OnInventory("u1", "Steve", items);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Once);
        publisher.Verify(p => p.ExpectForUser("u1", It.IsAny<string>(), It.IsAny<int>()), Times.Once);

        await service.OnInventory("u1", "Steve", items, force: true);
        await service.OnInventory("u1", "Steve", items);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Exactly(2));
        publisher.Verify(p => p.ExpectForUser("u1", It.IsAny<string>(), It.IsAny<int>()), Times.Exactly(2));
    }

    private const string FullUuid = "70e3559483ce4da8b1c2d3e4f5a6b7c8";

    private static Goal Necron() => new()
    {
        Title = "Necron's Leggings",
        RootItemTag = "NECRON_LEGGINGS",
        Quantity = 1,
        Root = new GoalStep
        {
            Id = "root", Kind = StepKind.Craft, ItemTag = "NECRON_LEGGINGS", Quantity = 1,
            Children =
            {
                new GoalStep { Id = "bz", Kind = StepKind.InstaBuy, ItemTag = "HANDLE", Quantity = 8 },
                new GoalStep { Id = "ah", Kind = StepKind.Auction, ItemTag = "WITHER_LEGGINGS", Quantity = 1, UnitPrice = 2_500_000 },
            }
        }
    };

    private InfoDisplayDto LastHud() => (InfoDisplayDto)publisher.Invocations.Last(i => i.Method.Name == nameof(IModUserPublisher.DisplayForUser)).Arguments[1];

    /// <summary>The auction line is first, links the full uuid from the lowest bin source and states the lost profit.</summary>
    [Test]
    public async Task Hud_AuctionFirstWithFullUuidFromLowestBinSource()
    {
        service.LowestBinSource = tag => Task.FromResult(tag == "WITHER_LEGGINGS" ? new AuctionOffer(FullUuid, 2_900_000) : null);
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        var hud = LastHud();
        hud.StepLines()[0].OnClick.Should().MatchRegex("^/viewauction [0-9a-f]{32}$");
        hud.StepLines()[0].Text.Should().Contain("(auction)").And.EndWith("§c-400k profit");
        hud.StepLines()[1].Text.Should().StartWith("§7then Buy 8x");
        publisher.Verify(p => p.ExpectForUser("u1", "/viewauction " + FullUuid, It.IsAny<int>()), Times.Once);
    }

    /// <summary>The header line cancels the goal; the command the mod expects next is the first step's, never the cancel.</summary>
    [Test]
    public async Task Hud_HeaderCancelsGoal_ExpectedCommandIsTheFirstStep()
    {
        service.LowestBinSource = tag => Task.FromResult(tag == "WITHER_LEGGINGS" ? new AuctionOffer(FullUuid, 2_900_000) : null);
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().Lines[0].OnClick.Should().Be("/cofl goal cancel " + list.Goals[0].Id);
        publisher.Verify(p => p.ExpectForUser("u1", It.Is<string>(c => c.StartsWith("/cofl goal")), It.IsAny<int>()), Times.Never);
        publisher.Verify(p => p.ExpectForUser("u1", "/viewauction " + FullUuid, It.IsAny<int>()), Times.Once);
    }

    /// <summary>A short (17 character) sniper id is not a valid auction uuid, the line opens the auction house instead.</summary>
    [Test]
    public async Task Hud_ShortAuctionId_FallsBackToAh()
    {
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create(CookieState.Active);
        service.LowestBinSource = _ => Task.FromResult(new AuctionOffer("70e3559483ce4da8b", 2_500_000));
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().StepLines()[0].OnClick.Should().Be("/ah");
    }

    /// <summary>Offers are cached for 20 seconds and a changed cheapest auction changes the pushed hud.</summary>
    [Test]
    public async Task Hud_OfferCachedFor20Seconds_ThenRefreshed()
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        service.Now = () => now;
        var price = 2_500_000L;
        var lookups = 0;
        service.LowestBinSource = _ => { lookups++; return Task.FromResult(new AuctionOffer(FullUuid, price)); };
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;
        var items = Inventory(46);

        await service.OnInventory("u1", "Steve", items);
        price = 3_000_000;
        now = now.AddSeconds(19);
        await service.OnInventory("u1", "Steve", items);
        lookups.Should().Be(1);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Once);

        now = now.AddSeconds(2);
        await service.OnInventory("u1", "Steve", items);

        lookups.Should().Be(2);
        publisher.Verify(p => p.DisplayForUser("u1", It.IsAny<object>()), Times.Exactly(2));
        LastHud().StepLines()[0].Text.Should().Contain("3m");
    }

    /// <summary>Without a bin the line keeps the plain auction text.</summary>
    [Test]
    public async Task Hud_NoOffer_PlainAuctionLine()
    {
        (service, publisher, settingsApi, craftsApi, forgeApi, list) = Create(CookieState.Active);
        service.LowestBinSource = _ => Task.FromResult<AuctionOffer>(null);
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().StepLines()[0].OnClick.Should().Be("/ah");
        LastHud().StepLines()[0].Text.Should().EndWith("(auction)");
    }

    /// <summary>Regression: without a booster cookie /ah is rejected by Hypixel, the line gets no click and no expect push.</summary>
    [Test]
    public async Task Hud_NoCookie_AuctionWithoutUuid_HasNoAhCommand()
    {
        service.LowestBinSource = _ => Task.FromResult(new AuctionOffer("70e3559483ce4da8b", 2_500_000));
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().StepLines()[0].OnClick.Should().BeNull();
        LastHud().StepLines()[0].Text.Should().EndWith("at the Auction Master");
        publisher.Verify(p => p.ExpectForUser("u1", "/ah", It.IsAny<int>()), Times.Never);
    }

    /// <summary>Without a cookie a plain auction line says where to go instead of running /ah.</summary>
    [Test]
    public async Task Hud_NoCookie_NoOffer_AuctionLineHasNoCommand()
    {
        service.LowestBinSource = _ => Task.FromResult<AuctionOffer>(null);
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().StepLines()[0].OnClick.Should().BeNull();
        LastHud().StepLines()[0].Hover.Should().Contain("Auction Master");
        publisher.Verify(p => p.ExpectForUser("u1", "/ah", It.IsAny<int>()), Times.Never);
    }

    /// <summary>The guide reads the cached offer and never looks it up itself.</summary>
    [Test]
    public async Task GetGuideContext_AuctionStepFirstWithCachedOffer()
    {
        var lookups = 0;
        service.LowestBinSource = _ => { lookups++; return Task.FromResult(new AuctionOffer(FullUuid, 2_500_000)); };
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;
        await service.OnInventory("u1", "Steve", Inventory(46));
        lookups = 0;

        var ctx = service.GetGuideContext("Steve");

        ctx.Kind.Should().Be(StepKind.Auction);
        ctx.Offer.Should().Be(new AuctionOffer(FullUuid, 2_500_000));
        lookups.Should().Be(0);
    }

    /// <summary>The panel names the pending auction item so the bazaar rows are not bought first.</summary>
    [Test]
    public async Task GetPanel_NamesPendingAuction()
    {
        service.LowestBinSource = _ => Task.FromResult<AuctionOffer>(null);
        list.Goals.Add(Necron());
        list.FocusId = list.Goals[0].Id;
        await service.OnInventory("u1", "Steve", Inventory(46));

        var panel = service.GetPanel("Steve");

        panel.FirstAuctionName.Should().NotBeNullOrEmpty();
        panel.Entries.Should().ContainSingle().Which.Amount.Should().Be(8);
    }

    /// <summary>Without a pending auction the panel has no hint.</summary>
    [Test]
    public async Task GetPanel_NoAuction_NoHint()
    {
        var goal = BuyGoal("X", 7);
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46));

        service.GetPanel("Steve").FirstAuctionName.Should().BeNull();
    }

    private const string Legs = "NECRON_LEGGINGS";

    private Goal SellGoal() => new()
    {
        Title = "Legs",
        RootItemTag = Legs,
        Quantity = 1,
        Root = new GoalStep
        {
            Id = "sell", Kind = StepKind.Sell, ItemTag = Legs, Quantity = 1,
            Children = { new GoalStep { Id = "craft", Kind = StepKind.Craft, ItemTag = Legs, Quantity = 1 } }
        }
    };

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
            await Task.Delay(20);
    }

    private int DisplayPushes => publisher.Invocations.Count(i => i.Method.Name == nameof(IModUserPublisher.DisplayForUser));

    /// <summary>A list change made outside this pod (chat completed the Sell step) is shown on the hud once.</summary>
    [Test]
    public async Task ListChangedOutside_PushesCompleteLineOnce()
    {
        GoalListHolder holder = null;
        service.HolderFactory = _ => Task.FromResult(holder = new GoalListHolder(() => list));
        var goal = SellGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46, (10, Legs, 1)));
        goal.Root.DoneAt.Should().BeNull();
        var before = DisplayPushes;

        goal.Root.DoneAt = DateTime.UtcNow;
        holder.RaiseChanged();
        await Eventually(() => DisplayPushes > before);
        holder.RaiseChanged();
        await Task.Delay(200);

        DisplayPushes.Should().Be(before + 1);
        LastHud().StepLines().Select(l => l.Text).Should().Contain(t => t.Contains("Goal complete"));
    }

    /// <summary>A change that does not alter the hud pushes nothing.</summary>
    [Test]
    public async Task ListChangedOutside_SameHud_PushesNothing()
    {
        GoalListHolder holder = null;
        service.HolderFactory = _ => Task.FromResult(holder = new GoalListHolder(() => list));
        var goal = SellGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46, (10, Legs, 1)));
        var before = DisplayPushes;

        holder.RaiseChanged();
        await Task.Delay(300);

        DisplayPushes.Should().Be(before);
    }

    /// <summary>A pod that never showed the hud of the user has no inventory and leaves the push to the pod that did.</summary>
    [Test]
    public async Task ListChangedOutside_HudNeverShownHere_PushesNothing()
    {
        GoalListHolder holder = null;
        service.HolderFactory = _ => Task.FromResult(holder = new GoalListHolder(() => list));
        var goal = SellGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.EnsureLoaded("u1", "Steve");
        var before = DisplayPushes;

        goal.Root.DoneAt = DateTime.UtcNow;
        holder.RaiseChanged();
        await Task.Delay(300);

        DisplayPushes.Should().Be(before);
    }

    /// <summary>A failing refresh in the change callback is logged and never thrown.</summary>
    [Test]
    public async Task ListChangedOutside_FailingRefresh_DoesNotThrow()
    {
        GoalListHolder holder = null;
        service.HolderFactory = _ => Task.FromResult(holder = new GoalListHolder(() => list));
        var goal = SellGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46, (10, Legs, 1)));
        publisher.Setup(p => p.DisplayForUser(It.IsAny<string>(), It.IsAny<object>())).ThrowsAsync(new InvalidOperationException("down"));

        goal.Root.DoneAt = DateTime.UtcNow;
        Assert.DoesNotThrow(() => holder.RaiseChanged());
        await Task.Delay(300);
    }

    private async Task<(GoalListHolder holder, Goal goal)> CompletedSellGoal()
    {
        GoalListHolder holder = null;
        service.HolderFactory = _ => Task.FromResult(holder = new GoalListHolder(() => list));
        var goal = SellGoal();
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        await service.OnInventory("u1", "Steve", Inventory(46, (10, Legs, 1)));
        goal.Root.DoneAt = DateTime.UtcNow;
        var before = DisplayPushes;
        holder.RaiseChanged();
        await Eventually(() => DisplayPushes > before);
        LastHud().StepLines().Select(l => l.Text).Should().Contain(t => t.Contains("Goal complete"));
        return (holder, goal);
    }

    /// <summary>The click lines of a completed goal never trigger a chat hint push.</summary>
    [Test]
    public async Task CompletedGoal_DoesNotPushExpect()
    {
        await CompletedSellGoal();

        publisher.Verify(p => p.ExpectForUser(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }

    /// <summary>Removing the last goal outside clears the hud once.</summary>
    [Test]
    public async Task OutsideRemoveOfLastGoal_ClearsHudOnce()
    {
        var (holder, goal) = await CompletedSellGoal();
        var before = DisplayPushes;

        list.Goals.Remove(goal);
        list.FocusId = null;
        holder.RaiseChanged();
        await Eventually(() => DisplayPushes > before);
        holder.RaiseChanged();
        await Task.Delay(200);

        DisplayPushes.Should().Be(before + 1);
        LastHud().Clear.Should().BeTrue();
    }

    /// <summary>Removing the focused goal outside shows the remaining goal.</summary>
    [Test]
    public async Task OutsideRemoveOfFocusedGoal_ShowsRemainingGoal()
    {
        var (holder, goal) = await CompletedSellGoal();
        var other = BuyGoal("OTHER", 2);
        other.Title = "Other goal";
        list.Goals.Add(other);
        var before = DisplayPushes;

        list.Goals.Remove(goal);
        // the focus still points to the removed goal
        holder.RaiseChanged();
        await Eventually(() => DisplayPushes > before);

        LastHud().Lines[0].Text.Should().Contain("Other goal");
        LastHud().Clear.Should().BeFalse();
    }

    /// <summary>Resetting a completed goal outside shows its first step again.</summary>
    [Test]
    public async Task OutsideResetOfCompletedGoal_ShowsStepAgain()
    {
        var (holder, goal) = await CompletedSellGoal();
        var before = DisplayPushes;

        GoalProgressEvaluator.Reset(goal);
        holder.RaiseChanged();
        await Eventually(() => DisplayPushes > before);

        var texts = LastHud().StepLines().Select(l => l.Text).ToList();
        texts.Should().NotContain(t => t.Contains("Goal complete"));
        texts.Should().NotBeEmpty();
        // the crafted item is still in the last known inventory, so the sell step is next (no cookie: no command)
        texts[0].Should().Contain("Sell");
    }

    private static Coflnet.Sky.Api.Models.Bazaar.BazaarPlanOrder PlanOrder(string tag = "X") => new()
    {
        ItemTag = tag, ItemName = "Item X", Mode = "Active", OriginalQuantity = 64, EntryPrice = 10, ExitPrice = 15, SellTaxRate = 0.0125,
        TaxSource = "Assumption", EstimatedNetProfit = 300, CapitalLockHorizonHours = 1, Confidence = new() { Status = "NotApplicable" }
    };

    private static Coflnet.Sky.Api.Models.Bazaar.BazaarPlanQuote PlanQuote() => new()
    {
        QuoteId = "q1", GeneratedAt = DateTime.UtcNow, ExpiresAt = DateTime.UtcNow.AddMinutes(3)
    };

    /// <summary>A plan goal is a guided flip, and an unfinished flip of the same item blocks the next one.</summary>
    [Test]
    public async Task AddBazaarPlan_RejectsSecondActiveFlipForSameItem()
    {
        var goal = await service.AddBazaarPlan("u1", PlanOrder(), PlanQuote());

        goal.BazaarFlip.Should().NotBeNull();
        goal.Root.Kind.Should().Be(StepKind.Sell);
        goal.Quantity.Should().Be(64);
        goal.Plan.QuoteId.Should().Be("q1");
        list.FocusId.Should().Be(goal.Id);
        var second = async () => await service.AddBazaarPlan("u1", PlanOrder(), PlanQuote());
        (await second.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be("bazaar_goal_active");
        list.Goals.Should().HaveCount(1);
        // another item is independent
        await service.AddBazaarPlan("u1", PlanOrder("Y"), PlanQuote());
        list.Goals.Should().HaveCount(2);
    }

    private Goal WolfToothFlip(string mode = "Active")
    {
        var goal = new Goal
        {
            Title = "Bazaar flip: Wolf Tooth ×4383", RootItemTag = "WOLF_TOOTH", Quantity = 4383, BazaarFlip = new(),
            Root = new GoalStep { Kind = StepKind.Sell, ItemTag = "WOLF_TOOTH", Quantity = 4383 },
            // quoted half an hour ago when the best buy order was 376.5
            Plan = new BazaarPlanInfo { Mode = mode, GeneratedAt = DateTime.UtcNow.AddMinutes(-30), OriginalQuantity = 4383, EntryPrice = 376.6,
                ExitPrice = 390, SellTaxRate = 0.0125 }
        };
        list.Goals.Add(goal);
        list.FocusId = goal.Id;
        return goal;
    }

    private static List<Item> ProductPage(string tag, string topOrders) => BazaarTopOrderReaderTests.BazaarScreen(54,
        (13, "§aProduct", tag, ""), (15, "§aCreate Buy Order", null, topOrders));

    private static List<Item> WolfToothPayScreen() => BazaarTopOrderReaderTests.BuyPriceScreen(BazaarTopOrderReaderTests.WolfToothCustomPriceLore);

    private double? GuidePrice() => service.GetGuideContext("Steve").Step.UnitPrice;

    private string GuidePanel(List<Item> screen)
    {
        var data = new Description.DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = "How much do you want to pay?", Version = 4 },
            Items = screen,
            auctionRepresent = screen.Select(i => (new SaveAuction { ItemName = i.ItemName, Tag = i.Tag }, new string[0])).ToList(),
            mods = screen.Select(_ => new List<DescModification>()).ToList(),
            mcName = "Steve"
        };
        new Description.GoalGuideModifier(() => service).Apply(data);
        return string.Join("\n", data.mods.Skip(screen.Count).SelectMany(l => l).Select(m => m.Value));
    }

    /// <summary>
    /// Regression: on the price screen the guide said "Custom price -> enter 376.6" (the quote's entry) while the screen listed
    /// three better orders up to 376.9, and the hud said "@ 377". Both now re-apply the Active rule to the open order book.
    /// </summary>
    [Test]
    public async Task PayScreen_RefreshesStaleEntryPriceOfHudAndGuide()
    {
        WolfToothFlip();
        await service.OnInventory("u1", "Steve", ProductPage("WOLF_TOOTH", BazaarTopOrderReaderTests.TopOrders("376.7")));
        GuidePrice().Should().Be(376.8);
        LastHud().StepLines()[0].Text.Should().EndWith("§7@ §6376.8");

        var pay = WolfToothPayScreen();
        await service.OnInventory("u1", "Steve", pay);

        GuidePrice().Should().Be(377.0);
        LastHud().StepLines()[0].Text.Should().Be("§aPlace buy order: 4,383x WOLF_TOOTH §7@ §6377");
        GuidePanel(pay).Should().Contain("Custom price -\\u003E enter 377").And.Contain("set price \\u00A7e377")
            .And.NotContain("376.6").And.NotContain("no margin");
    }

    /// <summary>A refreshed price without margin after tax keeps the price but warns on the hud and on the guide step.</summary>
    [Test]
    public async Task PayScreen_WithoutMarginWarnsOnHudAndGuide()
    {
        WolfToothFlip();
        await service.OnInventory("u1", "Steve", ProductPage("WOLF_TOOTH", BazaarTopOrderReaderTests.TopOrders("386.0")));
        var pay = BazaarTopOrderReaderTests.BuyPriceScreen(BazaarTopOrderReaderTests.TopOrders("386.0"));
        await service.OnInventory("u1", "Steve", pay);

        GuidePrice().Should().Be(386.1);
        LastHud().StepLines()[0].Text.Should().StartWith(BazaarFlipProgress.NoMarginWarning);
        GuidePanel(pay).Should().Contain("no margin at current top order, re-quote").And.Contain("enter 386.1");
    }

    /// <summary>A price screen is attributed to the product page opened before it, never to the goal item by default.</summary>
    [Test]
    public async Task PayScreen_WithoutProductPageOfTheItemKeepsPlannedPrice()
    {
        WolfToothFlip();
        await service.OnInventory("u1", "Steve", ProductPage("ENCHANTED_BONE", ""));
        await service.OnInventory("u1", "Steve", WolfToothPayScreen());

        GuidePrice().Should().Be(376.6);
    }

    /// <summary>The price screen belongs to the latest product page: Wolf Tooth, then another item, then the price screen.</summary>
    [Test]
    public async Task PayScreen_AfterAnotherProductPageDoesNotCreditTheGoalItem()
    {
        WolfToothFlip();
        await service.OnInventory("u1", "Steve", ProductPage("WOLF_TOOTH", ""));
        await service.OnInventory("u1", "Steve", ProductPage("ENCHANTED_BONE", ""));
        await service.OnInventory("u1", "Steve", WolfToothPayScreen());

        GuidePrice().Should().Be(376.6);
    }

    /// <summary>A price screen opened more than five minutes after the product page is not attributed to it.</summary>
    [Test]
    public async Task PayScreen_AttributionExpiresAfterFiveMinutes()
    {
        WolfToothFlip();
        var t0 = DateTime.UtcNow;
        service.Now = () => t0;
        await service.OnInventory("u1", "Steve", ProductPage("WOLF_TOOTH", ""));
        service.Now = () => t0 + GoalService.ProductPageAttribution + TimeSpan.FromSeconds(1);
        await service.OnInventory("u1", "Steve", WolfToothPayScreen());
        GuidePrice().Should().Be(376.6);

        service.Now = () => t0 + GoalService.ProductPageAttribution;
        await service.OnInventory("u1", "Steve", WolfToothPayScreen());
        GuidePrice().Should().Be(377.0, "exactly at the limit still counts");
    }

    /// <summary>Investing plans bid a policy quantile, the open order book does not change their entry.</summary>
    [Test]
    public async Task PayScreen_InvestingPlanKeepsPlannedPrice()
    {
        WolfToothFlip("Investing");
        await service.OnInventory("u1", "Steve", ProductPage("WOLF_TOOTH", BazaarTopOrderReaderTests.TopOrders("376.7")));
        await service.OnInventory("u1", "Steve", WolfToothPayScreen());

        GuidePrice().Should().Be(376.6);
        LastHud().StepLines()[0].Text.Should().EndWith("§7@ §6376.6");
    }

    /// <summary>The represented auction tag names enchantment products, whose NBT id is ENCHANTED_BOOK.</summary>
    [Test]
    public async Task ProductPage_UsesRepresentedTag()
    {
        var goal = WolfToothFlip();
        goal.RootItemTag = goal.Root.ItemTag = "ENCHANTMENT_SHARPNESS_5";
        var page = ProductPage("ENCHANTED_BOOK", BazaarTopOrderReaderTests.TopOrders("1,000.0"));
        var represented = page.Select((_, i) => i == 13 ? "ENCHANTMENT_SHARPNESS_5" : null).ToList();

        await service.OnInventory("u1", "Steve", page, representedTags: represented);

        GuidePrice().Should().Be(1000.1);
    }

    /// <summary>Soulflow Engine goal planned while the Null Sphere buy side was wiped: spheres ordered at 3.12 to craft Null Ovoid.</summary>
    private static Goal SoulflowGoal()
    {
        var spheres = new GoalStep { Kind = StepKind.BuyOrder, ItemTag = "NULL_SPHERE", Quantity = 8192, UnitPrice = 3.12 };
        var ovoid = new GoalStep { Kind = StepKind.Craft, ItemTag = "NULL_OVOID", Quantity = 64, Children = { spheres } };
        return new Goal { Title = "Soulflow Engine", RootItemTag = "SOULFLOW_ENGINE", Quantity = 1,
            Root = new GoalStep { Kind = StepKind.Craft, ItemTag = "SOULFLOW_ENGINE", Quantity = 1, Children = { ovoid } } };
    }

    private static CraftAcquisitionPlan PlanNode(string tag, long qty, double craft, double buy, params CraftAcquisitionPlan[] ingredients)
        => new(itemId: tag, quantity: qty, method: craft < buy ? "craft" : "buy", craftCost: craft, craftEnough: true, directBuyCost: buy,
            directBuyEnough: true, ingredients: ingredients.ToList(), purchases: new());

    /// <summary>The hud warns below the steps when the top buy order recovered far above the planned order price.</summary>
    [Test]
    public async Task Hud_WarnsWhenABuyOrderPriceRecovered()
    {
        list.Goals.Add(SoulflowGoal());
        service.TopBuyOrderSource = tag => tag == "NULL_SPHERE" ? 200.2 : null;

        await service.OnInventory("u1", "Steve", Inventory(46));

        var lines = LastHud().StepLines();
        lines[0].Text.Should().Contain("Order 8192x NULL_SPHERE");
        lines.Should().Contain(l => l.Text == "§c⚠ NULL_SPHERE recovered §7(planned 3.12, now 200), replan before ordering?"
            && l.OnClick == "/cofl goal replan " + list.Goals[0].Id);
    }

    /// <summary>A fresh crafts plan pricing the Null Ovoid craft above buying it adds a warning; the plan is requested once per interval.</summary>
    [Test]
    public async Task Hud_WarnsWhenAFreshPlanFindsTheCraftLosing()
    {
        list.Goals.Add(SoulflowGoal());
        var requests = 0;
        service.TopBuyOrderSource = _ => null;
        service.FreshPlanSource = (tag, qty) =>
        {
            requests++;
            (tag, qty).Should().Be(("SOULFLOW_ENGINE", 1L));
            return Task.FromResult(PlanNode("SOULFLOW_ENGINE", 1, 18_900_000, 60_000_000, PlanNode("NULL_OVOID", 64, 8_800_000, 7_680_000)));
        };
        var now = new DateTime(2026, 12, 9, 0, 52, 0, DateTimeKind.Utc);
        service.Now = () => now;

        await service.OnInventory("u1", "Steve", Inventory(46));
        await service.OnInventory("u1", "Steve", Inventory(46, (10, "DIRT", 1)));

        LastHud().StepLines().Should().Contain(l => l.Text == "§c⚠ Crafting NULL_OVOID no longer pays §7(buy 7.68m, craft 8.8m)");
        requests.Should().Be(1);
        now += GoalService.FreshPlanInterval;
        await service.OnInventory("u1", "Steve", Inventory(46, (10, "DIRT", 2)));
        requests.Should().Be(2);
    }

    /// <summary>Unknown prices and a failing crafts service leave the hud as it was.</summary>
    [Test]
    public async Task Hud_NoWarningsWithoutPricesOrPlan()
    {
        list.Goals.Add(SoulflowGoal());
        service.TopBuyOrderSource = _ => null;
        service.FreshPlanSource = (_, _) => Task.FromException<CraftAcquisitionPlan>(new Exception("crafts down"));

        await service.OnInventory("u1", "Steve", Inventory(46));

        LastHud().StepLines().Should().NotContain(l => l.Text.Contains("⚠"));
    }
}
