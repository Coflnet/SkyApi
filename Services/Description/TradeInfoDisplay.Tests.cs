using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.PlayerName.Client.Client;
using Coflnet.Sky.Settings.Client.Api;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services.Description.Tests;

/// <summary>Contains trade information display tests.</summary>
public class TradeInfoDisplayTests
{
    /// <summary>Reads both formatted and plain coin amounts and handles a missing amount.</summary>
    [TestCase(" coins", 0)]
    [TestCase("1 coins", 1)]
    [TestCase("§61.5k coins", 1500)]
    [TestCase("§6§l1.5k coins", 1500)]
    public void Apply_ReadsCoinAmounts(string name, int amount)
    {
        using var modService = CreateModService();
        var data = new DataContainer
        {
            inventory = new InventoryDataWithSettings { Settings = new DescriptionSetting() },
            Items = [new Item { ItemName = name }],
            PriceEst = [null],
            mods = Enumerable.Range(0, 40).Select(_ => new List<DescModification>()).ToList(),
            modService = modService
        };

        new TradeInfoDisplay().Apply(data);

        data.mods[39].Should().Contain(line => line.Value == $"Send value: {modService.FormatNumber(amount)}");
    }

    /// <summary>Uses the same snapshot and slot as the completed trade, independently of hover visibility.</summary>
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public void RecommendationLogMatchesPublishedTradeView(bool hideBreakdown, bool disabled)
    {
        using var service = CreateModService();
        var db = new Mock<IDatabase>();
        var events = new Mock<IConnectionMultiplexer>();
        events.SetupGet(r => r.IsConnected).Returns(true);
        events.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        var logger = new Mock<ILogger<ModDescriptionService>>();
        service.logger = logger.Object;
        var settings = DescriptionSetting.Default;
        settings.LowballHideBreakdown = hideBreakdown;
        settings.LowballMedUndercut = disabled ? (byte)100 : (byte)10;
        settings.LowballLbinUndercut = 10;
        var data = LowballTrade(service, settings, new()
        {
            Median = 15_000_000, Lbin = new() { Price = 12_000_000, AuctionId = 42 },
            Volume = 2, ItemKey = "blade", MedianKey = "similar", LbinKey = "blade"
        });
        new TradeInfoDisplay(events.Object).Apply(data);

        var logs = logger.Invocations.Where(i => i.Method.Name == "Log").Select(i => i.Arguments[2].ToString()).ToList();
        if (disabled)
        {
            db.VerifyNoOtherCalls();
            logs.Should().BeEmpty();
            return;
        }
        var write = db.Invocations.Single();
        write.Arguments[0].ToString().Should().Be("lowball:v1:buyer:3105D7A8E2C2ABC7EA5B8923:5");
        write.Arguments[1].ToString().Should().Be("10800000");
        var log = logs.Single();
        log.Should().StartWith("LowballRecommendation 3105D7A8E2C2ABC7EA5B8923 10800000 ").And.NotContain("Private name");
        var quote = JsonSerializer.Deserialize<JsonElement[]>(log[log.IndexOf('[')..]).Single();
        quote.GetProperty("Slot").GetInt32().Should().Be(5);
        quote.GetProperty("Tag").GetString().Should().Be("BLADE");
        quote.GetProperty("SelectedSource").GetString().Should().Be("lbin");
        quote.GetProperty("Recommended").GetInt64().Should().Be(10_800_000);
        quote.GetProperty("MedianKey").GetString().Should().Be("similar");
        quote.GetProperty("LbinKey").GetString().Should().Be("blade");
        quote.GetProperty("LbinAuctionId").GetInt64().Should().Be(42);
    }

