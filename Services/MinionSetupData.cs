#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// A minion fuel. <see cref="DurationHours"/> is null for fuels that never run out.
/// </summary>
/// <param name="Tag">Item tag</param>
/// <param name="Name">Display name</param>
/// <param name="SpeedBoost">Fraction added to the speed while it burns (0.25 is +25%)</param>
/// <param name="OutputMultiplier">Multiplier of the resources per harvest while it burns</param>
/// <param name="DurationHours">How long one item burns, null when permanent</param>
/// <param name="Suggest">Whether the evaluator offers it (otherwise it is only understood when worn)</param>
/// <param name="BonusType">Minion type (the "type" of minion_data.json) that gets <paramref name="BonusSpeed"/> on top</param>
/// <param name="BonusSpeed">Extra speed fraction for minions of <paramref name="BonusType"/></param>
/// <param name="Approximate">The boost is only partly true (a day-only fuel counted all day): a setup wearing it lists it in <c>unknownItems</c> so the figure is marked</param>
public record MinionFuelEffect(string Tag, string Name, double SpeedBoost, double OutputMultiplier, double? DurationHours,
    bool Suggest = true, string? BonusType = null, double BonusSpeed = 0, bool Approximate = false)
{
    public bool Permanent => DurationHours == null;

    /// <summary>The speed fraction while burning in a minion of <paramref name="minionType"/>.</summary>
    public double SpeedFor(string minionType)
        => SpeedBoost + (BonusType != null && string.Equals(BonusType, minionType, StringComparison.OrdinalIgnoreCase) ? BonusSpeed : 0);
}

/// <summary>What an upgrade slot item does. Only the listed effects are modelled.</summary>
/// <param name="Tag">Item tag</param>
/// <param name="Name">Display name</param>
/// <param name="SpeedBoost">Fraction added to the speed</param>
/// <param name="Compaction">Whether it folds products into denser items</param>
/// <param name="ExtraProductTag">Item the upgrade adds next to the minion's own products</param>
/// <param name="ExtraPerHarvest">Items of <paramref name="ExtraProductTag"/> per harvest</param>
/// <param name="OnlyForTypes">Minion types (the "type" of minion_data.json) the upgrade works for, null for all</param>
/// <param name="Suggest">Whether the evaluator offers it as an improvement (otherwise it is only understood when present)</param>
/// <param name="Replaceable">Whether a suggestion may take its slot; false for items whose effect is not modelled</param>
/// <param name="UnknownOutput">The item changes what the minion produces in a way that is not modelled: the figure of a setup wearing it is unreliable</param>
public record MinionUpgradeEffect(string Tag, string Name, double SpeedBoost = 0, MinionCompactionKind Compaction = MinionCompactionKind.None,
    string? ExtraProductTag = null, double ExtraPerHarvest = 0, string[]? OnlyForTypes = null, bool Suggest = true,
    bool Replaceable = true, bool UnknownOutput = false);

/// <summary>How an upgrade stretches the storage.</summary>
public enum MinionCompactionKind
{
    None,
    /// <summary>Vanilla storage blocks, 9 (or 4) items per block.</summary>
    Blocks,
    /// <summary>Enchanted forms, the ratios the crafting recipes give.</summary>
    Enchanted
}

/// <summary>A hopper: sells the overflow of a full minion at a share of the npc value.</summary>
/// <param name="Tag">Item tag</param>
/// <param name="Name">Display name</param>
/// <param name="NpcShare">Share of the npc value paid for the overflow</param>
public record MinionShippingEffect(string Tag, string Name, double NpcShare);

/// <summary>
/// The named fuel, upgrade and hopper data of the setup evaluation, in one place. None of it comes from an API.
/// UNVERIFIED unless stated otherwise: numbers are from the wiki as remembered, or from observation, and every consumer treats
/// them as estimates. The speed boosts of fuels also appear in SkyUserState's MinionMechanics (type-agnostic there, so the Combat bonus of Everburning Flame exists only here).
/// </summary>
public static class MinionSetupData
{
    /// <summary>Confirmed in game (SkyUserState, 2026-12): Redstone IX with an Enchanted Lava Bucket shows 16.8 s = 21 s / 1.25.</summary>
    public const string ConfirmedFuel = "ENCHANTED_LAVA_BUCKET";

