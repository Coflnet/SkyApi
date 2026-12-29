using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Description;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.FlipTracker.Client.Api;
using Coflnet.Sky.Sniper.Client.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using NUnit.Framework;

namespace SkyApi.Services.Description;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class ListPriceRecommendTests
{
    /// <summary>
    /// Regression: items that were never sent as flip have no <see cref="ListPriceRecommend.PriceInfo.Recommended"/>,
    /// accessing its value threw and left the "Create BIN Auction" menu without any info display.
    /// </summary>
    [Test]
    public void LowVolumeWithoutFlipEstimateShowsNotSoldOften()
    {
        var data = CreateData(new PriceEstimate { Median = 29_000, Volume = 0.2f, ItemKey = "drill", MedianKey = "drill" });

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last();
        display.Select(m => m.Value).Should().Contain("Looks like this is not sold often");
        display.Should().NotContain(m => m.Type == DescModification.ModType.SUGGEST);
    }

    [Test]
    public void NonExactMatchWithoutFlipEstimateShowsTooFewSales()
    {
        var data = CreateData(new PriceEstimate { Median = 29_000, Volume = 5, ItemKey = "drill", MedianKey = "other" });

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last();
        display.Select(m => m.Value).Should().Contain("item has too few similar sales");
        display.Should().NotContain(m => m.Type == DescModification.ModType.SUGGEST);
    }

    /// <summary>
    /// Regression: crafting keeps the uuid of an input item, the flip estimate of the bought input item
    /// was suggested for the crafted item (e.g. runeblade ring crafted into a runeblade artifact).
    /// Without a known purchase tag (purchase not found) the estimate can't be attributed to the item either.
    /// </summary>
    [TestCase("RUNEBLADE_RING", "median")]
    [TestCase(null, "median")]
    [TestCase("RUNEBLADE_ARTIFACT", "Flip estimate")]
    public void FlipEstimateIsOnlyUsedForItemWithPurchasedTag(string purchasedTag, string expectedSource)
    {
        // json so the stored purchase tag is passed along even where PriceInfo doesn't declare it
        var priceInfo = JsonConvert.SerializeObject(new { Recommended = 1_000_000, PurchasedTag = purchasedTag });
        var data = CreateData(new PriceEstimate { Median = 3_000_000, Volume = 5, ItemKey = "artifact", MedianKey = "artifact", Lbin = new() }, priceInfo);
        data.auctionRepresent[13].auction.Tag = "RUNEBLADE_ARTIFACT";
        data.auctionRepresent[13].auction.FlatenedNBT = new();
        DiHandler.OverrideService<ILogger<ListPriceRecommend>, ILogger<ListPriceRecommend>>(NullLogger<ListPriceRecommend>.Instance);

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last().Select(m => m.Value).ToList();
        display.Should().ContainSingle(v => v.StartsWith("Based on")).Which.Should().Contain(expectedSource);
    }

    [Test]
    public void MatchingFlipStillWorksWithoutAnyBinListings()
    {
        var info = new ListPriceRecommend.PriceInfo { PurchasedTag = "RING", Recommended = 5_000_000 };
        var data = CreateData(new PriceEstimate { Median = 6_000_000, Volume = 0.2f, Lbin = null }, JsonConvert.SerializeObject(info));
        data.auctionRepresent[13].auction.Tag = "RING";
        data.inventory.Settings.PreferLbinInSuggestions = true;

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Should().Contain(m => m.Type == DescModification.ModType.SUGGEST && m.Value == "starting bid: 5m");
    }

    /// <summary>
    /// The flip estimate is from the time of purchase, the current market value counts half when it is reliable.
    /// A stored price that isn't a finder estimate was set by the user and must not be changed.
    /// </summary>
    [TestCase(5f, "a", 0, 10_000_010, "starting bid: 9m", "Flip estimate and current market")]
    [TestCase(5f, "a&comb", 0, 10_000_010, "starting bid: 9m", "Flip estimate and current market")]
    [TestCase(0.2f, "other", 6_000_000, 10_000_010, "starting bid: 8m", "Flip estimate and current market")]
    [TestCase(0.2f, "a", 0, 10_000_010, "starting bid: 10m", "Flip estimate")]
    [TestCase(5f, "other", 0, 10_000_010, "starting bid: 10m", "Flip estimate")]
    [TestCase(5f, "a", 14_000_000, 10_000_010, "starting bid: 10m", "Flip estimate", TestName = "rising market does not exceed a price the user may have capped")]
    [TestCase(5f, "a", 0, 12_000_000, "starting bid: 10m", "Flip estimate", TestName = "user set price stays untouched")]
    [TestCase(5f, "a", 0, 0, "starting bid: 10m", "Flip estimate", TestName = "no finder estimate keeps the stored price")]
    [TestCase(5f, "a", 0, null, "starting bid: 10m", "Flip estimate", TestName = "lookup failed keeps the stored price")]
    public async Task FlipEstimateIsBlendedWithReliableMarketValue(float volume, string medianKey, double aiValue, int? finderTarget, string expectedBid, string expectedSource)
    {
        DiHandler.OverrideService<ILogger<ListPriceRecommend>, ILogger<ListPriceRecommend>>(NullLogger<ListPriceRecommend>.Instance);
        var isEstimate = await ListPriceRecommend.IsFinderEstimate(TrackerWith(finderTarget), 10_000_010, 5);
        var info = new ListPriceRecommend.PriceInfo { PurchasedTag = "RING", Recommended = 10_000_010, IsFinderEstimate = isEstimate };
        var data = CreateData(new PriceEstimate { Median = 8_000_000, Volume = volume, ItemKey = "a", MedianKey = medianKey, SelfLearningEstimatedValue = aiValue },
            JsonConvert.SerializeObject(info));
        data.auctionRepresent[13].auction.Tag = "RING";

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last();
        display.Single(m => m.Type == DescModification.ModType.SUGGEST).Value.Should().Be(expectedBid);
        display.Select(m => m.Value).Should().Contain($"Based on: §f{expectedSource}§7");
    }

