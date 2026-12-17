using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerName;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>
/// All functions an execute script can call. Every function calls the existing controller action,
/// so tier checks and limits are exactly the ones of the matching website endpoint.
/// </summary>
public partial class McpCatalog
{
    private readonly Dictionary<string, McpFunction> functions;

    /// <summary>Creates the catalog.</summary>
    public McpCatalog() : this(Market().Concat(Account()).Concat(Filters()).Concat(Writes()).Concat(FilterWrites()))
    {
    }

    /// <summary>Catalog with the given functions, for tests.</summary>
    internal McpCatalog(IEnumerable<McpFunction> functions)
    {
        this.functions = functions.ToDictionary(f => f.Name, StringComparer.Ordinal);
    }

    /// <summary>All functions, in catalog order.</summary>
    public IReadOnlyCollection<McpFunction> All => functions.Values;

    /// <summary>The function with the given name, null if unknown.</summary>
    public McpFunction Get(string name) => functions.TryGetValue(name, out var function) ? function : null;

    private static McpFunction F(string name, string signature, string description, string returns, Func<McpCall, McpArgs, Task<object>> run,
            string access = null, params string[] keywords)
        => new(name, name.StartsWith("me.") ? McpGroups.Account : McpGroups.Market, signature, description, returns, access, run) { Keywords = keywords };

    private static IMemoryCache Cache(McpCall call) => call.Service<IMemoryCache>();

