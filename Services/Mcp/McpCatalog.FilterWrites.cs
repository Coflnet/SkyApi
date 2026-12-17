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
/// Preview, apply and undo of flip filter changes. Removed entries of a bought config (blockExport) are only named by index.
/// Limitation: a mod session that saves its settings at the same moment can overwrite the change.
/// </summary>
public partial class McpCatalog
{
    /// <summary>What the mod shows in chat when the MCP changed the filter.</summary>
    internal const string ChangedBy = "AI assistant";
    private static readonly SettingsUpdater Updater = new();

    /// <summary>Settings the AI may change, by their /cofl set name. Everything else (mod, show, privacy, blockExport ...) is refused.</summary>
    internal static readonly IReadOnlySet<string> ChangeableSettings = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "minProfit", "minProfitPercent", "minVolume", "maxCost", "onlyBin", "lbin", "whitelistAftermain", "blockHighCompetition"
    };

    private record FilterChange(JObject Set, List<ListEntry> BlacklistAdd, List<int> BlacklistRemove, List<ListEntry> WhitelistAdd, List<int> WhitelistRemove);

    /// <summary>The filter before a change and the fingerprint of the one after it.</summary>
    private record FilterUndo(FlipSettings Before, string After);

    private static IEnumerable<McpFunction> FilterWrites()
    {
        var change = $"{{ set?: {{ {string.Join("?, ", ChangeableSettings)}? }}, blacklistAdd?: [{{ tag?, displayName?, filter?: {{ [name]: string }}, tags? }}], "
            + "blacklistRemove?: number[], whitelistAdd?: [...], whitelistRemove?: number[] }";
        const string returns = "{ protected, changes: [...], blacklistCount, whitelistCount }";
        yield return Write(McpGroups.Filter, "filters.preview", $"filters.preview({change})",
            "Checks a change of the flip filter without saving it and lists what would change. List indexes are from filters.get or filters.explain.",
            returns, async (call, a) => ApplyChanges(await LoadSettings(call), a.Object(0)), "filter", "change", "min profit", "blacklist", "whitelist");
        yield return Write(McpGroups.Filter, "filters.apply", $"filters.apply({change})",
            "Saves a change of the flip filter, filters.undo() reverts the last one. Preview first and tell the user what will change.",
            returns, async (call, a) =>
            {
                var settings = await LoadSettings(call);
                var before = JObject.FromObject(settings).ToObject<FlipSettings>();
                var result = ApplyChanges(settings, a.Object(0));
                await SaveFilter(call, settings);
                await call.Service<IMcpKeyValueStore>().Set(UndoKey(call), JsonConvert.SerializeObject(new FilterUndo(before, Fingerprint(settings))), TimeSpan.FromDays(7));
                return result;
            }, "filter", "change", "save", "set", "blacklist", "whitelist");
        yield return Write(McpGroups.Filter, "filters.undo", "filters.undo()",
            "Reverts the last filters.apply, within 7 days and only if the filter was not changed since.", "null",
            async (call, a) =>
            {
                var undo = JsonConvert.DeserializeObject<FilterUndo>(await call.Service<IMcpKeyValueStore>().Get(UndoKey(call))
                    ?? throw new CoflnetException("nothing_to_undo", "The AI made no change in the last 7 days"));
                if (Fingerprint(await LoadSettings(call)) != undo.After)
                    throw new CoflnetException("changed_since", "The change was already undone or the filter was changed since, undoing would revert that too");
                await SaveFilter(call, undo.Before);
                return null;
            }, "filter", "undo", "revert", "restore");
    }

    private static string UndoKey(McpCall call) => $"mcp:filter:undo:{UserId(call)}";

    private static Task SaveFilter(McpCall call, FlipSettings settings)
    {
        settings.LastChanged = ChangedBy;
        settings.Changer = "mcp";
        return call.Service<SettingsService>().UpdateSetting(UserId(call), "flipSettings", settings);
    }

    /// <summary>Applies the changes to the settings and describes them, throws if any part is invalid.</summary>
    internal static JObject ApplyChanges(FlipSettings settings, JObject json)
    {
        var change = McpArgs.To<FilterChange>(json);
        var changes = new JArray();
        foreach (var (name, value) in change.Set ?? new())
        {
            if (!ChangeableSettings.Contains(name))
                throw new CoflnetException("setting_not_changeable", $"The AI can only change {string.Join(", ", ChangeableSettings)} and list entries");
            var from = Describe(settings).GetValue(name, StringComparison.OrdinalIgnoreCase);
            changes.Add(new JObject { ["set"] = name, ["from"] = from, ["to"] = JToken.FromObject(Updater.Update(settings, name, (string)value)) });
        }
        settings.BlackList = ChangeList("blacklist", settings.BlackList, change.BlacklistAdd, change.BlacklistRemove);
        settings.WhiteList = ChangeList("whitelist", settings.WhiteList, change.WhitelistAdd, change.WhitelistRemove);
        if (changes.Count == 0)
            throw new CoflnetException("invalid_argument", "The change is empty");
        return new JObject
        {
            ["protected"] = settings.BlockExport,
            ["changes"] = changes,
            ["blacklistCount"] = settings.BlackList.Count,
            ["whitelistCount"] = settings.WhiteList.Count,
        };

        List<ListEntry> ChangeList(string name, List<ListEntry> list, List<ListEntry> add, List<int> remove)
        {
            list = [.. list ?? []];
            foreach (var index in (remove ?? []).Distinct().OrderDescending())
            {
                var entry = list.ElementAtOrDefault(index) ?? throw new CoflnetException("invalid_argument", $"The {name} has no entry {index}");
                changes.Add(new JObject { ["remove"] = name, ["index"] = index, ["entry"] = settings.BlockExport ? null : JObject.FromObject(entry) });
                list.RemoveAt(index);
            }
            foreach (var entry in add ?? [])
            {
                if (string.IsNullOrEmpty(entry?.ItemTag) && !(entry?.filter?.Count > 0) && !(entry?.Tags?.Count > 0))
                    throw new CoflnetException("invalid_argument", $"A {name} entry needs a tag, a filter or tags, an empty one would match every flip");
                try
                {
                    entry.GetExpression(new McpPlayerInfo { SessionTier = AccountTier.PREMIUM_PLUS });
                }
                catch (Exception e)
                {
                    throw new CoflnetException("invalid_filter", $"The {name} entry {JsonConvert.SerializeObject(entry)} is invalid: {e.Message}");
                }
                changes.Add(new JObject { ["add"] = name, ["index"] = list.Count, ["entry"] = JObject.FromObject(entry) });
                list.Add(entry);
            }
            return list;
        }
    }

    /// <summary>Hash of all settings except who changed them last. Undo restores everything, so any other change since has to stop it.</summary>
    internal static string Fingerprint(FlipSettings settings)
    {
        var json = JObject.FromObject(settings);
        json.Remove("lastChange");
        json.Remove("changer");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json.ToString(Formatting.None))));
    }
}
