#nullable enable
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Api.Services;

/// <summary>Input checks of the batch evaluation; every message names the offending entry.</summary>
public static partial class MinionSetupValidator
{
    public const int MaxSetups = 64;
    public const int MaxUpgrades = 4;
    public const int MaxTag = 64;
    public const int MaxTier = 12;
    public const double DefaultAwayHours = 12;
    public const double MinAwayHours = 0.25;
    public const double MaxAwayHours = 168;

    [GeneratedRegex(@"^[A-Za-z0-9_:\-]+$")]
    private static partial Regex TagPattern();

    /// <summary>The first problem of the request, null when it is valid.</summary>
    public static string? Validate(MinionSetupRequest? request)
    {
        if (request?.Setups == null || request.Setups.Count == 0)
            return "setups must contain at least one entry";
        if (request.Setups.Count > MaxSetups)
            return $"at most {MaxSetups} setups per request";
        if (request.AwayHours is { } away && (double.IsNaN(away) || away < MinAwayHours || away > MaxAwayHours))
            return $"awayHours must be between {MinAwayHours} and {MaxAwayHours}";
        var ids = new HashSet<string>();
        for (var i = 0; i < request.Setups.Count; i++)
        {
            var problem = ValidateSetup(request.Setups[i], i);
            if (problem != null)
                return problem;
            if (!ids.Add(request.Setups[i].Id))
                return $"setups[{i}]: duplicate id '{request.Setups[i].Id}'";
        }
        return null;
    }

    private static string? ValidateSetup(MinionSetupInput? setup, int index)
    {
        var at = $"setups[{index}]";
        if (setup == null)
            return $"{at} is null";
        if (string.IsNullOrWhiteSpace(setup.Id) || setup.Id.Length > MaxTag)
            return $"{at}: id is required and at most {MaxTag} characters";
        var tier = TierProblem(setup);
        if (tier != null)
            return $"{at}: {tier}";
        var items = ItemProblem(setup);
        return items == null ? null : $"{at}: {items}";
    }

    private static string? TierProblem(MinionSetupInput setup)
    {
        if (!MinionTagNames.TryParse(setup.GeneratorTag, out _, out var suffix))
            return "generatorTag must look like LILY_PAD_GENERATOR_7";
        var tier = suffix ?? setup.Tier;
        if (tier == null)
            return "tier is required when the tag has no tier suffix";
        return tier < 1 || tier > MaxTier ? $"tier must be between 1 and {MaxTier}" : null;
    }

    private static string? ItemProblem(MinionSetupInput setup)
    {
        if ((setup.Upgrades?.Count ?? 0) > MaxUpgrades)
            return $"at most {MaxUpgrades} upgrades";
        foreach (var tag in AllItems(setup))
            if (tag.Length > MaxTag || !TagPattern().IsMatch(tag))
                return $"invalid item tag '{(tag.Length > 16 ? tag[..16] + "..." : tag)}'";
        return null;
    }

    private static IEnumerable<string> AllItems(MinionSetupInput setup)
    {
        if (!string.IsNullOrEmpty(setup.Fuel))
            yield return setup.Fuel;
        if (!string.IsNullOrEmpty(setup.Shipping))
            yield return setup.Shipping;
        foreach (var upgrade in setup.Upgrades ?? [])
            if (!string.IsNullOrEmpty(upgrade))
                yield return upgrade;
    }

    /// <summary>The tier of a validated setup: the tag suffix wins over the field.</summary>
    public static int TierOf(MinionSetupInput setup)
    {
        MinionTagNames.TryParse(setup.GeneratorTag, out _, out var suffix);
        return suffix ?? setup.Tier ?? 1;
    }
}