    [Test]
    public async Task RoundPriceMayBeSetByTheUserAndIsNoProvenEstimate()
    {
        (await ListPriceRecommend.IsFinderEstimate(TrackerWith(10_000_000), 10_000_000, 5)).Should().BeFalse();
    }

    [Test]
    public async Task SlowTrackerDoesNotHoldBackTheSuggestion()
    {
        DiHandler.OverrideService<ILogger<ListPriceRecommend>, ILogger<ListPriceRecommend>>(NullLogger<ListPriceRecommend>.Instance);
        var tracker = new Mock<ITrackerApi>();
        tracker.Setup(t => t.GetFlipsOfAuctionBatchAsync(It.IsAny<List<long>>(), 0, default)).Returns(new TaskCompletionSource<List<Coflnet.Sky.FlipTracker.Client.Model.Flip>>().Task);

        (await ListPriceRecommend.IsFinderEstimate(tracker.Object, 10_000_010, 5).WaitAsync(System.TimeSpan.FromSeconds(5))).Should().BeFalse();
    }

    /// <summary>Tracker returning one estimate, none for 0 and failing for null</summary>
    private static ITrackerApi TrackerWith(int? finderTarget)
    {
        var tracker = new Mock<ITrackerApi>();
        var setup = tracker.Setup(t => t.GetFlipsOfAuctionBatchAsync(new List<long> { 5 }, 0, default));
        if (finderTarget == null)
            setup.ThrowsAsync(new HttpRequestException("tracker down"));
        else
            setup.ReturnsAsync(finderTarget == 0 ? [] : [new() { TargetPrice = finderTarget.Value }]);
        return tracker.Object;
    }

    [TestCase("RING", false, false, 0.2f, "a")]
    [TestCase(null, false, false, 5f, "other")]
    [TestCase("ARTIFACT", true, false, 0.2f, "a")]
    [TestCase("ARTIFACT", false, true, 5f, "other")]
    public void UnusableFlipDoesNotOverrideMedianChecks(string tag, bool changed, bool relisted, float volume, string medianKey)
    {
        var info = new ListPriceRecommend.PriceInfo { PurchasedTag = tag, Recommended = 1_000_000, WasChanged = changed, WasListedBefore = relisted };
        var data = CreateData(new PriceEstimate { Median = 3_000_000, Volume = volume, ItemKey = "a", MedianKey = medianKey, Lbin = new() },
            JsonConvert.SerializeObject(info));
        data.auctionRepresent[13].auction.Tag = "ARTIFACT";

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Should().NotContain(m => m.Type == DescModification.ModType.SUGGEST);
    }

    [Test]
    public void AiValueIsSuggestedAndNamedAsSource()
    {
        var data = CreateData(new PriceEstimate { Median = 2_000_000, Volume = 5, ItemKey = "a", MedianKey = "a", SelfLearningEstimatedValue = 5_000_000, Lbin = new() });

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last();
        display.Select(m => m.Value).Should().ContainSingle(v => v.StartsWith("Based on")).Which.Should().Contain("AI finder");
        display.Single(m => m.Type == DescModification.ModType.SUGGEST).Value.Should().Be("starting bid: 5m");
    }

    [Test]
    public void AiValueSuggestsDespiteNoVolumeAndForeignMedianKey()
    {
        var data = CreateData(new PriceEstimate { Median = 0, Volume = 0, ItemKey = "a", MedianKey = "other", SelfLearningEstimatedValue = 5_000_000, Lbin = new() });

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Should().Contain(m => m.Type == DescModification.ModType.SUGGEST);
    }