    /// <summary>Keep the original reference as a ceiling after combining price, volume and match adjustments.</summary>
    [TestCase(151_000_000L, 180_000_000L, 20f, true, 10, "median", 0, 151_000_000L)]
    [TestCase(1_500_000_000L, 1_200_000_000L, 2f, true, 0, "lbin", 0, 1_200_000_000L)]
    [TestCase(150_000_000L, 0L, 1f, false, 10, "median", 3, 145_500_000L)]
    [TestCase(133_262_657L, 72_000_000L, 0.216049f, false, 10, "lbin", 17, 59_760_000L)]
    public void LowballDiscountCombinesAdjustmentsWithoutExceedingReference(
        long median, long lbin, float volume, bool exact, byte lbinDiscount, string source, int undercut, long expected)
    {
        using var service = CreateModService();
        var logger = new Mock<ILogger<ModDescriptionService>>();
        service.logger = logger.Object;
        var settings = DescriptionSetting.Default;
        settings.LowballLbinUndercut = lbinDiscount;
        var data = LowballTrade(service, settings, new()
        {
            Median = median, Lbin = new() { Price = lbin }, Volume = volume,
            ItemKey = "blade", MedianKey = exact ? "blade" : "similar", LbinKey = exact ? "blade" : "similar"
        });

        new TradeInfoDisplay().Apply(data);

        var log = logger.Invocations.Single(i => i.Method.Name == "Log").Arguments[2].ToString();
        var quote = JsonSerializer.Deserialize<JsonElement[]>(log[log.IndexOf('[')..]).Single();
        quote.GetProperty("SelectedSource").GetString().Should().Be(source);
        quote.GetProperty("ExactMatch").GetBoolean().Should().Be(exact);
        quote.GetProperty("AppliedUndercut").GetInt32().Should().Be(undercut);
        quote.GetProperty("Recommended").GetInt64().Should().Be(expected);
        GetHoverByText(data.mods.Last(), "SkyCofl recommended").Should()
            .Contain(ModDescriptionService.FormatPriceShort(expected)).And.NotContain("(-");
    }

    /// <summary>Shows the profit at the recommended price and uses the volume when the sell time isn't known.</summary>
    [TestCase(2f, 90, 18_000_000, "1.5h")]
    [TestCase(2f, 0, 18_000_000, "12h")]
    [TestCase(2f, -20_000, 18_000_000, "14d")]
    [TestCase(0f, 0, 17_000_000, "unknown")]
    public void RecommendationShowsProfitAndTimeToSell(float volume, int avgSellTime, long recommended, string timeToSell)
    {
        using var service = CreateModService();
        var data = LowballTrade(service, new() { Fields = [], LowballMedUndercut = 10 }, new()
        {
            Median = 20_000_000, Volume = volume, AvgSellTime = avgSellTime, ItemKey = "blade", MedianKey = "blade"
        });

        new TradeInfoDisplay().Apply(data);

        ShouldShowEstimates(data, FlipInstance.ProfitAfterFees(20_000_000, recommended), timeToSell);
    }

    /// <summary>Several items add up their profit, the slowest one with known sales decides about the time.</summary>
    [Test]
    public void RecommendationShowsTotalProfitAndSlowestItem()
    {
        using var service = CreateModService();
        var data = LowballTrade(service, new() { Fields = [], LowballMedUndercut = 10 }, new()
        {
            Median = 20_000_000, Volume = 2, AvgSellTime = 4320, ItemKey = "blade", MedianKey = "blade"
        });
        data.Items.AddRange([new Item { Tag = "BOW" }, new Item { Tag = "BAZAAR_ITEM" }]);
        data.bazaarPrices = ImmutableDictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice>.Empty.Add("BAZAAR_ITEM", new());
        data.PriceEst.AddRange([
            new() { Median = 50_000_000, Volume = 2, AvgSellTime = 90, ItemKey = "bow", MedianKey = "bow" },
            new() { Median = 20_000_000 }
        ]);

        new TradeInfoDisplay().Apply(data);

        ShouldShowEstimates(data, FlipInstance.ProfitAfterFees(20_000_000, 18_000_000)
            + FlipInstance.ProfitAfterFees(50_000_000, 45_000_000) + (19_750_000 - 16_600_000), "3d");
    }

