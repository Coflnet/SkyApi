using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Client.Api;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>
/// Read functions for the user's flip filter. A bought config (blockExport) is never returned as a whole:
/// filters.get only gives the main settings and list sizes, filters.explain reveals at most one list entry per execute call.
/// </summary>
public partial class McpCatalog
{
    private const string BlockedNeedsPlus = "Blocked flips are only recorded for Premium+ sessions and kept for 7 days";

    private static McpFunction Filter(string name, string signature, string description, string returns,
            Func<McpCall, McpArgs, Task<object>> run, string access, params string[] keywords)
        => new(name, McpGroups.Account, signature, description, returns, access, run) { Keywords = keywords };

    private static IEnumerable<McpFunction> Filters()
    {
        yield return Filter("filters.get", "filters.get()",
            "The user's flip filter: main settings, blacklist and whitelist. For a bought config (protected: true) only the main settings and list sizes, use filters.explain to see the entry that blocked a flip.",
            "{ protected, minProfit, minProfitPercent, minVolume, maxCost, finders, onlyBin, ..., blacklistCount, whitelistCount, blacklist?: [{ index, tag, displayName, filter, tags, disabled }], whitelist?: [...], filters? }",
            async (call, a) => Describe(await LoadSettings(call)),
            null, "filter", "settings", "blacklist", "whitelist", "config", "min profit");
        yield return Filter("filters.blockedSummary", "filters.blockedSummary()",
            "Flips the user's filter blocked in the last 7 days, grouped by reason and sorted by the profit they would have made. Needs Premium+.",
            "[{ reasonGroup, count, estimatedProfitSum, maxEstimatedProfit, exampleAuctionUuids, byFinder, reasons }]",
            async (call, a) =>
            {
                RequirePremiumPlus(call);
                var response = await call.Service<IFlipApi>().FlipBlockedSummaryUserIdGetAsync(UserId(call), 20000, call.CancellationToken);
                return Raw(response.IsOk, response.RawContent);
            }, "premium_plus", "blocked", "missed", "lost profit", "why", "filter");
        yield return Filter("filters.blocked", "filters.blocked(limit?: number = 200)",
            "Single flips the filter blocked in the last 7 days, newest first, with the reason. Needs Premium+.",
            "[{ auctionUuid, finder, blockedAt, reason, targetPrice, startingBid }]",
            async (call, a) =>
            {
                RequirePremiumPlus(call);
                var response = await call.Service<IFlipApi>().FlipBlockedUserUserIdGetAsync(UserId(call), a.Int(0, 200, 1, 2000), call.CancellationToken);
                return Raw(response.IsOk, response.RawContent);
            }, "premium_plus", "blocked", "missed", "why");
        yield return Filter("filters.explain", "filters.explain(auctionUuid: string)",
            "Why the filter blocked one flip: replays the current settings and names the blacklist entry that matched. For a bought config only one entry per execute call is shown. Needs Premium+.",
            "{ matches, reason, estimatedProfit, targetPrice, startingBid, finder, list?, index?, entry?, warnings }",
            async (call, a) =>
            {
                RequirePremiumPlus(call);
                return await Explain(call, a.String(0, "auctionUuid"));
            }, "premium_plus", "blocked", "why", "explain", "entry", "blacklist");
    }

    private static string UserId(McpCall call) => call.Principal.User.Id.ToString();

    private static void RequirePremiumPlus(McpCall call)
    {
        if (call.Principal.Tier != "premium_plus")
            throw new CoflnetException("no_premium_plus", BlockedNeedsPlus + ", the user can upgrade on sky.coflnet.com/premium");
    }

    private static JToken Raw(bool ok, string content)
    {
        if (!ok)
            throw new CoflnetException("unavailable", "The flip service did not answer, try again later");
        return string.IsNullOrEmpty(content) ? JValue.CreateNull() : JToken.Parse(content);
    }

    private static async Task<FlipSettings> LoadSettings(McpCall call)
    {
        var settings = await call.Service<SettingsService>().GetCurrentValue<FlipSettings>(UserId(call), "flipSettings", () => null);
        return settings ?? throw new CoflnetException("no_settings", "The user has no flip filter yet, it is created when they start flipping with the mod");
    }

    /// <summary>The filter as the script sees it, without the lists of a bought config.</summary>
    internal static JObject Describe(FlipSettings settings)
    {
        var result = new JObject
        {
            ["protected"] = settings.BlockExport,
            ["minProfit"] = settings.MinProfit,
            ["minProfitPercent"] = settings.MinProfitPercent,
            ["minVolume"] = settings.MinVolume,
            ["maxCost"] = settings.MaxCost,
            ["finders"] = settings.AllowedFinders.ToString(),
            ["onlyBin"] = settings.OnlyBin,
            ["lbin"] = settings.BasedOnLBin,
            ["whitelistAftermain"] = settings.WhitelistAfterMain,
            ["blockHighCompetition"] = settings.BlockHighCompetitionFlips,
            ["fastMode"] = settings.FastMode,
            ["basedConfig"] = settings.BasedConfig,
            ["blacklistCount"] = settings.BlackList?.Count ?? 0,
            ["whitelistCount"] = settings.WhiteList?.Count ?? 0,
            ["forcedBlacklistCount"] = settings.GetForceBlacklist()?.Count ?? 0,
        };
        if (settings.BlockExport)
        {
            result["note"] = "This filter contains a bought config, its lists can't be read. filters.explain(auctionUuid) shows the entry that blocked a flip, one per execute call.";
            return result;
        }
        result["filters"] = JObject.FromObject(settings.Filters ?? new());
        result["blacklist"] = Entries(settings.BlackList);
        result["whitelist"] = Entries(settings.WhiteList);
        return result;
    }

