#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.Api.Services;

/// <summary>The market inputs of the minion calculations: prices of both sides, exp per item and the compaction steps.</summary>
public record MinionMarket(
    IReadOnlyDictionary<string, MinionItemPrice> Prices,
    IReadOnlyDictionary<string, double> Experience,
    IReadOnlyDictionary<string, MinionCompaction> Compaction);

/// <summary>
/// Evaluates placed minion setups with <see cref="MinionCalculator"/> and looks for single changes that raise the coins per hour:
/// another fuel, an upgrade in a free or the weakest known slot, a hopper, or another minion type at the same tier. Pure, no I/O.
/// Modelling decisions (all UNVERIFIED against the game, see <see cref="MinionSetupData"/>):
/// the player collects every <c>awayHours</c> and refuels then, so a fuel burning shorter than that only boosts the share
/// <c>duration / awayHours</c> of the time and costs one item per <c>max(duration, awayHours)</c>; a worn compactor always compacts,
/// so the minion is valued as selling the compacted form only (a block is worth its parts, the Super Compactor sells the enchanted
/// forms at their market price like the ranking endpoint). A worn fuel the data does not know is never swapped (no fuel options),
/// a worn Inferno fuel makes the figure unreliable like a Soulflow engine.
/// </summary>
public class MinionSetupEvaluator
{
    public const int MaxOptions = 5;
    public const int MaxReplacements = 3;
    public const int UpgradeSlots = 2;
    /// <summary>Slayer minions need slayer drops and cannot be crafted from the market alone.</summary>
    private const string SlayerType = "Slayer";
    private const string FuelKind = "fuel", UpgradeKind = "upgrade", ShippingKind = "shipping";

    private readonly IReadOnlyDictionary<string, MinionService.Minion> minions;
    private readonly MinionMarket market;
    private readonly MinionCalculator calculator;
    private readonly Dictionary<string, MinionCompaction> blockSteps = new();
    private readonly Dictionary<string, double> npcPrices;

    public MinionSetupEvaluator(IEnumerable<MinionService.Minion> minions, MinionMarket market)
    {
        this.minions = minions.ToDictionary(m => m.Name, StringComparer.OrdinalIgnoreCase);
        this.market = market;
        npcPrices = this.minions.Values.SelectMany(m => m.Products).Where(p => p.Tag != null).GroupBy(p => p.Tag).ToDictionary(g => g.Key, g => g.First().NpcPrice);
        calculator = new MinionCalculator(WithBlockPrices(market.Prices), market.Experience, market.Compaction);
    }

    /// <summary>
    /// The prices extended by the block forms, each worth the sum of its parts. A block of an item without a price gets none: the
    /// compacted product then carries nine times the npc price of the raw item (see <see cref="Compact"/>).
    /// </summary>
    private Dictionary<string, MinionItemPrice> WithBlockPrices(IReadOnlyDictionary<string, MinionItemPrice> prices)
    {
        var extended = new Dictionary<string, MinionItemPrice>(prices);
        foreach (var (tag, amount) in MinionSetupData.BlockForms)
        {
            var key = MinionSetupData.BlockKey(tag);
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
        if (!minions.TryGetValue(MinionTagNames.DataName(type), out var minion) || tier > minion.TierDelay.Count || tier > minion.Storage.Count)
            return Unknown(input.Id, tier);
        var setup = new Setup(NullIfEmpty(input.Fuel), (input.Upgrades ?? []).Where(u => !string.IsNullOrEmpty(u)).ToList(), NullIfEmpty(input.Shipping));
        if (setup.Upgrades.Any(u => MinionSetupData.Upgrade(u)?.UnknownOutput == true) || MinionSetupData.IsInfernoFuel(setup.Fuel))
            return Unreliable(input.Id, minion, tier, setup);
        if (Run(minion, tier, setup, away) is not { } current)
            return Unknown(input.Id, tier);
        return new MinionSetupResult(input.Id, true, minion.Name, tier, Math.Round(current.CoinsPerHour, 2), Math.Round(current.HoursToFill, 2), current.StorageLimited,
            UnknownItems(setup), current.FuelUnpriced, Options(type, minion, tier, setup, current, away), Replacements(minion, tier, setup, current, away));
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static MinionSetupResult Unknown(string id, int tier)
        => new(id, false, null, tier, null, null, false, [], false, [], []);

    /// <summary>The minion is known but wears an item (Soulflow engine, Inferno fuel) with an unmodelled output effect: no figure rather than a wrong one.</summary>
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
            && !IsSlayer(minion) && type != "FISHING")
        {
            var step = minion with { Upgrade = [minion.Upgrade[tier]] };
            var (cost, missing, unpriced) = calculator.SetupCost(step, 1, MinionBuyMode.InstaBuy);
            if (cost > 0 && missing.Count == 0 && unpriced.Count == 0 && Run(minion, tier + 1, setup, away) is { } next)
                options.Add(Option("tier", $"{type}_GENERATOR_{tier + 1}", $"tier {tier + 1}", null, cost, next, current, false));
        }
        options.AddRange(UpgradeOptions(minion, tier, setup, current, away));
        options.AddRange(ShippingOptions(minion, tier, setup, current, away));
        return options.Where(o => o.DeltaCoinsPerHour > 0).OrderByDescending(o => o.DeltaCoinsPerHour).Take(MaxOptions).ToList();
    }