    private static IEnumerable<McpFunction> Market()
    {
        // items and prices
        yield return F("items.search", "items.search(name: string, limit?: number = 5)",
            "Finds item tags for a name or abbreviation. Use it first, the other functions take the tag.",
            "[{ name, id (the tag), type, tier }]",
            async (call, a) => await call.Controller<SearchController>().SearchItem(a.String(0, "name"), a.Int(1, 5, 1, 30)),
            null, "tag", "find", "lookup", "id");
        yield return F("items.details", "items.details(tag: string)",
            "Details of an item: name, category, tier, npc sell price, where it comes from.",
            "{ name, tag, category, tier, npcSellPrice, ... }",
            async (call, a) => await call.Controller<ItemController>().GetItemDetails(a.String(0, "tag")),
            null, "info", "item", "npc");
        yield return F("filters.options", "filters.options(tag?: string = '*')",
            "Filters that can be used for an item (also in prices.*, auctions.active and flip filters), with their type and allowed values.",
            "[{ name, type, options: string[], description }]",
            async (call, a) => await call.Controller<PricesController>().GetFilterOptions(call.Service<FilterPobularityService>(), a.OptionalString(0) ?? "*"),
            null, "filter", "enchant", "reforge", "rarity");
        yield return F("prices.summary", "prices.summary(tag: string, filters?: { [filter]: string })",
            "Sales price summary of the last two days, optionally only for items matching filters like { Rarity: 'EPIC' }.",
            "{ max, min, median, mean, mode, volume }",
            async (call, a) => await call.Controller<PricesController>().GetSumary(a.String(0, "tag"), a.StringMap(1)),
            null, "price", "cost", "worth", "value", "median");
        yield return F("prices.lowestBin", "prices.lowestBin(tag: string, filters?: { [filter]: string })",
            "Cheapest buy-it-now auction right now, and the second cheapest.",
            "{ lowest, uuid, secondLowest }",
            async (call, a) => await call.Controller<PricesController>().GetLowestBin(a.String(0, "tag"), a.StringMap(1)),
            null, "bin", "cheapest", "lbin");
        yield return F("prices.history", "prices.history(tag: string, range: 'day' | 'week' | 'month' | 'year' = 'week', filters?: { [filter]: string })",
            "Price history of an item. 'year' needs Premium, like the price graph on the website.",
            "day/week/month: [{ min, max, avg, volume, time }], year: { samples, recentSamples, ... }",
            async (call, a) =>
            {
                var tag = a.String(0, "tag");
                var filters = a.StringMap(2);
                var prices = call.Controller<PricesController>();
                return (a.OptionalString(1) ?? "week").ToLowerInvariant() switch
                {
                    "day" => await prices.GetDayHistory(tag, filters),
                    "week" => await prices.GetWeekHistory(tag, filters),
                    "month" => await prices.GetMonthHistory(tag, filters),
                    "year" => await prices.GetYearHistory(tag, filters, call.Service<PremiumTierService>(), call.Service<PlayerNameService>(), Cache(call)),
                    var other => throw new CoflnetException("invalid_argument", $"prices.history: range must be day, week, month or year, not {other}")
                };
            }, "year: premium", "graph", "chart", "trend", "past");
        yield return F("prices.analysis", "prices.analysis(tag: string, days?: number = 7, filters?: { [filter]: string })",
            "Volume and how fast an item sells at which price. Up to 7 days free, up to 30 needs Starter Premium, up to 365 Premium.",
            "{ volume clusters, sell speed by price, ... }",
            async (call, a) => await call.Controller<PricesController>().GetAnalysis(a.String(0, "tag"), a.Int(1, 7, 1, 365), a.StringMap(2),
                call.Service<PremiumTierService>(), Cache(call)),
            "over 7 days: starter_premium, over 30: premium", "volume", "sell", "speed", "liquidity");
        yield return F("prices.changes", "prices.changes(tags?: string[])",
            "Recent price changes, for the given tags or all items.",
            "{ [tag]: { change statistics } }",
            async (call, a) => await call.Controller<PricesController>().GetPriceChanges(a.StringList(0), call.Service<Crafts.Client.Api.IDropApi>()),
            null, "rising", "falling", "change", "movers");

        // auction house
        yield return F("auctions.active", "auctions.active(query: { q?, tags?, orderBy?: 'LOWEST_PRICE'|'HIGHEST_PRICE'|'ENDING_SOON'|'NEWEST', page?, pageSize?: number = 50, [filter]: string })",
            "Searches all active auctions. q is free text like 'withered hyperion', tags is a comma separated list, other keys are item filters.",
            "{ auctions: [{ uuid, tag, itemName, startingBid, highestBid, bin, end, ... }], total, suggestions }",
            async (call, a) => await call.Controller<AuctionsController>().GetActiveFiltered(a.StringMap(0), call.CancellationToken),
            null, "ah", "auction", "listing", "buy", "cheap");
        yield return F("auctions.get", "auctions.get(uuid: string)",
            "One auction with item details, bids, seller and buyer.",
            "{ uuid, tag, itemName, startingBid, highestBidAmount, bids, end, bin, nbtData, ... }",
            async (call, a) => await call.Controller<AuctionsController>().getAuctionDetails(a.String(0, "uuid")),
            null, "auction", "details");
        yield return F("auctions.sold", "auctions.sold(tag: string, page?: number = 0, pageSize?: number = 100)",
            "Recently sold auctions of an item (last 7 days).",
            "[{ uuid, buyer, seller, price, end, ... }]",
            async (call, a) => await call.Controller<AuctionsController>().GetHistory(a.String(0, "tag"), a.Int(1, 0, 0, 1000), a.Int(2, 100, 1, 1000)),
            null, "sold", "sales", "recent");
        yield return F("auctions.archive", "auctions.archive(tag: string, from: string, to: string, filters?: { [filter]: string }, page?: number = 0)",
            "Sold auctions in a time range (ISO dates). Premium: last 30 days, Premium+: any time and pages over 10. Takes a few seconds.",
            "{ auctions: [...], ... }",
            async (call, a) =>
            {
                var query = a.StringMap(3);
                query["EndAfter"] = a.Date(1, "from").ToUnixTimeSeconds().ToString();
                query["EndBefore"] = a.Date(2, "to").ToUnixTimeSeconds().ToString();
                query["page"] = a.Int(4, 0, 0, 1000).ToString();
                return await call.Controller<AuctionsController>().GetArchived(a.String(0, "tag"), query, Cache(call));
            }, "premium (30 days), premium_plus (all)", "archive", "old", "history", "past");
        yield return F("auctions.byUid", "auctions.byUid(uid: string)",
            "Every sale of one specific item by its uid (last 12+ characters of the item uuid), to check its history or dupes.",
            "[{ uuid, seller, buyer, price, end }]",
            async (call, a) => await call.Controller<AuctionsController>().GetUidHistory(a.String(0, "uid")),
            null, "dupe", "duped", "uid", "item history");
        yield return F("auctions.lowestBins", "auctions.lowestBins(tag: string, filters?: { [filter]: string }, page?: number = 0)",
            "Cheapest active buy-it-now auctions of an item.",
            "[{ uuid, startingBid, itemName, end, ... }]",
            async (call, a) =>
            {
                var query = a.StringMap(1);
                query["page"] = a.Int(2, 0, 0, 100).ToString();
                return await call.Controller<AuctionsController>().GetLowestBins(a.String(0, "tag"), query);
            }, null, "bin", "cheapest");
        yield return F("auctions.lowSupply", "auctions.lowSupply()",
            "Items with very few listings on the auction house right now.",
            "[{ tag, supply, ... }]",
            async (call, a) => await call.Controller<AuctionsController>().GetLowestBins(),
            null, "rare", "supply", "scarce");

        // bazaar
        yield return F("bazaar.history", "bazaar.history(tag: string, range: 'hour' | 'day' | 'week' | { start: string, end: string } = 'day')",
            "Bazaar buy and sell price history. A custom range of under a day that ended over a year ago needs Premium+.",
            "[{ buy, sell, buyVolume, sellVolume, timestamp }]",
            async (call, a) =>
            {
                var tag = a.String(0, "tag");
                var bazaar = call.Controller<BazaarController>();
                var range = a.Object(1, allowString: true);
                if (range != null)
                    return await bazaar.HistoryGraph(call.Service<PremiumTierService>(), tag, a.DateIn(range, "start"), a.DateIn(range, "end"));
                return (a.OptionalString(1) ?? "day").ToLowerInvariant() switch
                {
                    "hour" => await bazaar.HistoryGraphHour(tag),
                    "day" => await bazaar.HistoryGraphDay(tag),
                    "week" => await bazaar.HistoryGraphWeek(tag),
                    var other => throw new CoflnetException("invalid_argument", $"bazaar.history: range must be hour, day, week or {{ start, end }}, not {other}")
                };
            }, "old short ranges: premium_plus", "bz", "bazaar", "graph");
        yield return F("bazaar.snapshot", "bazaar.snapshot(tag: string, time?: string)",
            "Bazaar order book of an item, now or at an earlier time (ISO date).",
            "{ buyPrice, sellPrice, buyOrders, sellOrders, ... }",
            async (call, a) => await call.Controller<BazaarController>().GetSnapshot(a.String(0, "tag"), a.OptionalDate(1)?.UtcDateTime ?? default),
            null, "order book", "orders", "bz");
        yield return F("bazaar.spreadFlips", "bazaar.spreadFlips()",
            "Bazaar flips: place a buy order, then a sell offer, sorted by profit.",
            "[{ itemTag, itemName, buyPrice, sellPrice, profit, volume, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetBazaarFlipper(),
            null, "bz", "bazaar flip", "spread", "margin");
        yield return F("bazaar.demandFlips", "bazaar.demandFlips()",
            "Bazaar spread flips sorted by demand. Needs Premium.",
            "[{ itemTag, ..., demand }]",
            async (call, a) => await call.Controller<FlipController>().GetDemandBazaarFlps(),
            "premium", "bz", "demand");
        yield return F("bazaar.plan", "bazaar.plan(options?: { budgetCoins?: number, modes?: ('active'|'investing')[], activeHorizonHours?: number, investingHorizonHours?: number })",
            "Personal bazaar order plan for a budget, like the Bazaar Plan page. Free users get a few sample rows, paid tiers the full plan.",
            "{ orders: [...], portfolio, budgetCoins, tier, hiddenCount, warnings }",
            async (call, a) => await call.Controller<FlipController>().PostBazaarPlan(a.Object(0).ToObject<Models.Bazaar.BazaarPlanRequest>(),
                call.Service<BazaarPlanService>()),
            "full plan: paid tier", "bz", "plan", "invest", "budget");

        // flips and money making
        yield return F("crafts.profitable", "crafts.profitable(options?: { mine?: boolean })",
            "Current craft flips: buy the ingredients, craft, sell. With mine: true only recipes the user's active profile has unlocked (needs the account permission).",
            "[{ itemId, itemName, sellPrice, craftCost, volume, median, ingredients: [{ itemId, count, cost }], reqCollection, reqSlayer }]",
            async (call, a) =>
            {
                string player = null, profile = null;
                if (a.Object(0).Value<bool?>("mine") == true)
                {
                    if (!call.Principal.Allows(McpGroups.Account))
                        throw new CoflnetException("permission_missing", "crafts.profitable({ mine: true }) needs the account permission, the user can turn it on in the MCP settings");
                    player = await MinecraftUuid(call);
                    profile = await call.Service<IProfileClient>().GetActiveProfileId(player);
                }
                return await call.Controller<CraftingController>().GetProfitable(player, profile);
            }, null, "craft", "flip", "profit", "money");
        yield return F("crafts.recipe", "crafts.recipe(tag: string)",
            "Crafting recipe of an item (3x3 grid slots A1..C3 with item tag and count).",
            "{ A1, A2, ..., C3 }",
            async (call, a) => await call.Controller<CraftingController>().GetRecipe(a.String(0, "tag")),
            null, "recipe", "ingredients", "craft");
        yield return F("crafts.instructions", "crafts.instructions(tag: string)",
            "Step by step how to craft an item from scratch, with costs of the ingredients.",
            "{ steps, cost, ... }",
            async (call, a) => await call.Controller<CraftingController>().GetInstructions(a.String(0, "tag"), call.Service<Items.Client.Api.IItemsApi>()),
            null, "how to craft", "steps");
        yield return F("flips.npc", "flips.npc()",
            "Buy from the bazaar, sell to an NPC.",
            "[{ itemTag, buyPrice, npcPrice, profit, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetNpcFlips(call.Service<Crafts.Client.Api.INpcApi>()),
            null, "npc");
        yield return F("flips.reverseNpc", "flips.reverseNpc()",
            "Buy from an NPC, sell on the bazaar.",
            "[{ itemTag, npcCost, sellPrice, profit, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetReverseNpcFlips(call.Service<Crafts.Client.Api.INpcApi>()),
            null, "npc", "reverse");
        yield return F("flips.fusion", "flips.fusion()",
            "Shard fusion flips.",
            "[{ output, inputs, profit, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetFusionFlips(),
            null, "shard", "fusion", "fuse");
        yield return F("flips.fusionMultistep", "flips.fusionMultistep()",
            "Shard fusion flips over several steps. Needs Starter Premium (otherwise one placeholder row).",
            "[{ output, inputs, profit, steps, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetMultiStepFusionFlips(Cache(call)),
            "starter_premium", "shard", "fusion");
        yield return F("flips.forge", "flips.forge()",
            "What to put into the forge: profit per item and hour.",
            "[{ craftData, profitPerHour, duration, requiredHotM, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetForgeFlips(call.Service<ForgeFlipService>()),
            null, "forge", "hotm", "mining");
        yield return F("flips.kat", "flips.kat()",
            "Pet upgrades at Kat and their profit.",
            "[{ coreData, upgradeCost, profit, ... }]",
            async (call, a) => await call.Controller<KatController>().GetProfitable(),
            null, "kat", "pet", "upgrade", "rarity");
        yield return F("flips.copper", "flips.copper()",
            "What to buy with garden copper.",
            "[{ itemTag, copperCost, sellPrice, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetCopperFlips(),
            null, "garden", "copper", "sam");
        yield return F("flips.petLeveling", "flips.petLeveling()",
            "Which pet is most profitable to level up and resell.",
            "[{ tag, lowLevelPrice, highLevelPrice, xpNeeded, profit, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetPetLevelingFlips(call.Service<PetLevelingService>()),
            null, "pet", "level", "leveling", "xp", "exp");
        yield return F("flips.attribute", "flips.attribute(sort?: 'profit' | 'price' | 'volume' | 'age' = 'profit')",
            "Attribute craft flips. Needs Premium.",
            "[{ tag, target, startingBid, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetAttributeFlips(a.OptionalString(0) ?? "profit", Cache(call)),
            "premium", "attribute", "kuudra");
        yield return F("flips.mayor", "flips.mayor()",
            "Items expected to change in price with the next mayor. Needs Premium.",
            "[{ itemTag, currentPrice, expectedPrice, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetmayordiffFlips(),
            "premium", "mayor", "election");
        yield return F("flips.unknown", "flips.unknown(end?: string)",
            "Flips other players made that no finder found, before end (ISO date). Needs Premium+.",
            "[{ itemTag, buy, sell, profit, ... }]",
            async (call, a) => await call.Controller<FlipController>().GetUnknownFlips(a.OptionalDate(0)?.UtcDateTime ?? DateTime.UtcNow),
            "premium_plus", "unknown", "missed");
        yield return F("tasks.list", "tasks.list()",
            "Money making methods with estimated profit per hour.",
            "[{ slug, name, profitPerHour, requirements, ... }]",
            async (call, a) => await call.Controller<TasksController>().GetAll(),
            null, "money", "method", "coins per hour", "task", "grind");
        yield return F("tasks.get", "tasks.get(slug: string)",
            "One money making method in detail.",
            "{ slug, name, profitPerHour, steps, ... }",
            async (call, a) => await call.Controller<TasksController>().GetBySlug(a.String(0, "slug")),
            null, "money", "method");
        yield return F("tasks.setups", "tasks.setups(slug: string, details?: boolean = false)",
            "Gear setups for a money making method. details: true needs Premium, the endgame setup Premium+.",
            "{ setups: [...] }",
            async (call, a) =>
            {
                var tasks = call.Controller<TasksController>();
                var setups = call.Service<Tasks.Setups.ITaskSetupsService>();
                return a.Bool(1, false)
                    ? await tasks.GetSetupDetails(a.String(0, "slug"), setups, call.Service<PremiumTierService>())
                    : await tasks.GetSetups(a.String(0, "slug"), setups);
            }, "details: premium, endgame: premium_plus", "setup", "gear");
        yield return F("minions.best", "minions.best(options?: { offlineHours?, budget?, sell?: 'offer'|'instant'|'npc', buy?: 'instant'|'order', objective?: 'coins'|'xp', hopper?: 'none'|'budget'|'enchanted', limit? })",
            "Best minions to place for a budget.",
            "{ minions: [{ tag, profitPerDay, cost, ... }], generatedAt }",
            async (call, a) =>
            {
                var o = a.Object(0);
                return await call.Controller<MinionController>().GetBest(
                    o.Value<double?>("offlineHours") ?? 24, o.Value<double?>("budget"), o.Value<string>("sell") ?? "offer",
                    o.Value<string>("buy") ?? "instant", o.Value<string>("objective") ?? "coins", o.Value<double?>("speedBoost") ?? 0,
                    o.Value<string>("hopper") ?? "none", o.Value<bool?>("compaction") ?? true, o.Value<bool?>("derpy") ?? false,
                    Math.Clamp(o.Value<int?>("limit") ?? 10, 1, 100));
            }, null, "minion", "afk", "passive");
        yield return F("minions.evaluate", "minions.evaluate(request: { setups: [{ id, generatorTag: 'LILY_PAD_GENERATOR_7', fuel?, upgrades?: string[], shipping? }], awayHours?: number })",
            "Profit of the given minion setups.",
            "{ setups: [{ id, profitPerDay, ... }], awayHours }",
            async (call, a) => await call.Controller<MinionController>().Evaluate(a.Object(0).ToObject<MinionSetupRequest>()),
            null, "minion", "setup");
        yield return F("mayor.current", "mayor.current()",
            "Current and recent mayor elections with perks.",
            "[{ year, winner: { name, perks }, candidates }]",
            async (call, a) => await call.Controller<MayorController>().GetMultiple(DateTime.UtcNow.AddDays(-10)),
            null, "mayor", "election", "perks");
        yield return F("mayor.year", "mayor.year(year: number)",
            "Mayor election of one SkyBlock year.",
            "{ year, winner, candidates }",
            async (call, a) => await call.Controller<MayorController>().GetYear(a.Int(0, 0, 0, 10_000)),
            null, "mayor", "election");
        yield return F("leaderboard.profit", "leaderboard.profit(weekOffset?: number = 0)",
            "Top flippers by profit. weekOffset 0 is this week, 1 last week. Needs Premium+, except weekOffset -1 (places 100-150 of last week).",
            "[{ playerUuid, playerName, score, timeStamp }]",
            async (call, a) => await call.Controller<LeaderboardController>().GetProfitLeaderboard(a.Int(0, 0, -1, 52)),
            "premium_plus", "top", "best", "flippers", "ranking");

        // players
        yield return F("players.search", "players.search(name: string)",
            "Finds players by name.",
            "[{ name, uuid }]",
            async (call, a) => await call.Controller<SearchController>().PlayerSearch(a.String(0, "name")),
            null, "player", "uuid", "name");
        yield return F("players.auctions", "players.auctions(uuid: string, page?: number = 0, filters?: { [filter]: string })",
            "Auctions a player created, newest first, 10 per page.",
            "[{ uuid, tag, itemName, highestBid, end, bin }]",
            async (call, a) => await call.Controller<PlayerController>().GetPlayerAuctions(Uuid(a), a.Int(1, 0, 0, 1000), a.StringMap(2)),
            null, "seller", "selling");
        yield return F("players.bids", "players.bids(uuid: string, page?: number = 0, filters?: { [filter]: string })",
            "Auctions a player bid on, newest first, 10 per page.",
            "[{ auctionId, itemName, highestOwnBid, highestBid, end }]",
            async (call, a) => await call.Controller<PlayerController>().GetPlayerBids(Uuid(a), a.Int(1, 0, 0, 1000), a.StringMap(2)),
            null, "bids", "buying");
        yield return F("players.flipStats", "players.flipStats(uuid: string, from?: string, to?: string)",
            "Auction flips of a player with profit. More than the last 7 days needs Premium.",
            "{ totalProfit, flips: [{ itemName, pricePaid, soldFor, profit, ... }] }",
            async (call, a) => await call.Controller<FlipController>().GetStats(Uuid(a), a.OptionalDate(1)?.UtcDateTime ?? default, a.OptionalDate(2)?.UtcDateTime ?? default),
            "over 7 days: premium", "flips", "profit", "stats");
    }