    /// <summary>The estimates belong to the recommendation, which needs premium.</summary>
    [Test]
    public void EstimatesAreHiddenWithoutPremium()
    {
        using var service = CreateModService();
        var data = LowballTrade(service, DescriptionSetting.Default, new() { Median = 20_000_000, Volume = 2, AvgSellTime = 90 });
        data.accountInfo = new AccountInfo();

        new TradeInfoDisplay().Apply(data);

        data.mods.Last().Should().Contain(m => m.Value.Contains("With premium we will suggest"))
            .And.NotContain(m => m.Value.Contains("Est. "));
    }

    /// <summary>Applies lowball mode builds readable breakdown with ai estimate and settings commands.</summary>
    [Test]
    public void Apply_LowballMode_BuildsReadableBreakdownWithAiEstimateAndSettingsCommands()
    {
        var modifier = new TradeInfoDisplay();
        var modService = CreateModService();

        var settings = new DescriptionSetting
        {
            DisableSuggestions = true,
            LowballMedUndercut = 10,
            LowballLbinUndercut = 10,
            LowballNonExactExtraPct = 4,
            LowballWorstCaseExtraPct = 6,
            LowballHideBreakdown = false,
            LowballHideWorstCase = false,
            Fields = [[DescriptionField.LBIN]]
        };

        var items = Enumerable.Range(0, 40)
            .Select(i => new Item
            {
                ItemName = $"\u00a7fItem {i}",
                Tag = $"ITEM_{i}",
                Count = 1
            })
            .ToList();

        items[5] = new Item { ItemName = "\u00a7aExact Blade", Tag = "EXACT_BLADE", Count = 1 };
        items[6] = new Item { ItemName = "\u00a7bFuzzy Bow", Tag = "FUZZY_BOW", Count = 1 };

        var prices = Enumerable.Repeat<Sniper.Client.Model.PriceEstimate>(null, 40).ToList();
        prices[5] = new Sniper.Client.Model.PriceEstimate
        {
            Median = 10_000_000,
            Volume = 2f,
            ItemKey = "EXACT_BLADE",
            MedianKey = "EXACT_BLADE",
            SelfLearningEstimatedValue = 12_345_678
        };
        prices[6] = new Sniper.Client.Model.PriceEstimate
        {
            Median = 8_000_000,
            Volume = 0.3f,
            ItemKey = "FUZZY_BOW",
            MedianKey = "SOME_OTHER_ITEM",
            SelfLearningEstimatedValue = 2_000_000
        };

        var data = new DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = "You    test", Settings = settings },
            Items = items,
            PriceEst = prices,
            bazaarPrices = ImmutableDictionary<string, Coflnet.Sky.Bazaar.Client.Model.ItemPrice>.Empty,
            mods = Enumerable.Range(0, 40).Select(_ => new List<DescModification>()).ToList(),
            accountInfo = new AccountInfo
            {
                Tier = AccountTier.PREMIUM,
                ExpiresAt = DateTime.UtcNow.AddDays(2)
            }
        };
        data.modService = modService;

        modifier.Apply(data);

        var addedLowballPanel = data.mods.Last();
        addedLowballPanel.Should().NotBeEmpty();
        addedLowballPanel.Select(x => x.Value).Should().Contain(v => v.Contains("Looks like you are lowballing"));
        var medianLoreHint = GetComponentByText(addedLowballPanel, "Item price can be shown with");
        medianLoreHint.Should().NotBeNull();
        medianLoreHint.Hover.Should().Contain("Click to add MEDIAN");
        medianLoreHint.OnClick.Should().Be("/cofl lore add 1 MEDIAN");

        var recommendationHover = GetHoverByText(addedLowballPanel, "SkyCofl recommended");
        recommendationHover.Should().NotBeNullOrWhiteSpace();
        recommendationHover.Should().Contain("Calculation: price * (100 - undercut)%");
        recommendationHover.Should().Contain("Items valued: 2");
        recommendationHover.Should().Contain("Worst-case:");
        recommendationHover.Should().Contain("AI estimate:");
        recommendationHover.Should().Contain(ModDescriptionService.FormatPriceShort(14_345_678));
        recommendationHover.Should().Contain("Exact Blade");
        recommendationHover.Should().Contain("Fuzzy Bow");
        recommendationHover.Should().Contain("Some prices use similar items").And.NotContain("used AI");
        recommendationHover.Should().Contain("~");

        var settingsHover = GetHoverByText(addedLowballPanel, "Lowball detail settings");
        settingsHover.Should().Contain("/cofl set lorelbNonExactPct <0-10>");
        settingsHover.Should().Contain("/cofl set lorelbWorstCasePct <0-15>");
        settingsHover.Should().Contain("/cofl set lorelbHideBreakdown true");
        settingsHover.Should().Contain("/cofl set lorelbHideWorstCase true");
    }

    private static DataContainer LowballTrade(ModDescriptionService service, DescriptionSetting settings,
        Sniper.Client.Model.PriceEstimate estimate) => new()
    {
        mcName = "Ekwav", userId = "buyer", receivedAt = new DateTime(638359940780568064, DateTimeKind.Utc),
        inventory = new InventoryDataWithSettings { Settings = settings },
        Items = [null, null, null, null, null, new Item { Tag = "BLADE", ItemName = "Private name", Count = 1 }],
        PriceEst = [null, null, null, null, null, estimate],
        mods = Enumerable.Range(0, 40).Select(_ => new List<DescModification>()).ToList(),
        accountInfo = new AccountInfo { Tier = AccountTier.PREMIUM, ExpiresAt = DateTime.UtcNow.AddDays(1) },
        modService = service
    };

    private static void ShouldShowEstimates(DataContainer data, long profit, string timeToSell)
        => data.mods.Last().Select(m => m.Value).Should().ContainInConsecutiveOrder(
            $"{McColorCodes.GRAY}Est. profit after fees: {McColorCodes.WHITE}{ModDescriptionService.FormatPriceShort(profit)}",
            $"{McColorCodes.GRAY}Est. time to sell: {McColorCodes.WHITE}{timeToSell}");

    private static string GetHoverByText(IEnumerable<DescModification> lines, string lineText)
        => GetComponentByText(lines, lineText)?.Hover ?? string.Empty;

    private static LoreComponent GetComponentByText(IEnumerable<DescModification> lines, string lineText)
    {
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line.Value) || !line.Value.StartsWith("["))
                continue;

            var components = JsonSerializer.Deserialize<List<LoreComponent>>(line.Value);
            var component = components?.FirstOrDefault(c => (c.Text?.Contains(lineText) ?? false));
            if (component != null)
                return component;
        }

        return null;
    }

    private static ModDescriptionService CreateModService()
    {
        var settingsService = new SettingsService(
            Mock.Of<IConfiguration>(),
            Mock.Of<ILogger<SettingsService>>(),
            Mock.Of<ISettingsApi>());

        var playerNameApi = new PlayerNameApi(
            Mock.Of<ISynchronousClient>(),
            Mock.Of<IAsynchronousClient>(),
            Mock.Of<IReadableConfiguration>());

        var playerNameService = new PlayerNameService(
            playerNameApi,
            Mock.Of<ILogger<PlayerNameService>>());

        var itemSkinHandler = new ItemSkinHandler(Mock.Of<IItemsApi>());

        return new ModDescriptionService(
            Mock.Of<ICraftsApi>(),
            settingsService,
            Mock.Of<IdConverter>(),
            Mock.Of<IServiceScopeFactory>(),
            Mock.Of<BazaarApi>(),
            playerNameService,
            Mock.Of<ILogger<ModDescriptionService>>(),
            Mock.Of<IConfiguration>(),
            Mock.Of<IStateUpdateService>(),
            Mock.Of<ISniperClient>(),
            itemSkinHandler,
            new(null, null, null),
            null,
            null,
            null,
            null,
            null);
    }
}
