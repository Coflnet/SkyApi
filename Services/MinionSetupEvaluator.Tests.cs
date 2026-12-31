#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class MinionSetupEvaluatorTests
{
    private static MinionService.Product Product(string tag, double npc = 0, double perTime = 1)
        => new(tag, perTime, npc, null, null) { Tag = tag };

    private static MinionService.Cost Cost(string tag, double quantity)
        => new(tag, quantity) { Tag = tag };

    private static MinionService.Minion Minion(string name, string type, string product, double npc, int tiers = 2, int storage = 64, double delay = 14, double recipe = 10)
        => new(name, Enumerable.Repeat(delay, tiers).ToList(), Enumerable.Repeat(storage, tiers).ToList(), type,
            Enumerable.Range(0, tiers).Select(_ => new List<MinionService.Cost> { Cost(product, recipe) }).ToList(), [Product(product, npc)]);

    private static MinionMarket Market(params (string Tag, double Buy, double Sell)[] prices)
        => new(prices.ToDictionary(p => p.Tag, p => new MinionItemPrice(p.Buy, p.Sell)), new Dictionary<string, double>(), new Dictionary<string, MinionCompaction>());

    private static MinionSetupInput Setup(string tag, string? fuel = null, string? shipping = null, params string[] upgrades)
        => new() { Id = "a", GeneratorTag = tag, Fuel = fuel, Shipping = shipping, Upgrades = upgrades.ToList() };

    private static MinionSetupResult Evaluate(MinionSetupEvaluator evaluator, MinionSetupInput setup, double away = 12)
        => evaluator.Evaluate(new MinionSetupRequest { Setups = [setup], AwayHours = away }, DateTime.UtcNow).Setups.Single();

    /// <summary>Coal at 5 coins, a 64 item storage: 64 items per 12 h visit are all it can sell.</summary>
    private static MinionSetupEvaluator CoalEvaluator(int storage = 64, params (string, double, double)[] extra)
        => new([Minion("Coal Minion", "Mining", "COAL", 1, storage: storage)],
            Market([("COAL", 5, 4), .. extra]));

    /// <summary>A wheat minion with a storage that never fills, so only speed matters; no fuel shares its product tag.</summary>
    private static MinionSetupEvaluator WheatEvaluator(params (string, double, double)[] extra)
        => new([Minion("Wheat Minion", "Farming", "WHEAT", 1, storage: 6400)], Market([("WHEAT", 5, 4), .. extra]));

    [Test]
    public void MoneySetupCombinesBothSlotsAndDeductsTemporaryFuelOnlyOnce()
    {
        var evaluator = WheatEvaluator(("HYPER_CATALYST", 1000, 900), ("MINION_EXPANDER", 10, 9),
            ("ENCHANTED_HOPPER", 100, 90), ("FLYCATCHER_UPGRADE", 1, 1));

        var best = evaluator.BestSetups.Single();

        best.Tier.Should().Be(2);
        best.Upgrades.Should().Equal("Minion Expander", "Minion Expander");
        best.Hopper.Should().BeNull();
        best.Fuel.Should().Be("Hyper Catalyst");
        best.FuelCostPerDay.Should().Be(2000);
        best.SetupCost.Should().Be(2 * 10 * 5 + 2 * 10);
        // Six hours of 4x output followed by six hours without fuel, twice a day.
        best.CoinsPerDay.Should().BeApproximately(86400 * 1.1 / 28 * 2.5 * 4 - 2000, 0.1);
        evaluator.BestSetups.Should().BeSameAs(evaluator.BestSetups);
    }

    [Test]
    public void MoneySetupAccountsForOverflowAndOnlySuggestsPricedCompatibleEquipment()
    {
        var evaluator = CoalEvaluator(64, ("BUDGET_HOPPER", 10, 9), ("ENCHANTED_HOPPER", 100, 90),
            ("ENCHANTED_LAVA_BUCKET", 200, 190), ("PLASMA_BUCKET", 0, 30), ("BERBERIS_FUEL_INJECTOR", 1, 1));

        var best = evaluator.BestSetups.Single();

        best.Fuel.Should().Be("Enchanted Lava Bucket");
        best.Upgrades.Should().BeEmpty();
        best.Hopper.Should().Be("Enchanted Golden Hopper");
        best.SetupCost.Should().Be(400);
        best.CoinsPerDay.Should().BeApproximately(128 * 4 + (86400 * 1.25 / 28 - 128) * 0.7, 0.1);
    }

    [Test]
    public void BidlessAskCannotWinThePublicRanking()
    {
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 1),
            Minion("Wheat Minion", "Farming", "WHEAT", 1)], Market(("WHEAT", 10, 9), ("COAL", 5000000, 0)));

        evaluator.BestSetups.First().Name.Should().Be("Wheat Minion");
        evaluator.BestSetups.Last().CoinsPerDay.Should().Be(128);
        Evaluate(evaluator, Setup("COAL_GENERATOR_1")).CoinsPerHour.Should().BeApproximately(64 * 5000000 / 12d, 0.01);
    }

    [Test]
    public void MoneyRankingSkipsRestrictedMinionsAndTakesTheBestReachableTier()
    {
        var coal = Minion("Coal Minion", "Mining", "COAL", 1);
        coal.Upgrade[1][0] = Cost("MISSING", 1);
        var evaluator = new MinionSetupEvaluator([coal, Minion("Wheat Minion", "Farming", "WHEAT", 1),
            Minion("Sven Minion", "Slayer", "WHEAT", 1)], Market(("WHEAT", 10, 9), ("COAL", 5, 4)));

        evaluator.BestSetups.Select(m => (m.Name, m.Tier)).Should().Equal(("Wheat Minion", 2), ("Coal Minion", 1));
    }

    [Test]
    public void BaselineCoinsPerHour_IsWhatTheStorageCanSellBetweenVisits()
    {
        var result = Evaluate(CoalEvaluator(), Setup("COAL_GENERATOR_1"));

        result.Known.Should().BeTrue();
        result.CoinsPerHour.Should().BeApproximately(64 * 5 / 12.0, 0.01);
        result.StorageLimited.Should().BeTrue();
        result.HoursToFill.Should().BeApproximately(64 * 28 / 3600.0, 0.01);
    }

    [Test]
    public void UnknownMinionOrTier_IsNotKnown_WithNullFiguresNeverZero()
    {
        var evaluator = CoalEvaluator();

        var unknown = Evaluate(evaluator, Setup("LILY_PAD_GENERATOR_7"));
        var tooHigh = Evaluate(evaluator, Setup("COAL_GENERATOR_9"));

        foreach (var result in new[] { unknown, tooHigh })
        {
            result.Known.Should().BeFalse();
            result.CoinsPerHour.Should().BeNull();
            result.HoursToFill.Should().BeNull();
            result.Options.Should().BeEmpty();
            result.Replacements.Should().BeEmpty();
        }
    }

    [Test]
    public void TierComesFromTheTagSuffix_OrFromTheField()
    {
        var evaluator = CoalEvaluator(storage: 6400);

        var bySuffix = Evaluate(evaluator, Setup("COAL_GENERATOR_2"));
        var byField = Evaluate(evaluator, new MinionSetupInput { Id = "a", GeneratorTag = "COAL_GENERATOR", Tier = 2 });

        bySuffix.Tier.Should().Be(2);
        byField.CoinsPerHour.Should().Be(bySuffix.CoinsPerHour);
    }

    [Test]
    public void ABetterPermanentFuel_IsOfferedWithItsCostAndPayback()
    {
        var evaluator = WheatEvaluator(("ENCHANTED_LAVA_BUCKET", 100, 90));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));

        var fuel = result.Options.Single(o => o.Kind == "fuel");
        fuel.Tag.Should().Be("ENCHANTED_LAVA_BUCKET");
        fuel.ItemCost.Should().Be(100);
        fuel.Recurring.Should().BeFalse();
        fuel.DeltaCoinsPerHour.Should().BeApproximately(result.CoinsPerHour!.Value * 0.25, 0.1);
        fuel.PaybackHours.Should().BeApproximately(100 / fuel.DeltaCoinsPerHour, 0.1);
    }

    [Test]
    public void FuelThatOnlyBurnsShortlyIsNotSuggested_WhenItsRunningCostExceedsTheGain()
    {
        var evaluator = WheatEvaluator(("COAL_BLOCK", 500, 400));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));

        result.Options.Should().NotContain(o => o.Tag == "COAL_BLOCK");
    }

    [Test]
    public void ShortLivedFuel_BoostsOnlyItsShareOfTheAwayTime()
    {
        // Foul Flesh: +90% for 5 h of 12 h away, one item per visit
        var evaluator = CoalEvaluator(6400, ("FOUL_FLESH", 2, 1));
        var baseline = Evaluate(evaluator, Setup("COAL_GENERATOR_2")).CoinsPerHour!.Value;

        var fuel = Evaluate(evaluator, Setup("COAL_GENERATOR_2")).Options.Single(o => o.Tag == "FOUL_FLESH");

        fuel.Recurring.Should().BeTrue();
        fuel.PaybackHours.Should().BeNull();
        var expectedGain = baseline * 0.9 * 5 / 12 - 2 / 12.0;
        fuel.DeltaCoinsPerHour.Should().BeApproximately(expectedGain, 0.6);
    }

    [Test]
    public void TierUpgradeChargesOnlyTheNextRecipeAndRequiresItsFullPrice()
    {
        var coal = Minion("Coal Minion", "Mining", "COAL", 1) with
        {
            Storage = [64, 192],
            Upgrade = [[Cost("COAL", 80)], [Cost("ENCHANTED_COAL", 8)]]
        };
        var setup = Setup("COAL_GENERATOR_1");
        var evaluator = new MinionSetupEvaluator([coal], Market(("COAL", 5, 4), ("ENCHANTED_COAL", 50, 40)));
        var option = Evaluate(evaluator, setup).Options.Single(o => o.Kind == "tier");
        option.Tag.Should().Be("COAL_GENERATOR_2");
        option.ItemCost.Should().Be(400);
        option.DeltaCoinsPerHour.Should().BeApproximately(128 * 5 / 12d, 0.01);
        Evaluate(evaluator, Setup("COAL_GENERATOR_2")).Options.Should().NotContain(o => o.Kind == "tier");
        Evaluate(new MinionSetupEvaluator([coal], Market(("COAL", 5, 4))), setup).Options.Should().NotContain(o => o.Kind == "tier");
    }

    [TestCase("FISHING_GENERATOR_2")]
    [TestCase("COD_GENERATOR_2")]
    public void CodTierUpgradeUsesTheCurrentTag(string generatorTag)
    {
        var cod = Minion("Cod Minion", "Fishing", "RAW_FISH", 1, tiers: 3) with { Storage = [64, 64, 192] };
        var evaluator = new MinionSetupEvaluator([cod], Market(("RAW_FISH", 5, 4)));

        Evaluate(evaluator, Setup(generatorTag)).Options.Single(o => o.Kind == "tier").Tag.Should().Be("COD_GENERATOR_3");
    }

    [Test]
    public void SmelterCannotTransferFromIronToDiamond()
    {
        var iron = Minion("Iron Minion", "Mining", "IRON_ORE", 1);
        var diamond = Minion("Diamond Minion", "Mining", "DIAMOND", 100);
        var evaluator = new MinionSetupEvaluator([iron, diamond], Market(("DIAMOND", 100, 90)));
        Evaluate(evaluator, Setup("IRON_GENERATOR_1")).Replacements.Should().ContainSingle();
        Evaluate(evaluator, Setup("IRON_GENERATOR_1", upgrades: ["AUTO_SMELTER"])).Replacements.Should().BeEmpty();
    }

    [Test]
    public void TimedDropsStopWhenStorageFillsDuringTheBurn()
    {
        var coal = Minion("Coal Minion", "Mining", "COAL", 0, delay: 15);
        var evaluator = new MinionSetupEvaluator([coal], Market(("RAW_SOULFLOW", 100, 90)));
        var setup = Setup("COAL_GENERATOR_1", "FOUL_FLESH", upgrades: ["SOULFLOW_ENGINE"]);
        var soulflowPerHour = 3600d / 105;
        var expected = 64 * soulflowPerHour / (114 + soulflowPerHour);
        Evaluate(evaluator, setup, 12).CoinsPerHour.Should().BeApproximately(expected * 100 / 12, 0.01);
    }

    [Test]
    public void ExpiringFuelsKeepTheSameProductsOnBothSidesOfTheBurn()
    {
        // Exclusive flower fuels change the output set but never expire.
        MinionSetupData.Fuels.Where(f => !f.Permanent).Should().OnlyContain(f => f.OnlyFor == null);
    }

    [Test]
    public void HopperSellsOnlyTheDropsProducedAfterStorageFills()
    {
        var coal = Minion("Coal Minion", "Mining", "COAL", 0, delay: 15, storage: 960);
        var market = Market() with { Prices = new Dictionary<string, MinionItemPrice> { ["RAW_SOULFLOW"] = new(100, 90, 20) } };
        var evaluator = new MinionSetupEvaluator([coal], market);
        var setup = Setup("COAL_GENERATOR_1", "FOUL_FLESH", "BUDGET_HOPPER", "SOULFLOW_ENGINE");
        var soulflow = 3600d / 105;
        var fillHours = 5 + (960 - 5 * (114 + soulflow)) / (60 + soulflow);
        var result = Evaluate(evaluator, setup, 12);
        result.HoursToFill.Should().BeApproximately(fillHours, 0.01);
        result.CoinsPerHour.Should().BeApproximately(soulflow * (fillHours * 100 + (12 - fillHours) * 10) / 12, 0.01);
    }

    [Test]
    public void DualCompactorsMakeSnowBlocksBeforeEnchanting()
    {
        var snow = Minion("Snow Minion", "Mining", "SNOW_BALL", 1, storage: 576);
        var market = Market() with { Compaction = new Dictionary<string, MinionCompaction> { ["SNOW_BALL"] = new("ENCHANTED_SNOW_BLOCK", 640) } };
        var evaluator = new MinionSetupEvaluator([snow], market);
        var both = Evaluate(evaluator, Setup("SNOW_GENERATOR_1", upgrades: ["COMPACTOR", "SUPER_COMPACTOR_3000"]));
        var plain = Evaluate(evaluator, Setup("SNOW_GENERATOR_1", upgrades: ["COMPACTOR"]));
        both.HoursToFill.Should().BeGreaterThan(plain.HoursToFill.Value);
    }

    [TestCase(64, 64 * 28 / 10800d)]
    [TestCase(1600, 3 + (1600 * 28 - 3 * 10800) / 3600d)]
    public void FillTimeAccountsForCatalystBurningFirst(int storage, double hours)
    {
        var result = Evaluate(CoalEvaluator(storage, ("CATALYST", 2, 1)), Setup("COAL_GENERATOR_2", "CATALYST"));
        result.HoursToFill.Should().BeApproximately(hours, 0.01);
    }

    [Test]
    public void FuelWithoutAPrice_IsNeverSuggested()
    {
        var result = Evaluate(WheatEvaluator(), Setup("WHEAT_GENERATOR_2"));

        result.Options.Should().BeEmpty();
    }

    [Test]
    public void ACompactor_ReplacesNothing_WhenASlotIsFree_AndStretchesALimitedStorage()
    {
        var evaluator = CoalEvaluator(64, ("COMPACTOR", 1000, 900));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_1"));

        var option = result.Options.Single(o => o.Kind == "upgrade");
        option.Tag.Should().Be("COMPACTOR");
        option.Replaces.Should().BeNull();
        option.CoinsPerHour.Should().BeApproximately(576 * 5 / 12.0, 0.1);
        option.PaybackHours.Should().BeApproximately(1000 / option.DeltaCoinsPerHour, 0.1);
    }

    [Test]
    public void ACompactor_IsNotOffered_WhenTheProductHasNoBlockForm()
    {
        var evaluator = new MinionSetupEvaluator([Minion("Cobblestone Minion", "Mining", "COBBLESTONE", 1)],
            Market(("COBBLESTONE", 3, 2), ("COMPACTOR", 1000, 900)));

        var result = Evaluate(evaluator, Setup("COBBLESTONE_GENERATOR_1"));

        result.Options.Should().BeEmpty();
    }

    [Test]
    public void WithBothSlotsTaken_TheUpgradeReplacesTheOneWhoseLossCostsTheLeast()
    {
        var evaluator = CoalEvaluator(6400, ("DIAMOND_SPREADING", 500, 400), ("DIAMOND", 100, 90));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_2", null, null, "FLYCATCHER_UPGRADE", "MINION_EXPANDER"));

        var option = result.Options.Single(o => o.Tag == "DIAMOND_SPREADING");
        option.Replaces.Should().Be("MINION_EXPANDER");
        option.DeltaCoinsPerHour.Should().BeGreaterThan(0);
    }

    [Test]
    public void DiamondSpreading_IsOfferedToAnyMinion_NotOnlyMiningOnes()
    {
        var evaluator = new MinionSetupEvaluator([Minion("Wheat Minion", "Farming", "WHEAT", 1, storage: 6400)],
            Market(("WHEAT", 3, 2), ("DIAMOND_SPREADING", 500, 400), ("DIAMOND", 100, 90)));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));

        result.Options.Should().Contain(o => o.Tag == "DIAMOND_SPREADING");
    }

    [Test]
    public void TheExtraDiamond_IsValuedAtItsNpcPrice_WhenNobodyListsIt()
    {
        var diamond = Minion("Diamond Minion", "Mining", "DIAMOND", 8);
        var wheat = Minion("Wheat Minion", "Farming", "WHEAT", 1, storage: 6400);
        var evaluator = new MinionSetupEvaluator([wheat, diamond], Market(("WHEAT", 3, 2)));

        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));
        var spread = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", null, null, "DIAMOND_SPREADING"));

        spread.CoinsPerHour.Should().BeGreaterThan(plain.CoinsPerHour!.Value + 1);
    }

    [Test]
    public void InfernoFuelBlock_IsNeverSuggested_AndIsReportedWhenWorn()
    {
        var evaluator = WheatEvaluator(("INFERNO_FUEL_BLOCK", 100, 90));

        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));
        var worn = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", "INFERNO_FUEL_BLOCK"));

        plain.Options.Should().BeEmpty();
        worn.UnknownItems.Should().Contain("INFERNO_FUEL_BLOCK");
        worn.UnreliableFigure.Should().BeTrue();
    }

    [Test]
    public void AWornFuelTheDataDoesNotKnow_GetsNoFuelOptions()
    {
        var evaluator = WheatEvaluator(("ENCHANTED_LAVA_BUCKET", 100, 90), ("HAMSTER_WHEEL", 100, 90));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", "MYSTERY_FUEL"));

        result.Options.Should().NotContain(o => o.Kind == "fuel");
        result.UnknownItems.Should().Contain("MYSTERY_FUEL");
        result.CoinsPerHour.Should().NotBeNull();
    }

    [TestCase("INFERNO_HYPERGOLIC_BLAZE_ROD")]
    [TestCase("INFERNO_FUEL_BLOCK")]
    public void AWornInfernoFuel_MakesTheFigureUnreliable(string fuel)
    {
        var evaluator = WheatEvaluator(("ENCHANTED_LAVA_BUCKET", 100, 90));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", fuel));

        result.UnreliableFigure.Should().BeTrue();
        result.CoinsPerHour.Should().BeNull();
        result.Options.Should().BeEmpty();
    }

    [Test]
    public void SolarPanel_WornIsListedSoTheFigureIsMarked()
    {
        var result = Evaluate(WheatEvaluator(), Setup("WHEAT_GENERATOR_2", "SOLAR_PANEL"));

        result.UnknownItems.Should().Contain("SOLAR_PANEL");
    }

    [Test]
    public void SolarPanel_IsNeverSuggested_ButUnderstoodWhenWorn()
    {
        var evaluator = WheatEvaluator(("SOLAR_PANEL", 100, 90));

        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));
        var worn = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", "SOLAR_PANEL"));

        plain.Options.Should().BeEmpty();
        worn.CoinsPerHour.Should().BeApproximately(plain.CoinsPerHour!.Value * 1.25, 0.1);
    }

    [Test]
    public void AFuelThatBurnsLongerThanTheAwayTime_CostsOneItemPerBurnTime()
    {
        // Hamster Wheel: +50 % for 24 h, away 12 h: full duty, one wheel per day
        var evaluator = WheatEvaluator(("HAMSTER_WHEEL", 240, 200));
        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2")).CoinsPerHour!.Value;

        var fuel = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2")).Options.Single(o => o.Tag == "HAMSTER_WHEEL");

        fuel.DeltaCoinsPerHour.Should().BeApproximately(plain * 0.5 - 240 / 24.0, 0.3);
    }

    [Test]
    public void EverburningFlame_GivesCombatMinionsFiveMorePercent()
    {
        var flame = MinionSetupData.Fuel("EVERBURNING_FLAME")!;

        flame.SpeedFor("Mining").Should().BeApproximately(0.35, 1e-9);
        flame.SpeedFor("Combat").Should().BeApproximately(0.40, 1e-9);
    }

    [Test]
    public void FuelNamesAreTheGameTags()
    {
        MinionSetupData.Fuel("CHEESE_FUEL").Should().NotBeNull();
        MinionSetupData.Fuel("TASTY_CHEESE").Should().BeNull();
        MinionSetupData.Fuel("INFERNO_FUEL_BLOCK").Should().BeNull();
        MinionSetupData.BlockForms.Keys.Should().NotContain(["NETHER_STALK", "BONE"]);
    }

    [Test]
    public void WithBothSlotsOnUnknownUpgrades_NothingIsReplaced()
    {
        var evaluator = WheatEvaluator(("DIAMOND_SPREADING", 500, 400), ("DIAMOND", 100, 90));

        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", null, null, "MYSTERY_A", "MYSTERY_B"));

        result.Options.Should().NotContain(o => o.Kind == "upgrade");
    }

    [Test]
    public void AnUpgradeThatDoesNotApplyToTheMinion_IsNeverReplaced()
    {
        // Berberis only works in farming minions, so on a mining minion its slot is not the evaluator's to take
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 1, storage: 6400)],
            Market(("COAL", 5, 4), ("DIAMOND_SPREADING", 500, 400), ("DIAMOND", 100, 90)));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_2", null, null, "BERBERIS_FUEL_INJECTOR", "MYSTERY_B"));

        result.Options.Should().NotContain(o => o.Kind == "upgrade");
    }

    [Test]
    public void BerberisFuelInjector_SpeedsUpFarmingMinions()
    {
        var evaluator = WheatEvaluator();

        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));
        var worn = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", null, null, "BERBERIS_FUEL_INJECTOR"));

        worn.CoinsPerHour.Should().BeApproximately(plain.CoinsPerHour!.Value * 1.15, 0.1);
    }

    [TestCase("SOULFLOW_ENGINE", 105)]
    [TestCase("LESSER_SOULFLOW_ENGINE", 185)]
    public void SoulflowEnginesHalveBaseDropsAndProduceOnAnOfflineTimer(string tag, int seconds)
    {
        var evaluator = WheatEvaluator(("RAW_SOULFLOW", 100, 90));
        var result = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", null, null, tag));
        result.CoinsPerHour.Should().BeApproximately(5 * 0.5 * 3600 / 28 + 100 * 3600d / seconds, 0.01);
    }

    [Test]
    public void FourDropsGiveFourTimesTheSpreadingGain()
    {
        var snow = Minion("Snow Minion", "Mining", "SNOW_BALL", 1, storage: 6400, delay: 6.5)
            with { Products = [Product("SNOW_BALL", 1, 4)] };
        var evaluator = new MinionSetupEvaluator([snow], Market(("DIAMOND", 10, 9), ("DIAMOND_SPREADING", 100, 90)));
        var result = Evaluate(evaluator, Setup("SNOW_GENERATOR_1"), 1);
        result.Options.Single(o => o.Tag == "DIAMOND_SPREADING").DeltaCoinsPerHour.Should().BeApproximately(3600d / 13 * 4, 0.01);
    }

    [Test]
    public void DwarvenCompactorSmeltsBeforeCompacting()
    {
        var market = Market(("IRON_INGOT", 10, 9), ("ENCHANTED_IRON", 100, 90)) with
        {
            Compaction = new Dictionary<string, MinionCompaction> { ["IRON_INGOT"] = new("ENCHANTED_IRON", 160) }
        };
        var iron = Minion("Iron Minion", "Mining", "IRON_ORE", 3, storage: 640, delay: 10);
        var evaluator = new MinionSetupEvaluator([iron], market);
        Evaluate(evaluator, Setup("IRON_GENERATOR_1", null, null, "DWARVEN_COMPACTOR"), 1).CoinsPerHour.Should().Be(300);
    }

    [TestCase("SLAYER_PROMOTION")]
    [TestCase("ENCHANTED_EGG")]
    public void UnverifiedOrIncompatibleUpgradesDoNotGiveAdvice(string tag)
    {
        var result = Evaluate(WheatEvaluator(), Setup("WHEAT_GENERATOR_2", null, null, tag));
        result.UnreliableFigure.Should().BeTrue();
        result.Options.Should().BeEmpty();
    }

    [Test]
    public void TwoCopiesOfAnUpgrade_FillBothSlots_AndTheirEffectsAdd()
    {
        var evaluator = WheatEvaluator(("DIAMOND_SPREADING", 500, 400), ("DIAMOND", 100, 90));

        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2")).CoinsPerHour!.Value;
        var twice = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2", null, null, "MINION_EXPANDER", "MINION_EXPANDER"));

        twice.CoinsPerHour.Should().BeApproximately(plain * 1.10, 0.1);
        var option = twice.Options.Single(o => o.Tag == "DIAMOND_SPREADING");
        option.Replaces.Should().Be("MINION_EXPANDER");
    }

    [Test]
    public void DiamondSpreadingContributesToTheSameCompactedBatch()
    {
        var market = Market(("DIAMOND", 5, 4), ("ENCHANTED_DIAMOND", 100, 90)) with
        {
            Compaction = new Dictionary<string, MinionCompaction> { ["DIAMOND"] = new("ENCHANTED_DIAMOND", 160) }
        };
        var evaluator = new MinionSetupEvaluator([Minion("Diamond Minion", "Mining", "DIAMOND", 1, storage: 640, delay: 12)], market);
        var setup = Setup("DIAMOND_GENERATOR_2", null, null, "SUPER_COMPACTOR_3000", "DIAMOND_SPREADING");
        // 150 harvests + 15 bonus diamonds make one enchanted diamond and five raw.
        Evaluate(evaluator, setup, 1).CoinsPerHour.Should().Be(125);
    }

    [Test]
    public void AWornSuperCompactor_ValuesCompleteBatchesAndTheRawRemainder()
    {
        var market = new MinionMarket(
            new Dictionary<string, MinionItemPrice> { ["COAL"] = new(5, 4), ["ENCHANTED_COAL"] = new(100, 90) },
            new Dictionary<string, double>(), new Dictionary<string, MinionCompaction> { ["COAL"] = new("ENCHANTED_COAL", 160) });
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 1, storage: 6400)], market);

        var raw = Evaluate(evaluator, Setup("COAL_GENERATOR_2")).CoinsPerHour!.Value;
        var compacted = Evaluate(evaluator, Setup("COAL_GENERATOR_2", null, null, "SUPER_COMPACTOR_3000")).CoinsPerHour!.Value;

        // 12 h at 28 s per harvest is 1542 coal, 9 enchanted coal at 100 and the remaining coal at 5: worse than selling raw, and the compactor cannot be skipped
        compacted.Should().BeApproximately((9 * 100 + (1542.86 - 9 * 160) * 5) / 12, 0.5);
        compacted.Should().BeLessThan(raw);
    }

    [Test]
    public void ABlockOfAnUnpricedItem_IsWorthNineTimesTheNpcPrice()
    {
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 3)], Market(("COMPACTOR", 1000, 900)));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_1", null, null, "COMPACTOR"));

        // 576 coal fit, 64 blocks at 27
        result.CoinsPerHour.Should().BeApproximately(64 * 27 / 12.0, 0.1);
    }

    [Test]
    public void SlayerMinions_AreNeverOfferedAsReplacements()
    {
        var slayer = Minion("Revenant Minion", "Slayer", "ROTTEN_FLESH", 50);
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 1), slayer], Market(("COAL", 5, 4), ("ROTTEN_FLESH", 500, 400)));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_2"));

        result.Replacements.Should().BeEmpty();
    }

    [Test]
    public void EmptyUpgradeEntriesAndAnEmptyFuel_AreTreatedAsNothing()
    {
        var evaluator = WheatEvaluator();
        var plain = Evaluate(evaluator, Setup("WHEAT_GENERATOR_2"));
        var input = Setup("WHEAT_GENERATOR_2");
        input.Fuel = "";
        input.Shipping = "";
        input.Upgrades = ["", null!];

        var result = Evaluate(evaluator, input);

        result.CoinsPerHour.Should().Be(plain.CoinsPerHour);
        MinionSetupValidator.Validate(new MinionSetupRequest { Setups = [input] }).Should().BeNull();
    }

    [Test]
    public void AHopper_EarnsFromTheOverflowOfAFullMinion()
    {
        var evaluator = new MinionSetupEvaluator([Minion("Cobblestone Minion", "Mining", "COBBLESTONE", 1)],
            Market(("COBBLESTONE", 3, 2), ("BUDGET_HOPPER", 50, 40)));

        var result = Evaluate(evaluator, Setup("COBBLESTONE_GENERATOR_1"));

        var hopper = result.Options.Single(o => o.Kind == "shipping");
        hopper.Tag.Should().Be("BUDGET_HOPPER");
        var overflowSeconds = 12 * 3600 - 64 * 28;
        hopper.DeltaCoinsPerHour.Should().BeApproximately(overflowSeconds / 28.0 * 1 * 0.5 / 12, 0.1);
    }

    [Test]
    public void UnknownItems_AreReported_AndDoNotChangeTheFigure()
    {
        var evaluator = CoalEvaluator();

        var plain = Evaluate(evaluator, Setup("COAL_GENERATOR_1"));
        var odd = Evaluate(evaluator, Setup("COAL_GENERATOR_1", "MYSTERY_FUEL", "MYSTERY_HOPPER", "MYSTERY_UPGRADE"));

        odd.UnknownItems.Should().BeEquivalentTo("MYSTERY_FUEL", "MYSTERY_HOPPER", "MYSTERY_UPGRADE");
        odd.CoinsPerHour.Should().Be(plain.CoinsPerHour);
    }

    [Test]
    public void AWornTimeLimitedFuelWithoutPrice_IsFlagged()
    {
        var result = Evaluate(WheatEvaluator(), Setup("WHEAT_GENERATOR_1", "ENCHANTED_BREAD"));

        result.UnpricedFuel.Should().BeTrue();
    }

    [Test]
    public void ABetterMinion_IsOfferedWithCraftCostAndPayback_AndOneWithMissingRequirementsIsNot()
    {
        var gold = Minion("Gold Minion", "Mining", "GOLD_INGOT", 4, recipe: 100);
        var pelts = new MinionService.Minion("Pelt Minion", [14d, 14d], [64, 64], "Mining",
            [[Cost("GOLD_INGOT", 1)], [new MinionService.Cost("Pelts", 5)]], [Product("GOLD_INGOT", 4)]);
        var evaluator = new MinionSetupEvaluator([Minion("Coal Minion", "Mining", "COAL", 1), gold, pelts],
            Market(("COAL", 5, 4), ("GOLD_INGOT", 8, 7)));

        var result = Evaluate(evaluator, Setup("COAL_GENERATOR_2"));

        var replacement = result.Replacements.Single();
        replacement.Name.Should().Be("Gold Minion");
        replacement.Tier.Should().Be(2);
        replacement.Cost.Should().Be(2 * 100 * 8);
        replacement.CostIsFloor.Should().BeFalse();
        replacement.DeltaCoinsPerHour.Should().BeApproximately(64 * 8 / 12.0 - 64 * 5 / 12.0, 0.1);
        replacement.PaybackHours.Should().BeApproximately(replacement.Cost / replacement.DeltaCoinsPerHour, 0.1);
    }

    [Test]
    public void ReplacementsAndOptionsIncludeLowerGainAlternativesForThePaybackFilter()
    {
        var many = Enumerable.Range(0, 8).Select(i => Minion($"M{i} Minion", "Mining", $"P{i}", 1, storage: 6400)).ToList();
        var prices = Enumerable.Range(0, 8).Select(i => ($"P{i}", 10.0 * (i + 1), 1.0)).ToList();
        prices.Add(("ENCHANTED_LAVA_BUCKET", 100, 90));
        prices.Add(("MAGMA_BUCKET", 100, 90));
        prices.Add(("PLASMA_BUCKET", 100, 90));
        var evaluator = new MinionSetupEvaluator(many, Market(prices.ToArray()));

        var result = Evaluate(evaluator, Setup("M0_GENERATOR_2"));

        result.Replacements.Should().HaveCount(many.Count - 1);
        result.Replacements.Select(r => r.DeltaCoinsPerHour).Should().BeInDescendingOrder();
        result.Options.Select(o => o.DeltaCoinsPerHour).Should().BeInDescendingOrder();
    }

    [Test]
    public void InstallingANoopUpgradeCannotChangeHopperProceeds()
    {
        var coal = Minion("Coal Minion", "Mining", "COAL", 1);
        var evaluator = new MinionSetupEvaluator([coal], Market() with
        {
            Prices = new Dictionary<string, MinionItemPrice> { ["COAL"] = new(12, 9, 10) }
        });
        var plain = Evaluate(evaluator, Setup("COAL_GENERATOR_1", null, "BUDGET_HOPPER"));
        var smelter = Evaluate(evaluator, Setup("COAL_GENERATOR_1", null, "BUDGET_HOPPER", "DWARVEN_COMPACTOR"));
        smelter.CoinsPerHour.Should().Be(plain.CoinsPerHour);
        plain.CoinsPerHour.Should().BeApproximately((64 * 12 + (12 * 3600d / 28 - 64) * 5) / 12, 0.01);
    }

    [Test]
    public void ABatchKeepsTheIdsAndOrderOfTheRequest()
    {
        var first = Setup("COAL_GENERATOR_1");
        first.Id = "x";
        var second = Setup("NOPE_GENERATOR_1");
        second.Id = "y";

        var response = CoalEvaluator().Evaluate(new MinionSetupRequest { Setups = [first, second] }, DateTime.UtcNow);

        response.Setups.Select(s => s.Id).Should().Equal("x", "y");
        response.AwayHours.Should().Be(MinionSetupValidator.DefaultAwayHours);
    }
}
