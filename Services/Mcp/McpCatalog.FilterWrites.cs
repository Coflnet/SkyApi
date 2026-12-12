using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>
/// Changes to the flip filter: preview, apply and undo. Only filter settings can be changed, never mod, display or
/// privacy settings, and never blockExport. For a bought config (blockExport) removed entries are only named by index.
/// The settings are saved like the mod saves them, the mod then shows "AI assistant updated" in chat.
/// Limitation: a mod session that saves its settings at the same moment can overwrite the change.
/// </summary>
public partial class McpCatalog
{
    /// <summary>What the mod shows in chat when the MCP changed the filter.</summary>
    internal const string ChangedBy = "AI assistant";
    private static readonly TimeSpan UndoLifetime = TimeSpan.FromDays(7);
    private static readonly SettingsUpdater Updater = new();

    /// <summary>Settings the AI may change, by their /cofl set name. Everything else (mod, show, privacy, blockExport ...) is refused.</summary>
    internal static readonly IReadOnlySet<string> ChangeableSettings = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "minProfit", "minProfitPercent", "minVolume", "maxCost", "onlyBin", "lbin", "whitelistAftermain", "blockHighCompetition"
    };

    private const string ChangesSignature =
        "changes: { set?: { minProfit?, minProfitPercent?, minVolume?, maxCost?, onlyBin?, lbin?, whitelistAftermain?, blockHighCompetition? }, "
        + "blacklistAdd?: [{ tag?, displayName?, filter?: { [name]: string }, tags? }], blacklistRemove?: number[], "
        + "whitelistAdd?: [...], whitelistRemove?: number[] }";

    private static IEnumerable<McpFunction> FilterWrites()
    {
        yield return Write(McpGroups.Filter, "filters.preview", $"filters.preview({ChangesSignature})",
            "Checks a change of the flip filter without saving it and lists what would change. List indexes are from filters.get or filters.explain. "
            + "It does not replay past flips, filters.explain shows why a single flip was blocked.",
            "{ protected, changes: [...], blacklistCount, whitelistCount }",
            async (call, a) => (await Change(call, a.Object(0))).result,
            "filter", "change", "min profit", "blacklist", "whitelist", "preview");
        yield return Write(McpGroups.Filter, "filters.apply", $"filters.apply({ChangesSignature})",
            "Saves a change of the flip filter, the mod applies it within seconds and says so in chat. filters.undo() reverts the last applied change. "
            + "Preview first and tell the user what will change.",
            "{ changeId, protected, changes: [...], blacklistCount, whitelistCount }",
            async (call, a) =>
            {
                var (before, after, result) = await Change(call, a.Object(0));
                var changeId = Guid.NewGuid().ToString("N")[..10];
                after.LastChanged = ChangedBy;
                after.Changer = "mcp";
                await call.Service<SettingsService>().UpdateSetting(UserId(call), "flipSettings", after);
                // the old filter stays on the server, a bought config must never be returned
                await call.Service<IMcpKeyValueStore>().Set(UndoKey(call), JsonConvert.SerializeObject(new UndoState(changeId, Fingerprint(after), before)), UndoLifetime);
                result.AddFirst(new JProperty("changeId", changeId));
                return result;
            }, "filter", "change", "save", "set", "blacklist", "whitelist");
        yield return Write(McpGroups.Filter, "filters.undo", "filters.undo()",
            "Reverts the last change filters.apply made, within 7 days and only if the filter was not changed since in another way.",
            "{ undone: changeId }",
            async (call, a) =>
            {
                var values = call.Service<IMcpKeyValueStore>();
                var stored = await values.Get(UndoKey(call))
                    ?? throw new CoflnetException("nothing_to_undo", "There is no change of the AI to undo, only the last one within 7 days can be undone");
                var undo = JsonConvert.DeserializeObject<UndoState>(stored);
                var current = await LoadSettings(call);
                if (Fingerprint(current) != undo.AfterFingerprint)
                    throw new CoflnetException("changed_since", "The filter was changed since the AI's change, undoing it would also revert that. The user can change it back in game");
                if (await values.Take(UndoKey(call)) == null)
                    throw new CoflnetException("nothing_to_undo", "The change was already undone");
                undo.Before.LastChanged = ChangedBy;
                undo.Before.Changer = "mcp";
                await call.Service<SettingsService>().UpdateSetting(UserId(call), "flipSettings", undo.Before);
                return new { undone = undo.ChangeId };
            }, "filter", "undo", "revert", "restore");
    }

    /// <summary>The previous filter and how the filter looked right after the change.</summary>
    internal record UndoState(string ChangeId, string AfterFingerprint, FlipSettings Before);

    private static string UndoKey(McpCall call) => $"mcp:filter:undo:{call.Principal.User.Id}";

    private static async Task<(FlipSettings before, FlipSettings after, JObject result)> Change(McpCall call, JObject changes)
    {
        var before = await LoadSettings(call);
        // a copy through json, so the loaded settings stay untouched for the undo
        var after = JsonConvert.DeserializeObject<FlipSettings>(JsonConvert.SerializeObject(before));
        return (before, after, ApplyChanges(after, changes));
    }

    /// <summary>Applies the changes to the settings and describes them, throws if any part is invalid.</summary>
    internal static JObject ApplyChanges(FlipSettings settings, JObject changes)
    {
        // the top level "filters" of the settings are stored but not used for matching, so they are left out
        var known = new HashSet<string> { "set", "blacklistAdd", "blacklistRemove", "whitelistAdd", "whitelistRemove" };
        var unknown = changes.Properties().Select(p => p.Name).Where(n => !known.Contains(n)).ToList();
        if (unknown.Count > 0)
            throw new CoflnetException("invalid_argument", $"Unknown change {string.Join(", ", unknown)}, use {string.Join(", ", known)}");
        var described = new JArray();

        foreach (var property in (changes["set"] as JObject)?.Properties() ?? [])
        {
            if (!ChangeableSettings.Contains(property.Name))
                throw new CoflnetException("setting_not_changeable",
                    $"{property.Name} can't be changed by the AI, only {string.Join(", ", ChangeableSettings)} and list entries. The user can change it in game with /cofl set");
            var from = Describe(settings)[ToDescribedName(property.Name)];
            var value = property.Value.Type == JTokenType.String ? property.Value.Value<string>() : property.Value.ToString(Formatting.None);
            var to = Updater.Update(settings, property.Name, value);
            described.Add(new JObject { ["set"] = property.Name, ["from"] = from, ["to"] = JToken.FromObject(to) });
        }

        settings.BlackList = ChangeList(settings.BlackList, "blacklist", changes, settings.BlockExport, described);
        settings.WhiteList = ChangeList(settings.WhiteList, "whitelist", changes, settings.BlockExport, described);
        if (described.Count == 0)
            throw new CoflnetException("invalid_argument", "The change is empty, see the signature for what can be changed");

        return new JObject
        {
            ["protected"] = settings.BlockExport,
            ["changes"] = described,
            ["blacklistCount"] = settings.BlackList?.Count ?? 0,
            ["whitelistCount"] = settings.WhiteList?.Count ?? 0,
        };
    }

    private static List<ListEntry> ChangeList(List<ListEntry> list, string name, JObject changes, bool isProtected, JArray described)
    {
        var result = new List<ListEntry>(list ?? new());
        var remove = (changes[name + "Remove"] as JArray)?.Select(t => t.Type == JTokenType.Integer ? t.Value<int>()
                : throw new CoflnetException("invalid_argument", $"{name}Remove takes indexes from filters.get or filters.explain")).Distinct().OrderByDescending(i => i).ToList() ?? new();
        foreach (var index in remove)
        {
            if (index < 0 || index >= result.Count)
                throw new CoflnetException("invalid_argument", $"The {name} has no entry {index}, it has {result.Count} entries");
            // entries of a bought config are named only by index, like everywhere else
            described.Add(isProtected
                ? new JObject { ["remove"] = name, ["index"] = index }
                : new JObject { ["remove"] = name, ["index"] = index, ["entry"] = JObject.FromObject(result[index]) });
            result.RemoveAt(index);
        }
        foreach (var token in changes[name + "Add"] as JArray ?? [])
        {
            if (token is not JObject json)
                throw new CoflnetException("invalid_argument", $"{name}Add takes entries like {{ tag: 'HYPERION', filter: {{ Rarity: 'LEGENDARY' }} }}");
            var entry = json.ToObject<ListEntry>();
            if (string.IsNullOrEmpty(entry.ItemTag) && (entry.filter == null || entry.filter.Count == 0) && (entry.Tags == null || entry.Tags.Count == 0))
                throw new CoflnetException("invalid_argument", $"A {name} entry needs a tag, a filter or tags, an empty one would match every flip");
            try
            {
                // compiling catches unknown filters and bad values before the mod would fail on them
                entry.GetExpression(new McpPlayerInfo { SessionTier = AccountTier.PREMIUM_PLUS });
            }
            catch (Exception e) when (e is not CoflnetException)
            {
                throw new CoflnetException("invalid_filter", $"The {name} entry {json.ToString(Formatting.None)} is invalid: {e.Message}");
            }
            catch (CoflnetException e)
            {
                throw new CoflnetException("invalid_filter", $"The {name} entry {json.ToString(Formatting.None)} is invalid: {e.Message}");
            }
            result.Add(entry);
            described.Add(new JObject { ["add"] = name, ["index"] = result.Count - 1, ["entry"] = JObject.FromObject(entry) });
        }
        return result;
    }

    /// <summary>
    /// All saved settings except who changed them last. Undo restores all of them, so any other change since
    /// (a mod or display setting too) has to stop it.
    /// </summary>
    internal static string Fingerprint(FlipSettings settings)
    {
        var json = JObject.FromObject(settings);
        json.Remove("lastChange");
        json.Remove("changer");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToString(Formatting.None))));
    }

    private static string ToDescribedName(string setting) => setting.ToLowerInvariant() switch
    {
        "blockhighcompetition" => "blockHighCompetition",
        "whitelistaftermain" => "whitelistAftermain",
        "minprofitpercent" => "minProfitPercent",
        "minprofit" => "minProfit",
        "minvolume" => "minVolume",
        "maxcost" => "maxCost",
        "onlybin" => "onlyBin",
        _ => setting.ToLowerInvariant()
    };
}