    private static IEnumerable<McpFunction> Account()
    {
        yield return F("me.account", "me.account()",
            "The connected user: tier and the verified minecraft account.",
            "{ userId, tier, minecraftUuid, minecraftName }",
            async (call, a) =>
            {
                string uuid = null, name = null;
                try
                {
                    uuid = await MinecraftUuid(call);
                    name = await call.Service<IVerifiedAccountResolver>().GetName(uuid);
                }
                catch (CoflnetException e) when (e.Slug == "no_verified_account") { }
                return new { userId = call.Principal.User.Id, tier = call.Principal.Tier, minecraftUuid = uuid, minecraftName = name };
            }, null, "me", "account", "tier", "premium");
        yield return F("me.inventory", "me.inventory()",
            "Last known inventory or chest of the user, as seen by the mod.",
            "[{ itemName, tag, count, enchantments, ... }]",
            async (call, a) => await call.Controller<TradeController>().GetInventory(),
            null, "inventory", "items", "chest", "sell");
        yield return F("me.bazaarOrders", "me.bazaarOrders()",
            "The user's open bazaar orders with filled amounts.",
            "[{ itemTag, amount, filled, price, isSell, ... }]",
            async (call, a) =>
            {
                var name = await call.Service<IVerifiedAccountResolver>().GetName(await MinecraftUuid(call));
                return await call.Service<BazaarUserOrders>().Get(call.Principal.User.Id.ToString(), name);
            }, null, "bz", "orders", "outbid");
        yield return F("me.bazaarFlips", "me.bazaarFlips()",
            "Bazaar flips the user completed while using the mod.",
            "[{ itemTag, buyPrice, sellPrice, profit, ... }]",
            async (call, a) =>
            {
                var uuid = await MinecraftUuid(call);
                return await call.Service<PlayerState.Client.Api.IBazaarProfitApi>().BazaarProfitFlipsPlayerUuidGetAsync(Guid.Parse(uuid));
            }, null, "bz", "profit");
        yield return F("me.playerState", "me.playerState()",
            "Extracted game state of the user: heart of the mountain, booster cookie expiry, attribute levels and more.",
            "{ ... }",
            async (call, a) =>
            {
                var uuid = await MinecraftUuid(call);
                return (await call.Service<PlayerState.Client.Api.IPlayerStateApi>().PlayerStatePlayerIdGetAsync(uuid))?.ExtractedInfo;
            }, null, "hotm", "cookie", "state", "progress");
        yield return F("me.flips", "me.flips(from?: string, to?: string)",
            "The user's own auction flips with profit. More than the last 7 days needs Premium.",
            "{ totalProfit, flips: [{ itemName, pricePaid, soldFor, profit, ... }] }",
            async (call, a) =>
            {
                var uuid = await MinecraftUuid(call);
                return await call.Controller<FlipController>().GetStats(uuid, a.OptionalDate(0)?.UtcDateTime ?? default, a.OptionalDate(1)?.UtcDateTime ?? default);
            }, "over 7 days: premium", "profit", "loss", "flips", "my");
        yield return F("me.notifications", "me.notifications()",
            "The user's notifiers (listeners: what is watched), the channels they are sent to (targets) and which notifier goes to which channel (subscriptions).",
            "{ listeners: [{ id, topicId, price, type, filter }], targets: [{ id, name, type, ... }], subscriptions: [...] }",
            async (call, a) =>
            {
                var notifications = call.Controller<NotificationController>();
                return new
                {
                    listeners = await notifications.ListListeners(),
                    targets = await notifications.GetNotifications(),
                    subscriptions = await notifications.GetSubscriptions()
                };
            }, null, "alert", "notify", "subscription", "notifier");
        yield return F("me.goals", "me.goals()",
            "The user's craft and forge goals shown by the mod, with progress.",
            "{ focusId, goals: [{ id, title, rootItemTag, done, total }] }",
            async (call, a) => await call.Controller<ModBridgeController>().GetGoals(),
            null, "goal", "progress", "track");
    }

    private static Task<string> MinecraftUuid(McpCall call) => call.Service<IVerifiedAccountResolver>().GetVerifiedUuid(call.Principal.User);

    private static string Uuid(McpArgs a) => a.String(0, "uuid").Replace("-", "");
}
