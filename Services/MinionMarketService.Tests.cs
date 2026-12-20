#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Sniper.Client.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class MinionMarketServiceTests
{
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private Mock<IBazaarApi> bazaar = null!;
    private Mock<ISniperApi> sniper = null!;
    private ManualTime time = null!;
    private MinionMarketService service = null!;
    private int bazaarCalls;
    private bool bazaarFails;
    private TaskCompletionSource? bazaarGate;
    private List<ItemPrice> bazaarPrices = null!;

    [SetUp]
    public void Setup()
    {
        bazaarCalls = 0;
        bazaarFails = false;
        bazaarGate = null;
        bazaarPrices = [new() { ProductId = "COAL", BuyPrice = 5, SellPrice = 4 }];
        bazaar = new Mock<IBazaarApi>();
        bazaar.Setup(b => b.GetLivePricesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).Returns(async () =>
        {
            Interlocked.Increment(ref bazaarCalls);
            if (bazaarGate != null)
                await bazaarGate.Task;
            if (bazaarFails)
                throw new InvalidOperationException("bazaar down");
            return bazaarPrices;
        });
        sniper = new Mock<ISniperApi>();
        sniper.Setup(s => s.ApiSniperPricesCleanGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, long>());
        time = new ManualTime(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        service = Create(null);
    }

    private MinionMarketService Create(TimeSpan? waitTimeout, Dictionary<string, Item>? catalog = null)
    {
        var items = new Mock<IHypixelItemStore>();
        items.Setup(i => i.GetItemsAsync()).ReturnsAsync(catalog ?? new Dictionary<string, Item>());
        var compaction = new MinionCompactionService(new Mock<ICraftsApi>().Object, NullLogger<MinionCompactionService>.Instance);
        return new MinionMarketService(() => [], bazaar.Object, sniper.Object, items.Object, compaction, time, waitTimeout);
    }

    internal static MinionMarketService Failing()
    {
        var bazaar = new Mock<IBazaarApi>();
        bazaar.Setup(b => b.GetLivePricesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("bazaar down"));
        var sniper = new Mock<ISniperApi>();
        sniper.Setup(s => s.ApiSniperPricesCleanGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, long>());
        var items = new Mock<IHypixelItemStore>();
        items.Setup(i => i.GetItemsAsync()).ReturnsAsync(new Dictionary<string, Coflnet.Sky.Core.Services.Item>());
        var compaction = new MinionCompactionService(new Mock<ICraftsApi>().Object, NullLogger<MinionCompactionService>.Instance);
        return new MinionMarketService(() => [], bazaar.Object, sniper.Object, items.Object, compaction, TimeProvider.System, null);
    }

    [Test]
    public void EmptyLiveBookIsUnavailable()
    {
        bazaarPrices.Clear();
        Assert.ThrowsAsync<MinionMarketUnavailableException>(() => service.Get());
    }

    [Test]
    public async Task LiveBulkPricesKeepEmptyAskAndCoverUpgradeOutputs()
    {
        bazaarPrices = [new() { ProductId = "ENCHANTED_EGG", SellPrice = 4 }, new() { ProductId = "DIAMOND", BuyPrice = 5, SellPrice = 4 }];
        sniper.Setup(s => s.ApiSniperPricesCleanGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, long> { ["ENCHANTED_EGG"] = 6, ["SUPER_COMPACTOR_3000"] = 8, ["EVERBURNING_FLAME"] = 9 });

        var prices = (await service.Get()).Market.Prices;

        bazaarCalls.Should().Be(1);
        prices["ENCHANTED_EGG"].Should().Be(new MinionItemPrice(0, 4));
        prices["DIAMOND"].Should().Be(new MinionItemPrice(5, 4));
        prices.Should().NotContainKey("SUPER_COMPACTOR_3000");
        prices["EVERBURNING_FLAME"].Should().Be(new MinionItemPrice(9, 9));
    }

    [Test]
    public async Task CompactionIncludesNpcOnlyOutputsWithoutInventingMarketOffers()
    {
        var item = System.Text.Json.JsonSerializer.Deserialize<Item>("""{"npc_sell_price":1}""")!;
        var source = Create(null, new() { ["VERY_CRUDE_GABAGOOL"] = item, ["DIAMOND"] = item, ["OTHER"] = item });
        var prices = (await source.Get()).Market.Prices;
        prices["VERY_CRUDE_GABAGOOL"].Should().Be(new MinionItemPrice(0, 0, 1));
        prices["DIAMOND"].Should().Be(new MinionItemPrice(0, 0, 1));
        prices.Should().NotContainKey("OTHER");
    }

    [Test]
    public async Task CompactionConvertsTheSnowBlockRecipeToTheActualHarvestedUnit()
    {
        var crafts = new Mock<ICraftsApi>();
        const string stack = "SNOW_BLOCK:32";
        crafts.Setup(c => c.GetRecipeAsync("ENCHANTED_SNOW_BLOCK", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Crafts.Client.Model.Recipe(a2: stack, b1: stack, b2: stack, b3: stack, c2: stack));
        var compact = new MinionCompactionService(crafts.Object, NullLogger<MinionCompactionService>.Instance);
        var steps = await compact.GetAsync(["SNOW_BALL"], ["ENCHANTED_SNOW_BLOCK"]);
        steps["SNOW_BALL"].Should().Be(new MinionCompaction("ENCHANTED_SNOW_BLOCK", 640));
    }

    [TestCase("ENCHANTED_WATER_LILY", true)]
    [TestCase("CONDENSED_WATER_LILY", true)]
    [TestCase("COMPACTED_MOONFLOWER", true)]
    [TestCase("COMPACTED_WILD_ROSE", true)]
    [TestCase("COMPACTED_SUNFLOWER", true)]
    [TestCase("CONCENTRATED_STONE", true)]
    [TestCase("VERY_CRUDE_GABAGOOL", true)]
    [TestCase("HEMOGLASS", true)]
    [TestCase("SOULFLOW", true)]
    [TestCase("ABSOLUTE_ENDER_PEARL", true)]
    [TestCase("SUPER_EGG", true)]
    [TestCase("WHIPPED_MAGMA_CREAM", true)]
    [TestCase("BOX_OF_SEEDS", true)]
    [TestCase("POLISHED_PUMPKIN", true)]
    [TestCase("FUEL_GABAGOOL", false)]
    public void CompactionCandidatesIncludeKnownOutputs(string tag, bool expected)
        => MinionMarketService.IsCompactionCandidate(tag).Should().Be(expected);

    [Test]
    public async Task ASnapshot_IsReadOnceAndShared_EvenWhenTheFirstReadIsStillRunning()
    {
        bazaarGate = new TaskCompletionSource();
        var calls = Enumerable.Range(0, 20).Select(_ => service.Get()).ToList();
        await Task.Delay(100);
        bazaarCalls.Should().Be(1, "the other callers wait for the read in flight");
        bazaarGate.SetResult();

        await Task.WhenAll(calls);
        await service.Get();

        bazaarCalls.Should().Be(1);
    }

    [Test]
    public async Task WaitingForAReadInFlight_IsBounded_AndThrowsWhenThereIsNothingToServe()
    {
        bazaarGate = new TaskCompletionSource();
        service = Create(TimeSpan.FromMilliseconds(100));
        var first = service.Get();

        var act = () => service.Get();

        await act.Should().ThrowAsync<MinionMarketUnavailableException>();
        bazaarGate.SetResult();
        await first;
    }

    [Test]
    public async Task WaitingForAReadInFlight_ServesTheStaleSnapshot_WhenThereIsOne()
    {
        service = Create(TimeSpan.FromMilliseconds(100));
        var good = await service.Get();
        time.Now += MinionMarketService.CacheFor + TimeSpan.FromSeconds(1);
        bazaarGate = new TaskCompletionSource();
        var refresh = service.Get();

        var stale = await service.Get();

        stale.ReadAt.Should().Be(good.ReadAt);
        bazaarGate.SetResult();
        await refresh;
    }

    [Test]
    public async Task WhenTheBazaarFails_TheLastGoodSnapshotIsServed_AndTheFailureIsCached()
    {
        var first = await service.Get();
        time.Now += MinionMarketService.CacheFor + TimeSpan.FromSeconds(1);
        bazaarFails = true;

        var stale = await service.Get();
        await service.Get();
        await service.Get();

        stale.ReadAt.Should().Be(first.ReadAt);
        var controller = new Controller.MinionController(new MinionService(), service)
        {
            ControllerContext = new() { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };
        (await controller.GetBest()).Value!.GeneratedAt.Should().Be(first.ReadAt);
        bazaarCalls.Should().Be(2, "one good read and one failed one; the failure is cached");
    }

    [Test]
    public async Task AfterTheFailureCache_TheBazaarIsTriedAgain()
    {
        await service.Get();
        time.Now += MinionMarketService.CacheFor + TimeSpan.FromSeconds(1);
        bazaarFails = true;
        await service.Get();
        time.Now += MinionMarketService.FailureCache + TimeSpan.FromSeconds(1);
        bazaarFails = false;

        var fresh = await service.Get();

        fresh.ReadAt.Should().Be(time.Now.UtcDateTime);
    }

    [Test]
    public async Task ASnapshotOlderThanTheStaleLimit_IsNotServed()
    {
        await service.Get();
        time.Now += MinionMarketService.MaxStale + TimeSpan.FromSeconds(1);
        bazaarFails = true;

        var act = () => service.Get();

        await act.Should().ThrowAsync<MinionMarketUnavailableException>();
    }

    [Test]
    public async Task WithoutAnySnapshot_AFailureThrowsUnavailable()
    {
        bazaarFails = true;

        var act = () => service.Get();

        await act.Should().ThrowAsync<MinionMarketUnavailableException>();
    }
}