    [Test]
    public void AiValueWithoutMedianKeySuggests()
    {
        var data = CreateData(new PriceEstimate { Median = 0, Volume = 0, SelfLearningEstimatedValue = 5_000_000, Lbin = new() });

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Should().Contain(m => m.Type == DescModification.ModType.SUGGEST && m.Value == "starting bid: 5m");
    }

    [Test]
    public void QuicksellWithoutMedianKeepsAiValue()
    {
        var data = CreateData(new PriceEstimate { Median = 0, Volume = 0, SelfLearningEstimatedValue = 5_000_000, Lbin = new() });
        data.inventory.Settings.SuggestQuicksell = true;

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Should().Contain(m => m.Type == DescModification.ModType.SUGGEST && m.Value == "starting bid: 5m");
    }

    [Test]
    public void ConfiguredLbinWinsOverAiValue()
    {
        var data = CreateData(new PriceEstimate { Median = 2_000_000, Volume = 5, ItemKey = "a", MedianKey = "a", SelfLearningEstimatedValue = 5_000_000, Lbin = new() { Price = 3_000_000 } });
        data.inventory.Settings.PreferLbinInSuggestions = true;

        new ListPriceRecommend().Apply(data);

        data.mods.Last().Select(m => m.Value).Should().ContainSingle(v => v.StartsWith("Based on")).Which.Should().Contain("lbin (as configured)");
        data.mods.Last().Single(m => m.Type == DescModification.ModType.SUGGEST).Value.Should().Be("starting bid: 2999999");
    }

    /// <summary>
    /// Regression: golden jerry artifact sold within half an hour for 420m, the lagging median of 389.48m was suggested
    /// while the instasell price above it was already 409.18m
    /// </summary>
    [TestCase(499_000_000, "starting bid: 409179999", "instasell (lbin)")]
    [TestCase(400_000_000, "starting bid: 389.48m", "median")]
    [TestCase(474_975_610, "starting bid: 389.48m", "median")]
    public void SuggestsAtLeastInstasellPrice(long lbin, string expectedBid, string expectedSource)
    {
        var data = CreateData(new PriceEstimate { Median = 389_480_000, Volume = 2, ItemKey = "a", MedianKey = "a", LbinKey = "a", Lbin = new() { Price = lbin } });
        data.modService = new Coflnet.Sky.Api.Services.ModDescriptionService(null, null, null, null, null, null, null, null, null, null, null, null, null, new(null, null), null, null, null);

        new ListPriceRecommend().Apply(data);

        var display = data.mods.Last();
        display.Single(m => m.Type == DescModification.ModType.SUGGEST).Value.Should().Be(expectedBid);
        display.Select(m => m.Value).Should().ContainSingle(v => v.StartsWith("Based on")).Which.Should().Contain(expectedSource);
    }

    [Test]
    public void AiValuesAreRequestedForListPriceInventory()
    {
        var settings = new DescriptionSetting { Fields = new() };
        Coflnet.Sky.Api.Services.ModDescriptionService.NeedsAiValues(settings, new ICustomModifier[] { new ListPriceRecommend() }).Should().BeTrue();
        Coflnet.Sky.Api.Services.ModDescriptionService.NeedsAiValues(settings, new ICustomModifier[] { new TradeInfoDisplay() }).Should().BeTrue();
        Coflnet.Sky.Api.Services.ModDescriptionService.NeedsAiValues(settings, new ICustomModifier[0]).Should().BeFalse();
    }

    private static DataContainer CreateData(PriceEstimate estimate, string priceInfo = null)
    {
        var priceEst = Enumerable.Repeat<PriceEstimate>(null, 45).ToList();
        priceEst[13] = estimate;
        var items = Enumerable.Range(0, 45).Select(_ => new Item()).ToList();
        items[31] = new Item { ItemName = "§fItem price: §629,113 coins" };
        var auctions = Enumerable.Range(0, 45).Select(_ => (new Coflnet.Sky.Core.SaveAuction { FlatenedNBT = new() }, new string[0])).ToList();
        DiHandler.OverrideService<ILogger<ListPriceRecommend>, ILogger<ListPriceRecommend>>(NullLogger<ListPriceRecommend>.Instance);
        return new DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = "Create BIN Auction", Settings = new() },
            Items = items,
            auctionRepresent = auctions,
            PriceEst = priceEst,
            mods = Enumerable.Range(0, 45).Select(_ => new List<DescModification>()).ToList(),
            Loaded = new Dictionary<string, Task<string>>
            {
                // no flip was sent for the item, so nothing is recommended
                { nameof(ListPriceRecommend), Task.FromResult(priceInfo ?? JsonConvert.SerializeObject(new ListPriceRecommend.PriceInfo())) }
            }
        };
    }
}