    private IEnumerable<MinionSetupOption> FuelOptions(MinionService.Minion minion, int tier, Setup setup, Outcome current, double away)
    {
        foreach (var fuel in MinionSetupData.Fuels.Where(f => f.Suggest && f.Tag != setup.Fuel))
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
        foreach (var upgrade in MinionSetupData.Upgrades.Where(u => u.Suggest && !setup.Upgrades.Contains(u.Tag) && Applies(u, minion)))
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
    /// Puts the upgrade in a free slot, or replaces the known, replaceable worn upgrade whose loss costs the least. An upgrade the data
    /// does not know, that does not apply to this minion or whose effect is not modelled is never replaced; with no candidate
    /// there is no placement. Only one copy of a duplicated upgrade is replaced.
    /// </summary>
    private (Outcome? Outcome, string? Replaced) BestPlacement(MinionService.Minion minion, int tier, Setup setup, string tag, double away)
    {
        if (setup.Upgrades.Count < UpgradeSlots)
            return (Run(minion, tier, setup with { Upgrades = setup.Upgrades.Append(tag).ToList() }, away), null);
        return setup.Upgrades.Distinct().Where(old => IsReplaceable(old, minion))
            .Select(old => (Outcome: Run(minion, tier, setup with { Upgrades = Without(setup.Upgrades, old).Append(tag).ToList() }, away), Replaced: (string?)old))
            .Where(r => r.Outcome != null)
            .DefaultIfEmpty((null, null))
            .MaxBy(r => r.Outcome?.CoinsPerHour ?? double.MinValue);
    }

    private static bool IsReplaceable(string tag, MinionService.Minion minion)
        => MinionSetupData.Upgrade(tag) is { Replaceable: true } effect && Applies(effect, minion);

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
        var candidates = minions.Values.Where(m => m.Name != minion.Name && m.Name != "Fishing Minion" && !IsSlayer(m) && tier <= m.TierDelay.Count && tier <= m.Storage.Count);
        return candidates.Select(other => Replacement(other, tier, setup, current, away)).OfType<MinionReplacement>()
            .OrderByDescending(r => r.DeltaCoinsPerHour).Take(MaxReplacements).ToList();
    }

    private static bool IsSlayer(MinionService.Minion minion) => string.Equals(minion.Type, SlayerType, StringComparison.OrdinalIgnoreCase);

    private MinionReplacement? Replacement(MinionService.Minion other, int tier, Setup setup, Outcome current, double away)
    {
        if (Run(other, tier, setup, away) is not { } outcome)
            return null;
        var delta = outcome.CoinsPerHour - current.CoinsPerHour;
        if (delta <= 0)
            return null;
        var (cost, missing, unpriced) = calculator.SetupCost(other, tier, MinionBuyMode.InstaBuy);
        if (missing.Count > 0)
            return null;
        return new MinionReplacement(other.Name, tier, Math.Round(outcome.CoinsPerHour, 2), Math.Round(delta, 2), Math.Round(cost, 1), unpriced.Count > 0, Math.Round(cost / delta, 1));
    }

    // calculation

