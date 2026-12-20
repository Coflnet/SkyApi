#nullable enable
using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Maps the item tag of a placed minion ("LILY_PAD_GENERATOR_7") to the name used in minion_data.json ("Lily Pad Minion").
/// </summary>
public static partial class MinionTagNames
{
    public const string GeneratorMarker = "_GENERATOR";
    /// <summary>Longer tags are never matched against the pattern.</summary>
    public const int MaxTag = 64;

    /// <summary>Tag types whose name in the data differs from the title cased tag. UNVERIFIED against the live item tags.</summary>
    private static readonly System.Collections.Generic.Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CAVESPIDER"] = "Cave Spider", ["ENDER_STONE"] = "End Stone", ["NETHER_WARTS"] = "Nether Wart", ["COCOA"] = "Cocoa Beans",
    };

    [GeneratedRegex(@"^(?<type>[A-Z0-9_]+?)_GENERATOR(?:_(?<tier>\d{1,2}))?$", RegexOptions.IgnoreCase)]
    private static partial Regex TagPattern();

    /// <summary>The type and tier of a generator tag; the tier is null for a tag without suffix.</summary>
    public static bool TryParse(string? tag, out string type, out int? tier)
    {
        type = "";
        tier = null;
        var match = tag == null || tag.Length > MaxTag ? null : TagPattern().Match(tag.Trim());
        if (match == null || !match.Success)
            return false;
        type = match.Groups["type"].Value.ToUpperInvariant();
        if (type == "FISHING")
            type = "COD";
        if (match.Groups["tier"].Success)
            tier = int.Parse(match.Groups["tier"].Value, CultureInfo.InvariantCulture); // at most two digits
        return true;
    }

    /// <summary>"LILY_PAD" gives "Lily Pad Minion".</summary>
    public static string DataName(string type)
    {
        if (Aliases.TryGetValue(type, out var alias))
            return alias + " Minion";
        var words = type.ToLowerInvariant().Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', Array.ConvertAll(words, w => char.ToUpperInvariant(w[0]) + w[1..])) + " Minion";
    }
}