    private static JArray Entries(List<ListEntry> list)
        => new((list ?? new()).Select((entry, index) => Entry(entry, index)));

    private static JObject Entry(ListEntry entry, int index)
    {
        var json = JObject.FromObject(entry);
        json.AddFirst(new JProperty("index", index));
        return json;
    }

    private static async Task<JObject> Explain(McpCall call, string auctionUuid)
    {
        if (!Guid.TryParse(auctionUuid, out _))
            throw new CoflnetException("invalid_argument", "filters.explain: auctionUuid must be an auction uuid, e.g. from filters.blocked");
        var flipApi = call.Service<IFlipApi>();
        var replay = await flipApi.FlipWouldmatchGetAsync(UserId(call), auctionUuid, default, call.CancellationToken);
        if (replay.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new CoflnetException("not_found", "No auction with this uuid was found");
        var result = (JObject)Raw(replay.IsOk, replay.RawContent);
        // the summary repeats filters.get, recorded reasons are already in filters.blocked
        result.Remove("settingsSummary");
        result.Remove("userId");
        var warnings = result["warnings"] as JArray ?? new JArray();
        result["warnings"] = warnings;

        var reason = result.Value<string>("reason") ?? "";
        var recorded = (result["recordedBlockedReasons"] as JArray)?.Select(r => r.Value<string>("reason")).FirstOrDefault(r => !string.IsNullOrEmpty(r));
        var listReason = ListOf(reason) != null ? reason : recorded;
        if (ListOf(listReason ?? "") == null)
            return result; // blocked by a main setting like min profit, the reason says which

        var settings = await LoadSettings(call);
        var (listName, candidates) = ListOf(listReason)(settings);
        var auction = await call.Controller<AuctionsController>().getAuctionDetails(auctionUuid);
        if (auction == null)
        {
            warnings.Add("the auction could not be loaded, the matching entry is unknown");
            return result;
        }
        auction.NBTLookup ??= call.Service<NBT>().CreateLookup(auction);
        var flip = FlipperService.LowPriceToFlip(new LowPricedAuction
        {
            Auction = auction,
            Finder = Enum.TryParse<LowPricedAuction.FinderType>(result.Value<string>("finder"), true, out var finder) ? finder : LowPricedAuction.FinderType.SNIPER_MEDIAN,
            TargetPrice = result.Value<long?>("targetPrice") ?? 0,
            DailyVolume = result.Value<float?>("volume") ?? 0,
            AdditionalProps = new()
        });
        var player = new McpPlayerInfo { SessionTier = AccountTier.PREMIUM_PLUS };
        var matched = candidates.Where(entry => SafeMatch(entry, flip, player)).ToList();
        result["list"] = listName;
        if (matched.Count == 0)
        {
            warnings.Add("no single entry matched when replayed now, the item or its price may have changed since");
            return result;
        }
        var full = listName == "whitelist" ? settings.WhiteList : settings.BlackList;
        var first = matched[0];
        result["index"] = full.IndexOf(first);
        result["otherMatchingEntries"] = matched.Count - 1;
        if (settings.BlockExport && !call.TryRevealProtectedEntry())
        {
            result["entry"] = null;
            warnings.Add("this filter contains a bought config, only one of its entries is shown per execute call, run another execute to see this one");
            return result;
        }
        result["entry"] = Entry(first, full.IndexOf(first));
        return result;
    }

    /// <summary>Which list a reason refers to, null if the reason is a main setting.</summary>
    private static Func<FlipSettings, (string, List<ListEntry>)> ListOf(string reason)
    {
        if (reason.StartsWith("forced blacklist"))
            return s => ("blacklist", s.GetForceBlacklist() ?? new());
        if (reason.StartsWith("blacklist"))
            return s => ("blacklist", (s.BlackList ?? new()).Except(s.GetForceBlacklist() ?? new()).ToList());
        if (reason.StartsWith("whitelist"))
            return s => ("whitelist", s.WhiteList ?? new());
        return null;
    }

    private static bool SafeMatch(ListEntry entry, FlipInstance flip, IPlayerInfo player)
    {
        try
        {
            return entry.MatchesSettings(flip, player);
        }
        catch (Exception)
        {
            // an entry with an invalid filter never matches in the mod either
            return false;
        }
    }

    /// <summary>Player state for replaying filters, purse and slots are unknown like in the mod's dry run.</summary>
    private class McpPlayerInfo : IPlayerInfo
    {
        public long Purse { get; set; } = -1;
        public long AhSlotsOpen { get; set; } = -1;
        public AccountTier SessionTier { get; set; }
        public string McName { get; set; }
        public string McUuid { get; set; }
    }
}
