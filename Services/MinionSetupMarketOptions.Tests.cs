#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using Coflnet.Sky.Commands.Shared;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class MinionSetupMarketOptionsTests
{
    private static MinionService.Minion Coal() => new("Coal Minion", [14, 13], [6400, 6400], "Mining",
        [[new("Coal", 80) { Tag = "COAL" }], [new("Enchanted Coal", 8) { Tag = "ENCHANTED_COAL" }]],
        [new("Coal", 1, 1, null, null) { Tag = "COAL" }]);

    private static MinionMarket Market(params (string Tag, double Buy, double Sell)[] prices)
        => new(prices.ToDictionary(p => p.Tag, p => new MinionItemPrice(p.Buy, p.Sell)),
            new Dictionary<string, double>(), new Dictionary<string, MinionCompaction>());

    private static MinionSetupResult Evaluate(MinionMarket market, params MinionService.Minion[] minions)
        => new MinionSetupEvaluator(minions, market).Evaluate(new MinionSetupRequest
        {
            Setups = [new() { Id = "a", GeneratorTag = "COAL_GENERATOR_1" }]
        }, DateTime.UtcNow).Setups.Single();

    [Test]
    public void StandingBidsDoNotPriceAnInstantFuelPurchaseOrTierRecipe()
    {
        var market = Market(("COAL", 80, 60), ("ENCHANTED_LAVA_BUCKET", 0, 100), ("ENCHANTED_COAL", 0, 40));

        var options = Evaluate(market, Coal()).Options;

        options.Should().NotContain(o => o.Tag == "ENCHANTED_LAVA_BUCKET" || o.Kind == "tier");
    }

    [Test]
    public void AProfitableTierRemainsAvailableBehindFiveHigherGainOptionsWithLongPayback()
    {
        var market = Market(("COAL", 80, 60), ("ENCHANTED_COAL", 50, 40), ("DIAMOND", 1000, 900),
            ("ENCHANTED_LAVA_BUCKET", 10_000_000, 9_000_000), ("MAGMA_BUCKET", 10_000_000, 9_000_000),
            ("PLASMA_BUCKET", 10_000_000, 9_000_000), ("EVERBURNING_FLAME", 10_000_000, 9_000_000),
            ("DIAMOND_SPREADING", 10_000_000, 9_000_000));

        var options = Evaluate(market, Coal()).Options;

        options.Take(5).Should().OnlyContain(o => o.PaybackHours > 14 * 24);
        options.Skip(5).Should().Contain(o => o.Tag == "COAL_GENERATOR_2" && o.PaybackHours < 14 * 24);
    }

    [Test]
    public void AReplacementWithNoPricedIngredientsIsOmitted()
    {
        var gold = new MinionService.Minion("Gold Minion", [14], [6400], "Mining",
            [[new("Unavailable Material", 8) { Tag = "UNAVAILABLE_MATERIAL" }]],
            [new("Gold Ingot", 1, 1, null, null) { Tag = "GOLD_INGOT" }]);
        var market = Market(("COAL", 80, 60), ("GOLD_INGOT", 100, 90), ("UNAVAILABLE_MATERIAL", 0, 30));

        Evaluate(market, Coal(), gold).Replacements.Should().BeEmpty();
    }
}
