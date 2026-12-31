#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Api.Services;

/// <summary>The market inputs of the minion calculations: prices of both sides, exp per item and the compaction steps.</summary>
public record MinionMarket(
    IReadOnlyDictionary<string, MinionItemPrice> Prices,
    IReadOnlyDictionary<string, double> Experience,
    IReadOnlyDictionary<string, MinionCompaction> Compaction);

/// <summary>
/// Evaluates placed minion setups with <see cref="MinionCalculator"/> and looks for single changes that raise the coins per hour:
/// another fuel, an upgrade in a free or the weakest known slot, a hopper, or another minion type at the same tier. Pure, no I/O.
/// The player collects every <c>awayHours</c> and refuels then. A temporary fuel boosts the first part of the visit
/// and costs one item per <c>max(duration, awayHours)</c>. A worn compactor always compacts,
/// so the minion sells compacted batches and the remainder (a block is worth its parts, the Super Compactor sells complete enchanted
/// forms at their market price like the ranking endpoint). A worn fuel the data does not know is never swapped (no fuel options),
/// a worn Inferno fuel makes the figure unreliable.
/// </summary>
public class MinionSetupEvaluator
{
    public const int UpgradeSlots = 2;
    /// <summary>Slayer minions need slayer drops and cannot be crafted from the market alone.</summary>
    private const string SlayerType = "Slayer";
    private const string FuelKind = "fuel", UpgradeKind = "upgrade", ShippingKind = "shipping";

    private readonly IReadOnlyDictionary<string, MinionService.Minion> minions;
    private readonly MinionMarket market;
    private readonly MinionCalculator calculator;
    private readonly Dictionary<string, MinionCompaction> blockSteps = new();
    private readonly Dictionary<string, double> npcPrices;
    private readonly Lazy<List<MinionProfitSetup>> bestSetups;

    /// <summary>Computed once per market snapshot and only when the public ranking is requested.</summary>
    public IReadOnlyList<MinionProfitSetup> BestSetups => bestSetups.Value;

