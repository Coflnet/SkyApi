#nullable enable
using System;
using System.Collections.Generic;

namespace Coflnet.Sky.Api.Services;

/// <summary>Market setups ordered by daily instant-sale earnings after fuel costs and before tax, best first.</summary>
public record MinionSetupRanking(IReadOnlyList<MinionProfitSetup> Setups, double AwayHours, DateTime GeneratedAt);

/// <summary>
/// Equipment names and net daily coins at the highest market-reachable tier. SetupCost covers crafting and
/// permanent equipment only. CostIsFloor indicates missing ingredient prices. FuelCostPerDay is already deducted.
/// </summary>
public record MinionProfitSetup(string Name, int Tier, double CoinsPerDay, double SetupCost, bool CostIsFloor,
    string? Fuel, double FuelCostPerDay, IReadOnlyList<string> Upgrades, string? Hopper);

/// <summary>A batch of placed minion setups to evaluate.</summary>
public class MinionSetupRequest
{
    /// <summary>The setups, at most <see cref="MinionSetupValidator.MaxSetups"/></summary>
    public List<MinionSetupInput> Setups { get; set; } = new();
    /// <summary>
    /// Hours the player is away between collections, 12 when omitted. It decides how much a compactor, a hopper or a
    /// short lived fuel is worth, because past the point the storage fills extra speed buys nothing.
    /// </summary>
    public double? AwayHours { get; set; }
}

/// <summary>One placed minion as the mod reads it from the menu.</summary>
public class MinionSetupInput
{
    /// <summary>Echoed in the result so callers can match it to their row; unique within the request</summary>
    public string Id { get; set; } = "";
    /// <summary>Item tag of the minion, "LILY_PAD_GENERATOR_7"; a tag without the tier suffix needs <see cref="Tier"/></summary>
    public string GeneratorTag { get; set; } = "";
    /// <summary>Tier 1 to 12, only read when the tag has no tier suffix</summary>
    public int? Tier { get; set; }
    /// <summary>Item tag of the fuel, null when the slot is empty</summary>
    public string? Fuel { get; set; }
    /// <summary>Item tags of the upgrade slots (at most 2 are meaningful)</summary>
    public List<string>? Upgrades { get; set; }
    /// <summary>Item tag of the shipping item (hopper), null when the slot is empty</summary>
    public string? Shipping { get; set; }
}

/// <summary>The evaluation of every setup and when the prices were read.</summary>
public record MinionSetupEvaluationResponse(IReadOnlyList<MinionSetupResult> Setups, double AwayHours, DateTime GeneratedAt);

/// <summary>
/// What one setup yields and which single changes would raise it. <see cref="Known"/> is false when the minion is not in the
/// data (or the tier is out of range); the figures are then null, never 0.
/// </summary>
/// <param name="Id">The id of the request entry</param>
/// <param name="Known">Whether the minion could be evaluated</param>
/// <param name="Name">Display name of the minion, null when unknown</param>
/// <param name="Tier">Tier evaluated</param>
/// <param name="CoinsPerHour">Coins per hour of the current setup after running costs, null when unknown</param>
/// <param name="HoursToFill">Hours until the storage is full and the minion stops</param>
/// <param name="StorageLimited">Whether the storage fills before the player is back</param>
/// <param name="UnknownItems">Fuel, upgrade or shipping tags without effect data; the figure may be off by their effect</param>
/// <param name="UnpricedFuel">The worn fuel has no price, its running cost is missing from <paramref name="CoinsPerHour"/></param>
/// <param name="Options">Single changes with a positive gain, best first</param>
/// <param name="Replacements">Other minions at the same tier that yield more with this setup's items, best first</param>
/// <param name="UnreliableFigure">The minion wears an item whose effect on the output is not modelled (for example Slayer Promotion): no figure, no advice</param>
public record MinionSetupResult(
    string Id, bool Known, string? Name, int? Tier, double? CoinsPerHour, double? HoursToFill, bool StorageLimited,
    IReadOnlyList<string> UnknownItems, bool UnpricedFuel,
    IReadOnlyList<MinionSetupOption> Options, IReadOnlyList<MinionReplacement> Replacements, bool UnreliableFigure = false);

/// <summary>One change of tier, fuel, upgrade or shipping item.</summary>
/// <param name="Kind">fuel, upgrade, tier or shipping</param>
/// <param name="Tag">Item tag to use</param>
/// <param name="Name">Display name of the item</param>
/// <param name="Replaces">Tag of the item it replaces, null when the slot is free</param>
/// <param name="ItemCost">Coins for one item (bazaar buy price or auction price)</param>
/// <param name="CoinsPerHour">Coins per hour of the setup with the change</param>
/// <param name="DeltaCoinsPerHour">Gain over the current setup</param>
/// <param name="PaybackHours">Item cost divided by the gain, null for a recurring item</param>
/// <param name="Recurring">The item is used up (a time limited fuel); its cost is already part of <paramref name="CoinsPerHour"/></param>
public record MinionSetupOption(
    string Kind, string Tag, string Name, string? Replaces, double ItemCost, double CoinsPerHour,
    double DeltaCoinsPerHour, double? PaybackHours, bool Recurring);

/// <summary>Another minion at the tier of the current one, with the current fuel, upgrades and hopper.</summary>
/// <param name="Name">Display name, "Gold Minion"</param>
/// <param name="Tier">Tier evaluated</param>
/// <param name="CoinsPerHour">Coins per hour</param>
/// <param name="DeltaCoinsPerHour">Gain over the current minion</param>
/// <param name="Cost">Coins to craft it at that tier</param>
/// <param name="CostIsFloor">An ingredient has no price, the real cost is higher</param>
/// <param name="PaybackHours">Cost divided by the gain</param>
public record MinionReplacement(
    string Name, int Tier, double CoinsPerHour, double DeltaCoinsPerHour, double Cost, bool CostIsFloor, double PaybackHours);