    public static readonly IReadOnlyList<MinionFuelEffect> Fuels =
    [
        new("COAL", "Coal", 0.05, 1, 0.5),
        new("COAL_BLOCK", "Block of Coal", 0.05, 1, 5),
        new("ENCHANTED_BREAD", "Enchanted Bread", 0.05, 1, 12),
        new("ENCHANTED_COAL", "Enchanted Coal", 0.10, 1, 24),
        new("ENCHANTED_CHARCOAL", "Enchanted Charcoal", 0.20, 1, 36),
        // day only, the share of the day is not guessed
        new("SOLAR_PANEL", "Solar Panel", 0.25, 1, null, Suggest: false, Approximate: true),
        new("ENCHANTED_LAVA_BUCKET", "Enchanted Lava Bucket", 0.25, 1, null),
        new("MAGMA_BUCKET", "Magma Bucket", 0.30, 1, null),
        new("PLASMA_BUCKET", "Plasma Bucket", 0.35, 1, null),
        new("EVERBURNING_FLAME", "Everburning Flame", 0.35, 1, null, BonusType: "Combat", BonusSpeed: 0.05),
        new("HAMSTER_WHEEL", "Hamster Wheel", 0.50, 1, 24),
        new("FOUL_FLESH", "Foul Flesh", 0.90, 1, 5),
        new("CHEESE_FUEL", "Tasty Cheese", 0, 2, 1),
        new("CATALYST", "Catalyst", 0, 3, 3),
        new("HYPER_CATALYST", "Hyper Catalyst", 0, 4, 6),
        // Inferno fuels (INFERNO_FUEL_*, HEAVY, HYPERGOLIC) are not modelled: they only work in Inferno minions and Inferno_Fuel_Block is a
        // crafting ingredient, so they are neither suggested nor valued when worn (reported in unknownItems)
    ];

    public static readonly IReadOnlyList<MinionUpgradeEffect> Upgrades =
    [
        new("COMPACTOR", "Compactor", Compaction: MinionCompactionKind.Blocks),
        new("SUPER_COMPACTOR_3000", "Super Compactor 3000", Compaction: MinionCompactionKind.Enchanted),
        // works in any minion (NEU repo); 0.1 diamond per harvest is UNVERIFIED
        new("DIAMOND_SPREADING", "Diamond Spreading", ExtraProductTag: "DIAMOND", ExtraPerHarvest: 0.1),
        new("MINION_EXPANDER", "Minion Expander", SpeedBoost: 0.05),
        // understood when worn, never suggested: which minions it works for is not known
        new("FLYCATCHER_UPGRADE", "Flycatcher", SpeedBoost: 0.20, Suggest: false),
        new("BERBERIS_FUEL_INJECTOR", "Berberis Fuel Injector", SpeedBoost: 0.15, OnlyForTypes: ["Farming"], Suggest: false),
        // the extra output of the Soulflow engines is not modelled: a setup wearing one has no figure, and its slot is never taken
        new("SOULFLOW_ENGINE", "Soulflow Engine", Suggest: false, Replaceable: false, UnknownOutput: true),
        new("LESSER_SOULFLOW_ENGINE", "Lesser Soulflow Engine", Suggest: false, Replaceable: false, UnknownOutput: true),
    ];

    public static readonly IReadOnlyList<MinionShippingEffect> Hoppers =
    [
        new("BUDGET_HOPPER", "Budget Hopper", 0.5),
        new("ENCHANTED_HOPPER", "Enchanted Hopper", 0.7),
    ];

    /// <summary>Vanilla storage blocks the plain Compactor folds products into: items per block. UNVERIFIED.</summary>
    public static readonly IReadOnlyDictionary<string, int> BlockForms = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["COAL"] = 9, ["IRON_INGOT"] = 9, ["GOLD_INGOT"] = 9, ["DIAMOND"] = 9, ["EMERALD"] = 9, ["REDSTONE"] = 9, ["INK_SACK:4"] = 9,
        ["SLIME_BALL"] = 9, ["MELON"] = 9, ["WHEAT"] = 9, ["ICE"] = 9,
        ["SNOW_BALL"] = 4, ["CLAY_BALL"] = 4, ["QUARTZ"] = 4, ["GLOWSTONE_DUST"] = 4,
    };

    private static readonly Dictionary<string, MinionFuelEffect> FuelByTag = Fuels.ToDictionary(f => f.Tag, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, MinionUpgradeEffect> UpgradeByTag = Upgrades.ToDictionary(u => u.Tag, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, MinionShippingEffect> HopperByTag = Hoppers.ToDictionary(h => h.Tag, StringComparer.OrdinalIgnoreCase);

    /// <summary>Inferno fuels (INFERNO_FUEL_*, HEAVY, HYPERGOLIC) multiply the output of Inferno minions in ways that are not modelled.</summary>
    public static bool IsInfernoFuel(string? tag) => tag != null && tag.StartsWith("INFERNO_", StringComparison.OrdinalIgnoreCase);

    public static MinionFuelEffect? Fuel(string? tag) => tag != null && FuelByTag.TryGetValue(tag, out var fuel) ? fuel : null;

    public static MinionUpgradeEffect? Upgrade(string? tag) => tag != null && UpgradeByTag.TryGetValue(tag, out var upgrade) ? upgrade : null;

    public static MinionShippingEffect? Hopper(string? tag) => tag != null && HopperByTag.TryGetValue(tag, out var hopper) ? hopper : null;

    /// <summary>The synthetic price key of the block form of a product (see <see cref="MinionSetupEvaluator"/>).</summary>
    public static string BlockKey(string productTag) => "BLOCK_OF:" + productTag;
}