    public MinionSetupEvaluator(IEnumerable<MinionService.Minion> minions, MinionMarket market)
    {
        this.minions = minions.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);
        this.market = market;
        npcPrices = this.minions.Values.SelectMany(m => m.Products).Where(p => p.Tag != null).GroupBy(p => p.Tag).ToDictionary(g => g.Key, g => g.First().NpcPrice);
        calculator = new MinionCalculator(WithBlockPrices(market.Prices), market.Experience, market.Compaction);
        bestSetups = new(() => this.minions.Values.Where(m => !IsSlayer(m))
            .Select(m => Setups(m).OrderByDescending(s => s.CoinsPerDay).ThenBy(s => s.SetupCost).FirstOrDefault())
            .OfType<MinionProfitSetup>().OrderByDescending(s => s.CoinsPerDay).ThenBy(s => s.SetupCost).ToList());
    }

    private IEnumerable<MinionProfitSetup> Setups(MinionService.Minion minion)
    {
        var basis = calculator.Best(minion, new MinionQuery { AllowCompaction = false, Sell = MinionSellMode.InstaSell });
        if (basis == null || basis.SetupCost <= 0)
            yield break;

        var fuels = MinionSetupData.Fuels.Where(f => f.Suggest && (f.OnlyFor == null || f.OnlyFor == minion.Name)
            && Price(f.Tag) != null).Prepend(null).ToList();
        // Shipping only affects overflow. The highest NPC share dominates every cheaper hopper for daily income.
        var hopper = MinionSetupData.Hoppers.Where(h => Price(h.Tag) != null).MaxBy(h => h.NpcShare);
        foreach (var slots in UpgradePairs(minion))
        {
            var cost = basis.SetupCost + slots.Sum(u => Price(u.Tag)!.Value);
            var tags = slots.Select(u => u.Tag).ToList();
            var names = slots.Select(u => u.Name).ToList();
            foreach (var fuel in fuels)
            {
                var setup = new Setup(fuel?.Tag, tags, hopper?.Tag);
                // A public top pick must be backed by bids. An asking price alone need never sell.
                var result = Run(minion, basis.Tier, setup, MinionSetupValidator.DefaultAwayHours, MinionSellMode.InstaSell);
                if (result == null || result.CoinsPerHour <= 0)
                    continue;
                var shipping = result.StorageLimited ? hopper : null;
                var permanent = cost + (fuel?.Permanent == true ? Price(fuel.Tag)!.Value : 0)
                    + (shipping == null ? 0 : Price(shipping.Tag)!.Value);
                yield return new MinionProfitSetup(minion.Name, basis.Tier, Math.Round(result.CoinsPerHour * 24, 1),
                    Math.Round(permanent, 1), !basis.FullyPriced, fuel?.Name, Math.Round(result.FuelCostPerDay, 1),
                    names, shipping?.Name);
            }
        }
    }

    private IEnumerable<List<MinionUpgradeEffect>> UpgradePairs(MinionService.Minion minion)
    {
        var options = MinionSetupData.Upgrades.Where(u => u.Suggest && u.Applies(minion.Name, minion.Type)
            && Price(u.Tag) != null).ToList();
        yield return [];
        for (int i = 0; i < options.Count; i++)
        {
            yield return [options[i]];
            for (int j = options[i].Stackable ? i : i + 1; j < options.Count; j++)
                yield return [options[i], options[j]];
        }
    }

    /// <summary>
    /// The prices extended by the block forms, each worth the sum of its parts. A block of an item without a price gets none: the
    /// compacted product then carries nine times the npc price of the raw item.
    /// </summary>
    private Dictionary<string, MinionItemPrice> WithBlockPrices(IReadOnlyDictionary<string, MinionItemPrice> prices)
    {
        var extended = new Dictionary<string, MinionItemPrice>(prices);
        foreach (var (tag, amount) in MinionSetupData.BlockForms)
        {
            var key = "BLOCK_OF:" + tag;
            blockSteps[tag] = new MinionCompaction(key, amount);
            if (prices.TryGetValue(tag, out var raw))
                extended[key] = new MinionItemPrice(raw.InstaBuy * amount, raw.InstaSell * amount, raw.NpcSell * amount);
        }
        return extended;
    }

    public MinionSetupEvaluationResponse Evaluate(MinionSetupRequest request, DateTime now)
    {
        var away = request.AwayHours ?? MinionSetupValidator.DefaultAwayHours;
        var results = request.Setups.Select(s => EvaluateSetup(s, away)).ToList();
        return new MinionSetupEvaluationResponse(results, away, now);
    }

    private MinionSetupResult EvaluateSetup(MinionSetupInput input, double away)
    {
        MinionTagNames.TryParse(input.GeneratorTag, out var type, out _);
        var tier = MinionSetupValidator.TierOf(input);
        if (!minions.TryGetValue(MinionTagNames.DataName(type), out var minion) || tier < 1 || tier > minion.TierDelay.Count || tier > minion.Storage.Count)
            return Unknown(input.Id, tier);
        var setup = new Setup(NullIfEmpty(input.Fuel), (input.Upgrades ?? []).Where(u => !string.IsNullOrEmpty(u)).Select(u => u.ToUpperInvariant()).ToList(), NullIfEmpty(input.Shipping));
        if (!Compatible(minion, setup) || MinionSetupData.IsInfernoFuel(setup.Fuel))
            return Unreliable(input.Id, minion, tier, setup);
        if (Run(minion, tier, setup, away) is not { } current)
            return Unknown(input.Id, tier);
        return new MinionSetupResult(input.Id, true, minion.Name, tier, Math.Round(current.CoinsPerHour, 2), Math.Round(current.HoursToFill, 2), current.StorageLimited,
            UnknownItems(setup), current.FuelUnpriced, Options(type, minion, tier, setup, current, away), Replacements(minion, tier, setup, current, away));
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value.ToUpperInvariant();

    private static bool Compatible(MinionService.Minion minion, Setup setup)
    {
        if (!minion.Products.Any(p => p.PerTime > 0) || setup.Upgrades.Count > UpgradeSlots
            || MinionSetupData.Fuel(setup.Fuel)?.OnlyFor is { } name && name != minion.Name)
            return false;
        if (setup.Upgrades.Count(u => u is "LESSER_SOULFLOW_ENGINE" or "SOULFLOW_ENGINE" or "LAZULIAN_BRAIN") > 1)
            return false;
        foreach (var tag in setup.Upgrades)
        {
            if (MinionSetupData.Upgrade(tag) is not { } effect)
                continue;
            if (effect.UnknownOutput || !effect.Applies(minion.Name, minion.Type)
                || !effect.Stackable && setup.Upgrades.Count(u => u == tag) > 1)
                return false;
        }
        return true;
    }

    private static MinionSetupResult Unknown(string id, int tier)
        => new(id, false, null, tier, null, null, false, [], false, [], []);

    /// <summary>The minion is known but wears an item with an unmodelled output effect: no figure rather than a wrong one.</summary>
    private static MinionSetupResult Unreliable(string id, MinionService.Minion minion, int tier, Setup setup)
        => new(id, true, minion.Name, tier, null, null, false, UnknownItems(setup), false, [], [], UnreliableFigure: true);

    private static IReadOnlyList<string> UnknownItems(Setup setup)
    {
        var unknown = new List<string>();
        if (setup.Fuel != null && (MinionSetupData.Fuel(setup.Fuel) is not { } fuel || fuel.Approximate))
            unknown.Add(setup.Fuel);
        if (setup.Shipping != null && MinionSetupData.Hopper(setup.Shipping) == null)
            unknown.Add(setup.Shipping);
        unknown.AddRange(setup.Upgrades.Where(u => MinionSetupData.Upgrade(u) == null));
        return unknown;
    }

    // changes

    private List<MinionSetupOption> Options(string type, MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        var options = new List<MinionSetupOption>();
        if (setup.Fuel == null || MinionSetupData.Fuel(setup.Fuel) != null)
            options.AddRange(FuelOptions(minion, tier, setup, current, away));
        // The placed minion already pays for every step through its current tier.
        if (tier < minion.Upgrade.Count && tier < minion.TierDelay.Count && tier < minion.Storage.Count
            && !IsSlayer(minion))
        {
            var step = minion with { Upgrade = [minion.Upgrade[tier]] };
            var (cost, missing, unpriced) = calculator.SetupCost(step, 1, MinionBuyMode.InstaBuy);
            if (cost > 0 && missing.Count == 0 && unpriced.Count == 0 && Run(minion, tier + 1, setup, away) is { } next)
                options.Add(Option("tier", $"{type}_GENERATOR_{tier + 1}", $"tier {tier + 1}", null, cost, next, current, false));
        }
        options.AddRange(UpgradeOptions(minion, tier, setup, current, away));
        options.AddRange(ShippingOptions(minion, tier, setup, current, away));
        return options.Where(o => o.DeltaCoinsPerHour > 0).OrderByDescending(o => o.DeltaCoinsPerHour).ToList();
    }

    private IEnumerable<MinionSetupOption> FuelOptions(MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        foreach (var fuel in MinionSetupData.Fuels.Where(f => f.Suggest && f.Tag != setup.Fuel && (f.OnlyFor == null || f.OnlyFor == minion.Name)))
        {
            if (Price(fuel.Tag) is not { } cost)
                continue;
            if (Run(minion, tier, setup with { Fuel = fuel.Tag }, away) is not { } outcome)
                continue;
            yield return Option(FuelKind, fuel.Tag, fuel.Name, setup.Fuel, cost, outcome, current, !fuel.Permanent);
        }
    }

    private IEnumerable<MinionSetupOption> UpgradeOptions(MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        foreach (var upgrade in MinionSetupData.Upgrades.Where(u => u.Suggest && (u.Stackable || !setup.Upgrades.Contains(u.Tag)) && u.Applies(minion.Name, minion.Type)))
        {
            if (Price(upgrade.Tag) is not { } cost)
                continue;
            var (placed, replaced) = BestPlacement(minion, tier, setup, upgrade.Tag, away);
            if (placed is not { } outcome)
                continue;
            yield return Option(UpgradeKind, upgrade.Tag, upgrade.Name, replaced, cost, outcome, current, false);
        }
    }

    /// <summary>
    /// Choose a free slot or the least costly swap. Leave progression and profile-limited items in place.
    /// </summary>
    private (Outcome? Outcome, string? Replaced) BestPlacement(MinionService.Minion minion, int tier, Setup setup, string tag, double away)
    {
        if (setup.Upgrades.Count < UpgradeSlots)
            return (Run(minion, tier, setup with { Upgrades = setup.Upgrades.Append(tag).ToList() }, away), null);
        return setup.Upgrades.Distinct().Where(old => MinionSetupData.Upgrade(old)?.Suggest == true)
            .Select(old => (Outcome: Run(minion, tier, setup with { Upgrades = Without(setup.Upgrades, old).Append(tag).ToList() }, away), Replaced: (string?)old))
            .Where(r => r.Outcome != null)
            .DefaultIfEmpty((null, null))
            .MaxBy(r => r.Outcome?.CoinsPerHour ?? double.MinValue);
    }

    /// <summary>The list without the first occurrence of <paramref name="tag"/>.</summary>
    private static List<string> Without(IReadOnlyList<string> upgrades, string tag)
    {
        var copy = upgrades.ToList();
        copy.Remove(tag);
        return copy;
    }

    private IEnumerable<MinionSetupOption> ShippingOptions(MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        foreach (var hopper in MinionSetupData.Hoppers.Where(h => h.Tag != setup.Shipping))
        {
            if (Price(hopper.Tag) is not { } cost)
                continue;
            if (Run(minion, tier, setup with { Shipping = hopper.Tag }, away) is not { } outcome)
                continue;
            yield return Option(ShippingKind, hopper.Tag, hopper.Name, setup.Shipping, cost, outcome, current, false);
        }
    }

    private static MinionSetupOption Option(string kind, string tag, string name, string? replaces, double cost, Outcome outcome, Outcome current, bool recurring)
    {
        var delta = outcome.CoinsPerHour - current.CoinsPerHour;
        return new MinionSetupOption(kind, tag, name, replaces, Math.Round(cost, 1), Math.Round(outcome.CoinsPerHour, 2), Math.Round(delta, 2),
            recurring || delta <= 0 ? null : Math.Round(cost / delta, 1), recurring);
    }

    private IReadOnlyList<MinionReplacement> Replacements(MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        var candidates = minions.Values.Where(m => m.Name != minion.Name && !IsSlayer(m) && tier <= m.TierDelay.Count && tier <= m.Storage.Count);
        return candidates.Select(other => Replacement(other, tier, setup, current, away)).OfType<MinionReplacement>()
            .OrderByDescending(r => r.DeltaCoinsPerHour).ToList();
    }

    private static bool IsSlayer(MinionService.Minion minion) => string.Equals(minion.Type, SlayerType, StringComparison.OrdinalIgnoreCase);

    private MinionReplacement? Replacement(MinionService.Minion other, int tier, Setup setup, Outcome current, double away)
    {
        if (!Compatible(other, setup) || Run(other, tier, setup, away) is not { } outcome)
            return null;
        var delta = outcome.CoinsPerHour - current.CoinsPerHour;
        if (delta <= 0)
            return null;
        var (cost, missing, unpriced) = calculator.SetupCost(other, tier, MinionBuyMode.InstaBuy);
        if (missing.Count > 0 || cost == 0 && unpriced.Count > 0)
            return null;
        return new MinionReplacement(other.Name, tier, Math.Round(outcome.CoinsPerHour, 2), Math.Round(delta, 2), Math.Round(cost, 1), unpriced.Count > 0, Math.Round(cost / delta, 1));
    }

    // calculation

    private Outcome? Run(MinionService.Minion minion, int tier, Setup setup, double away, MinionSellMode sell = MinionSellMode.SellOffer)
    {
        var fuel = MinionSetupData.Fuel(setup.Fuel);
        var upgrades = setup.Upgrades.Select(MinionSetupData.Upgrade).OfType<MinionUpgradeEffect>().ToList();
        var upgradeSpeed = upgrades.Sum(u => u.SpeedBoost);
        var fuelPrice = fuel == null || fuel.Permanent ? 0 : Price(fuel.Tag);
        var query = new MinionQuery
        {
            OfflineSeconds = away * 3600,
            Tier = tier,
            Sell = sell,
            SpeedBoost = (fuel?.SpeedFor(minion.Type) ?? 0) + upgradeSpeed,
            OutputMultiplier = fuel?.OutputMultiplier ?? 1,
            FuelCostPerDay = FuelCostPerDay(fuel, fuelPrice, away),
            HopperNpcShare = MinionSetupData.Hopper(setup.Shipping)?.NpcShare,
            AllowCompaction = false,
        };
        var kind = upgrades.Select(u => u.Compaction).DefaultIfEmpty(MinionCompactionKind.None).Max();
        var steps = kind switch
        {
            MinionCompactionKind.Enchanted => market.Compaction,
            MinionCompactionKind.Blocks => blockSteps,
            _ => null
        };
        // A plain Compactor supplies the intermediate snow blocks for the enchanted recipe.
        if (kind == MinionCompactionKind.Enchanted && setup.Upgrades.Contains("COMPACTOR") && minion.Name == "Snow Minion")
        {
            var block = blockSteps["SNOW_BALL"];
            steps = new Dictionary<string, MinionCompaction>(market.Compaction)
            {
                ["SNOW_BALL"] = market.Compaction.TryGetValue("SNOW_BALL", out var snow) ? snow with { Previous = block } : block
            };
        }
        var produced = WithProducts(minion, setup, tier, query);
        Dictionary<string, double>? unfueled = null;
        if (fuel?.DurationHours != null)
        {
            var after = query with { SpeedBoost = upgradeSpeed, OutputMultiplier = 1 };
            var seconds = minion.TierDelay[tier - 1] * MinionCalculator.ActionsPerHarvest / (1 + upgradeSpeed);
            unfueled = WithProducts(minion, setup with { Fuel = null }, tier, after).Products
                .ToDictionary(p => p.Tag, p => p.PerTime / seconds);
        }
        var outlook = calculator.EvaluateSetup(produced, tier, query, steps, fuel?.DurationHours * 3600 ?? double.PositiveInfinity, unfueled);
        return outlook == null ? null : new Outcome(outlook.CoinsPerDay / 24, outlook.SecondsToFill / 3600, outlook.StorageLimited, fuelPrice == null, query.FuelCostPerDay);
    }

    /// <summary>One item per visit, and an item that burns longer than the away time is not replaced at the next visit: <c>max(duration, away)</c>.</summary>
    private static double FuelCostPerDay(MinionFuelEffect? fuel, double? price, double away)
    {
        if (fuel == null || fuel.DurationHours is not { } hours || price == null)
            return 0;
        return price.Value * 24 / Math.Max(hours, away);
    }

    private MinionService.Minion WithProducts(MinionService.Minion minion, Setup setup, int tier, MinionQuery query)
    {
        if (setup.Upgrades.Count == 0 && MinionSetupData.Fuel(setup.Fuel)?.OnlyFor == null)
            return minion;
        var seconds = minion.TierDelay[tier - 1] * MinionCalculator.ActionsPerHarvest / (1 + query.SpeedBoost);
        var drops = MinionProduction.PerHarvest(minion.Products.Select(p => (p.Tag, p.PerTime)), minion.Name, tier,
            setup.Fuel, setup.Upgrades, seconds, query.OutputMultiplier);
        return minion with
        {
            Products = drops.Select(p => new MinionService.Product(p.Key, p.Value,
                npcPrices.GetValueOrDefault(p.Key),
                null, null) { Tag = p.Key }).ToList()
        };
    }

    /// <summary>What it costs to buy one of the item right now, null when nobody lists it.</summary>
    private double? Price(string tag)
        => market.Prices.TryGetValue(tag, out var price) && price.InstaBuy > 0 ? price.InstaBuy : null;

    private record Setup(string? Fuel, List<string> Upgrades, string? Shipping);

    private record Outcome(double CoinsPerHour, double HoursToFill, bool StorageLimited, bool FuelUnpriced, double FuelCostPerDay);
}
