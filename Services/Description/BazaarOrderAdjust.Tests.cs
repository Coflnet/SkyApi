using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Api.Services.Description;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Client;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using AwesomeAssertions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace SkyApi.Services.Description;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class BazaarOrderAdjustTests
{
    [Test]
    public void Apply_OfferDescriptionWithoutPricePerUnit_DoesNotThrow()
    {
        // An order slot whose description lacks a "§7Price per unit: §6" line previously caused
        // a "Sequence contains no elements" exception via the inner .First()/.Max() calls.
        var tag = "ENCHANTED_DIAMOND";
        var orderBooks = new Dictionary<string, OrderBook>
        {
            { tag, new OrderBook {
                Buy = new List<OrderEntry> { new() { Amount = 10, PricePerUnit = 100 } },
                Sell = new List<OrderEntry> { new() { Amount = 5, PricePerUnit = 120 } }
            }}
        };
        var data = new DataContainer
        {
            inventory = new InventoryDataWithSettings { Version = 2 },
            auctionRepresent = new List<(SaveAuction auction, string[] desc)>
            {
                (new SaveAuction { Tag = tag, ItemName = "§6BUY" },
                    new []{ "§7Some line without a price", "§7Filled: §60§7/10" })
            },
            mods = new List<List<DescModification>> { new() },
            Loaded = new Dictionary<string, Task<string>>
            {
                { nameof(BazaarOrderAdjust), Task.FromResult(JsonConvert.SerializeObject(orderBooks)) }
            }
        };

        var modifier = new BazaarOrderAdjust(null);

        var act = () => modifier.Apply(data);

        act.Should().NotThrow();
    }

    [Test]
    public void Apply_SlowOutbidBuyOrder_ShowsFillTimeAndRelistPrice()
    {
        // 48 better + 12 others at the same price + 13 left of our own, 24 insta sells a day
        var mods = ApplyOrders(new() { DailySellVolume = 24, DailyBuyVolume = 100_000 },
            [Entry(48, 172_400), Entry(25, 172_341.3)], [],
            Order("BUY", "172,341.3", "§7Filled: §a7§7/20 §8(35%)", "§eYou have §a7 items §eto claim!"));

        mods[0].Should().Contain(m => m.Line == 3 && m.Value == "§7~3d to fill at this price");
        mods[0].Should().Contain(m => m.Line == 4 && m.Value == "§eSuggested: claim, cancel and relist at §6172,400.1");
    }

    [Test]
    public void Apply_SlowUndercutSellOffer_UsesInstaBuyVolume()
    {
        var mods = ApplyOrders(new() { DailySellVolume = 100_000, DailyBuyVolume = 24 },
            [], [Entry(4, 99.5), Entry(20, 100)], Order("SELL", "100"));

        mods[0].Should().Contain(m => m.Value == "§7~24h to fill at this price");
        mods[0].Should().Contain(m => m.Value == "§eSuggested: cancel and relist at §699.4");
    }

    [Test]
    public void Apply_FastOutbidOrder_ShowsOnlyFillTime()
    {
        var mods = ApplyOrders(new() { DailySellVolume = 960 }, [Entry(10, 101)], [], Order("BUY", "100"));

        mods[0].Should().Contain(m => m.Value == "§7~45m to fill at this price");
        mods[0].Should().NotContain(m => m.Value.Contains("Suggested"));
    }

    [Test]
    public void Apply_OutbidByOwnOrder_DoesNotSuggestOutbiddingOneself()
    {
        var mods = ApplyOrders(new() { DailySellVolume = 24 }, [Entry(20, 101), Entry(20, 100)], [],
            Order("BUY", "100"), Order("BUY", "101"));

        mods[0].Should().Contain(m => m.Value.Contains("to fill at this price"));
        mods[0].Should().NotContain(m => m.Value.Contains("Suggested"));
    }

    [Test]
    public void Apply_PartlyFilledOrders_CountOnlyWhatIsLeft()
    {
        // 100 of the better order are left, our own order is in the book with its original amount
        OrderEntry better = new() { Amount = 10_000, Filled = 9_900, PricePerUnit = 101 };
        OrderEntry own = new() { Amount = 20, Filled = 7, PricePerUnit = 100 };
        var mods = ApplyOrders(new() { DailySellVolume = 24 * 226 }, [better, own], [], Order("BUY", "100", "§7Filled: §a7§7/20"));

        mods[0].Should().Contain(m => m.Value == "§c100§7 available for better price ");
        mods[0].Should().Contain(m => m.Value == "§7~30m to fill at this price");
    }

    [TestCase("100", "§7Filled: §60§7/20", Description = "best price")]
    [TestCase("99", "§7Filled: §a20§7/20 §a100%!", Description = "nothing left to fill")]
    public void Apply_NothingToWaitFor_AddsNoEstimate(string price, string filled)
    {
        var mods = ApplyOrders(new() { DailySellVolume = 24 }, [Entry(20, 100)], [], Order("BUY", price, filled));

        mods[0].Should().NotContain(m => m.Value.Contains("to fill at this price") || m.Value.Contains("Suggested"));
    }

    [TestCase("BUY", "§7Order amount: §a1,024§7x", "§7Filled: §a1k§7/1k §a§l100%!")]
    [TestCase("SELL", "§7Offer amount: §a300§7x", "§8Expired!")]
    public void Apply_ClosedOrder_AddsNoQueueOrRelistHints(string side, string amount, string status)
    {
        var (auction, description) = Order(side, "100", status);
        description[2] = amount;
        var mods = ApplyOrders(new() { DailySellVolume = 24, DailyBuyVolume = 24 },
            [Entry(20, 101)], [Entry(20, 99)], (auction, description));

        mods[0].Should().NotContain(m => m.Value.Contains("available for better price")
            || m.Value.Contains("to fill at this price") || m.Value.Contains("Suggested"));
    }

    [Test]
    public void Apply_OrderWithoutTag_HighlightsTheOthers()
    {
        var mods = ApplyOrders(new(), [Entry(20, 100)], [], UnknownShard, Order("BUY", "100"));

        mods[1].Should().Contain(m => m.Type == DescModification.ModType.HIGHLIGHT);
    }

    [Test]
    public async Task Modify_OrderWithoutTag_LoadsTheOthers()
    {
        var api = new Mock<IOrderBookApi>();
        api.Setup(a => a.GetOrderBooksWithHttpInfoAsync(It.IsAny<List<string>>(), 0, default))
            .ReturnsAsync(new ApiResponse<Dictionary<string, OrderBook>>(System.Net.HttpStatusCode.OK, null, "{}"));
        DiHandler.OverrideService<IOrderBookApi, IOrderBookApi>(api.Object);
        var request = new ModDescriptionService.PreRequestContainer { auctionRepresent = [UnknownShard, Order("BUY", "100")] };

        new BazaarOrderAdjust(null).Modify(request);
        await request.ToLoad[nameof(BazaarOrderAdjust)];

        api.Verify(a => a.GetOrderBooksWithHttpInfoAsync(new List<string> { Tag }, 0, default));
    }

    [TestCase("§7Order amount: §a30,000§7x", "§7Filled: §629k§7/30k §8(96.7%)", 1000)]
    [TestCase("§7Offer amount: §a1,548§7x", "", 1548)]
    [TestCase("§7Order amount: §a1,000§7x", "§7Filled: §61.2k§7/1k", 0)]
    [TestCase("§7no amount", "", 0)]
    public void Remaining_ReadsOrderDescription(string amount, string filled, long expected)
        => BazaarFillEstimate.Remaining([amount, filled]).Should().Be(expected);

    private const string Tag = "GLACITE_JEWEL";

    // shard orders have no item id, the tag is missing until the name is known
    private static (SaveAuction, string[]) UnknownShard => (new SaveAuction { ItemName = "§a§lBUY §aNew Shard" }, []);

    private static OrderEntry Entry(int amount, double price) => new() { Amount = amount, PricePerUnit = price };

    private static (SaveAuction, string[]) Order(string side, string price, params string[] lines)
        => (new SaveAuction { Tag = Tag, ItemName = $"§a§l{side} §aGlacite Jewel" },
            ["§8Worth 3.4M coins", "", "§7Order amount: §a20§7x", $"§7Price per unit: §6{price} coins", .. lines]);

    private static List<List<DescModification>> ApplyOrders(ItemPrice market, List<OrderEntry> buy, List<OrderEntry> sell,
        params (SaveAuction, string[])[] orders)
    {
        // books always have both sides, a far away order keeps the other one out of the way
        var book = new OrderBook { Buy = buy.Count > 0 ? buy : [Entry(1, 1)], Sell = sell.Count > 0 ? sell : [Entry(1, 1_000_000)] };
        var data = new DataContainer
        {
            inventory = new InventoryDataWithSettings { Version = 4 },
            auctionRepresent = [.. orders],
            mods = orders.Select(_ => new List<DescModification>()).ToList(),
            bazaarPrices = ImmutableDictionary<string, ItemPrice>.Empty.Add(Tag, market),
            Loaded = new() { [nameof(BazaarOrderAdjust)] = Task.FromResult(JsonConvert.SerializeObject(new Dictionary<string, OrderBook> { [Tag] = book })) }
        };
        new BazaarOrderAdjust(null).Apply(data);
        return data.mods;
    }
}
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member