    private Outcome? Run(MinionService.Minion minion, int tier, Setup setup, double away)
    {
        var fuel = MinionSetupData.Fuel(setup.Fuel);
        var upgrades = setup.Upgrades.Select(MinionSetupData.Upgrade).OfType<MinionUpgradeEffect>().Where(u => Applies(u, minion)).ToList();
        var duty = fuel?.DurationHours is { } hours ? Math.Min(1, hours / away) : 1;
        var fuelPrice = fuel == null || fuel.Permanent ? 0 : Price(fuel.Tag);
        var query = new MinionQuery
        {
            OfflineSeconds = away * 3600,
            Tier = tier,
            Sell = MinionSellMode.SellOffer,
            SpeedBoost = (fuel?.SpeedFor(minion.Type) ?? 0) * duty + upgrades.Sum(u => u.SpeedBoost),
            OutputMultiplier = 1 + ((fuel?.OutputMultiplier ?? 1) - 1) * duty,
            FuelCostPerDay = FuelCostPerDay(fuel, fuelPrice, away),
            HopperNpcShare = MinionSetupData.Hopper(setup.Shipping)?.NpcShare,
            AllowCompaction = false,
        };
        var kind = upgrades.Select(u => u.Compaction).DefaultIfEmpty(MinionCompactionKind.None).Max();
        var shaped = Compact(WithExtraProducts(minion, upgrades), kind);
        var outlook = calculator.Evaluate(shaped, tier, query);
        if (outlook == null)
            return null;
        var fillHours = outlook.SecondsToFill / 3600;
        // The average rate gives the total over a visit, but fuel burns at the start of it.
        if (fuel?.DurationHours is { } duration)
        {
            var baseSpeed = 1 + upgrades.Sum(u => u.SpeedBoost);
            var activeRate = (baseSpeed + fuel.SpeedFor(minion.Type)) * fuel.OutputMultiplier;
            var work = fillHours * (1 + query.SpeedBoost) * query.OutputMultiplier;
            fillHours = work <= duration * activeRate ? work / activeRate : duration + (work - duration * activeRate) / baseSpeed;
        }
        return new Outcome(outlook.CoinsPerDay / 24, fillHours, outlook.StorageLimited, fuelPrice == null);
    }

    /// <summary>One item per visit, and an item that burns longer than the away time is not replaced at the next visit: <c>max(duration, away)</c>.</summary>
    private static double FuelCostPerDay(MinionFuelEffect? fuel, double? price, double away)
    {
        if (fuel == null || fuel.DurationHours is not { } hours || price == null)
            return 0;
        return price.Value * 24 / Math.Max(hours, away);
    }

    /// <summary>
    /// The minion as a worn compactor sees it: every product with a compacted form is replaced by that form (storage counts the
    /// stored items, so <c>1/amount</c> per harvest), worth <c>amount</c> times the npc price of the raw item when the form has no price.
    /// </summary>
    private MinionService.Minion Compact(MinionService.Minion minion, MinionCompactionKind kind)
    {
        if (kind == MinionCompactionKind.None)
            return minion;
        var steps = kind == MinionCompactionKind.Enchanted ? market.Compaction : blockSteps;
        var products = minion.Products.Select(p => p.Tag != null && steps.TryGetValue(p.Tag, out var step) ? Folded(p, step) : p).ToList();
        return minion with { Products = products };
    }

    private static MinionService.Product Folded(MinionService.Product product, MinionCompaction step)
        => new(product.ItemName, product.PerTime / step.Amount, product.NpcPrice * step.Amount, product.Exp, product.ExpType) { Tag = step.Tag };

    private MinionService.Minion WithExtraProducts(MinionService.Minion minion, IReadOnlyList<MinionUpgradeEffect> upgrades)
    {
        var extras = upgrades.Where(u => u.ExtraProductTag != null)
            .Select(u => new MinionService.Product(u.Name, u.ExtraPerHarvest, npcPrices.GetValueOrDefault(u.ExtraProductTag!), null, null) { Tag = u.ExtraProductTag })
            .ToList();
        return extras.Count == 0 ? minion : minion with { Products = minion.Products.Concat(extras).ToList() };
    }

    private static bool Applies(MinionUpgradeEffect upgrade, MinionService.Minion minion)
        => upgrade.OnlyForTypes == null || upgrade.OnlyForTypes.Contains(minion.Type, StringComparer.OrdinalIgnoreCase);

    /// <summary>What it costs to buy one of the item right now, null when nobody lists it.</summary>
    private double? Price(string tag)
    {
        if (!market.Prices.TryGetValue(tag, out var price))
            return null;
        var cost = price.InstaBuy > 0 ? price.InstaBuy : price.InstaSell;
        return cost > 0 ? cost : null;
    }

    private record Setup(string? Fuel, List<string> Upgrades, string? Shipping);

    private record Outcome(double CoinsPerHour, double HoursToFill, bool StorageLimited, bool FuelUnpriced);
}
