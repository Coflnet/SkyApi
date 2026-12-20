using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Caching.Memory;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Filter;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Coflnet.Sky.Api.Models;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.Api.Models.Mod;
using Prometheus;
using Coflnet.Sky.Api.Models.Netowrth;
using System.Text.RegularExpressions;
using Coflnet.Core;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.PlayerName;
using Microsoft.AspNetCore.Authorization;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Crafts.Client.Api;

namespace Coflnet.Sky.Api.Controller;
/// <summary>
/// Endpoints for retrieving prices
/// </summary>
[ApiController]
[Route("api")]
[ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false)]
public class PricesController : ControllerBase
{
    private PricesService priceService;
    HypixelContext context;
    private IItemsApi itemsApi;
    private ILogger<PricesController> logger;
    private ModDescriptionService modDescriptionSerice;
    private AhListChecker ahListChecker;
    private FilterEngine fe;
    private NetworthService networthService;
    private AuctionConverter auctionConverter;
    private ItemDetails itemDetails;
    Counter counter = Metrics.CreateCounter("sky_api_nbt", "Counts requests to /api/item/price/nbt");

    /// <summary>
    /// Creates a new intance of <see cref="PricesController"/>
    /// </summary>
    /// <param name="pricesService"></param>
    /// <param name="context"></param>
    /// <param name="itemsApi"></param>
    /// <param name="logger"></param>
    /// <param name="modDescriptionSerice"></param>
    /// <param name="ahListChecker"></param>
    /// <param name="fe"></param>
    /// <param name="networthService"></param>
    /// <param name="auctionConverter"></param>
    /// <param name="itemDetails"></param>
    public PricesController(
        PricesService pricesService,
        HypixelContext context,
        IItemsApi itemsApi,
        ILogger<PricesController> logger,
        ModDescriptionService modDescriptionSerice,
        AhListChecker ahListChecker,
        FilterEngine fe,
        NetworthService networthService,
        AuctionConverter auctionConverter,
        ItemDetails itemDetails)
    {
        priceService = pricesService;
        this.context = context;
        this.itemsApi = itemsApi;
        this.logger = logger;
        this.modDescriptionSerice = modDescriptionSerice;
        this.ahListChecker = ahListChecker;
        this.fe = fe;
        this.networthService = networthService;
        this.auctionConverter = auctionConverter;
        this.itemDetails = itemDetails;
    }
    /// <summary>
    /// Aggregated sumary of item prices for the 2 last days
    /// stackable items are reduced to a single item
    /// </summary>
    /// <param name="itemTag">The item tag you want prices for</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters (e.g., ?Reforge=Legendary&amp;Rarity=EPIC)</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}")]
    [HttpGet]
    [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public Task<PriceSumary> GetSumary(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
        // ASP.NET binds arbitrary query parameters into the IDictionary<string,string> filters parameter.
    return priceService.GetSumary(itemTag, filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters)));
    }

    /// <summary>
    /// Gets the lowest bin by item type
    /// </summary>
    /// <param name="itemTag">The tag of the item to search for bin</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/bin")]
    [HttpGet]
    [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<ActionResult<BinResponse>> GetLowestBin(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
    var result = await priceService.GetLowestBinData(itemTag, filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters)));
        return Ok(new BinResponse(result.cost, result.uuid, result.slbin));
    }

    /// <summary>
    /// Gets the current (latest known) price for an item and available quantity, supports items from bazaar and ah
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <param name="count">How many items to include in the price (minimum 1, default 1)</param>
    /// <param name="minAgeSeconds">Ignore auction house listings younger than this many seconds (0 to 3600, default 0), freshly listed underpriced auctions are sniped within seconds. Ignored for bazaar items</param>
    /// <returns>The current buy and cost (for how much given count could be sold) and how many items are available for purchase</returns>
    [Route("item/price/{itemTag}/current")]
    [HttpGet]
    [ResponseCache(Duration = 180, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "count", "minAgeSeconds" })]
    public async Task<CurrentPrice> GetCurrentPrice(string itemTag,
        [Range(1, int.MaxValue)] int count = 1, int minAgeSeconds = 0)
    {
        return await priceService.GetCurrentPrice(itemTag, count, ClampMinAge(minAgeSeconds));
    }

    /// <summary>Clamps the requested minimum listing age to 0..3600 seconds, null when no filter is requested.</summary>
    internal static TimeSpan? ClampMinAge(int seconds)
        => seconds <= 0 ? null : TimeSpan.FromSeconds(Math.Min(seconds, 3600));
    /// <summary>
    /// Gets the price history for an item for the last 24 hours
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/history/day")]
    [HttpGet]
    [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<IEnumerable<AveragePrice>> GetDayHistory(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
    return await priceService.GetHistory(itemTag, DateTime.UtcNow - TimeSpan.FromDays(1), DateTime.UtcNow, filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters)));
    }
    /// <summary>
    /// Gets the price history for an item for the last 7 days
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/history/week")]
    [HttpGet]
    [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<IEnumerable<AveragePrice>> GetWeekHistory(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
    return await priceService.GetHistory(itemTag, DateTime.UtcNow - TimeSpan.FromDays(7), DateTime.UtcNow, filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters)));
    }
    /// <summary>
    /// Gets the price history for an item for one month
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/history/month")]
    [HttpGet]
    [ResponseCache(Duration = 3600 * 2, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<IEnumerable<AveragePrice>> GetMonthHistory(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
    return await priceService.GetHistory(itemTag, DateTime.UtcNow - TimeSpan.FromDays(30), DateTime.UtcNow, itemTag == "ENCHANTED_BOOK" ? null : (filters as Dictionary<string, string> ?? new Dictionary<string, string>(filters ?? new Dictionary<string,string>())));
    }
    /// <summary>
    /// Gets the price history for an item for all time
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/history/full")]
    [HttpGet]
    [ResponseCache(Duration = 3600 * 2, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<IEnumerable<AveragePrice>> GetFullHistory(string itemTag)
    {
        var id = itemDetails.GetItemIdForTag(itemTag, true);
        var aggregated = await context.Prices.Where(p => p.ItemId == id).ToListAsync();
        var all = await AppendMissingRecentDays(aggregated, DateTime.UtcNow, async start =>
        {
            try
            {
                return await priceService.GetHistory(itemTag, start, DateTime.UtcNow, null);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Could not fill recent full history for {itemTag}", itemTag);
                return Enumerable.Empty<AveragePrice>();
            }
        });
        if (all.Count == 0)
            Response.Headers["X-Item-Id"] = id.ToString();
        return all;
    }

    /// <summary>How far back the full history is filled from auctions when the daily aggregate is missing or stale</summary>
    private static readonly TimeSpan MaxFullHistoryFill = TimeSpan.FromDays(180);

    /// <summary>
    /// The daily Prices aggregate can lag behind or have no rows at all (e.g. items added after it stalled),
    /// appends the days after its last row from the source the month/week history use.
    /// </summary>
    private static async Task<List<AveragePrice>> AppendMissingRecentDays(
        List<AveragePrice> aggregated, DateTime now, Func<DateTime, Task<IEnumerable<AveragePrice>>> loadSince)
    {
        var start = FullHistoryGapStart(aggregated, now);
        if (start == null)
            return aggregated;
        var recent = await loadSince(start.Value);
        return aggregated.Concat(recent.Where(p => p.Date >= start.Value)).ToList();
    }

    /// <summary>Start of the period missing from the aggregate, null when it already contains the previous day</summary>
    private static DateTime? FullHistoryGapStart(IReadOnlyCollection<AveragePrice> aggregated, DateTime now)
    {
        var earliest = (now - MaxFullHistoryFill).Date;
        if (aggregated.Count == 0)
            return earliest;
        var dayAfterLast = aggregated.Max(p => p.Date).Date.AddDays(1);
        if (dayAfterLast >= now.Date.AddDays(-1))
            return null;
        return dayAfterLast < earliest ? earliest : dayAfterLast;
    }

    /// <summary>
    /// Gets the price history for an item for one year (Premium only)
    /// </summary>
    /// <param name="itemTag">The tag of the item</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <param name="premiumService">Premium service for validation</param>
    /// <param name="playerNameApi">Player name service for name resolution</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/history/year")]
    [HttpGet]
    [Authorize]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<PricesService.PriceStatistics> GetYearHistory(string itemTag,
        [FromQuery] IDictionary<string, string> filters,
        [FromServices] PremiumTierService premiumService,
        [FromServices] PlayerNameService playerNameApi,
        [FromServices] IMemoryCache cache = null)
    {
        if (!await premiumService.HasPremium(this))
            throw new CoflnetException("premium_required", "This endpoint is only available for premium users");
        var key = SharedResultCache.Key("price-year", filters, itemTag);
        return await cache.GetOrCreateShared(key, TimeSpan.FromHours(2), () => LoadYearHistory(itemTag, filters, playerNameApi));
    }

    private async Task<PricesService.PriceStatistics> LoadYearHistory(string itemTag, IDictionary<string, string> filters, PlayerNameService playerNameApi)
    {
    var result = await priceService.GetDetailedHistory(itemTag, DateTime.UtcNow - TimeSpan.FromDays(360), DateTime.UtcNow, itemTag == "ENCHANTED_BOOK" ? null : (filters as Dictionary<string, string> ?? new Dictionary<string, string>(filters ?? new Dictionary<string,string>())));
        var playerNames = await playerNameApi.GetNames(result.RecentSamples.Select(a => a.Seller).ToList());
        result.RecentSamples = result.RecentSamples.Select(a =>
        {
            a.PlayerName = playerNames.TryGetValue(a.Seller, out var name) ? name : a.Seller;
            return a;
        }).ToList();
        return result;
    }

    /// <summary>
    /// Gets advanced analysis (volume clustering and sell speed by price) for the specified duration.
    /// Durations up to 7 days are free. 30 days requires starter premium, 365 days requires premium.
    /// </summary>
    [Route("item/price/{itemTag}/analysis")]
    [HttpGet]
    [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<PricesService.AdvancedAnalysisResult> GetAnalysis(string itemTag,
        [FromQuery] int days = 7,
        [FromQuery] IDictionary<string, string> filters = null,
        [FromServices] PremiumTierService premiumService = null,
        [FromServices] IMemoryCache cache = null)
    {
        if (days < 1) days = 1;
        if (days > 365) days = 365;
        if (days > 7)
            this.DisableResponseCaching();

        if (days > 7 && days <= 30)
        {
            if (!await premiumService.HasStarterPremium(this))
                throw new CoflnetException("premium_required", "Analysis beyond 7 days requires at least Starter Premium");
        }
        else if (days > 30)
        {
            if (!await premiumService.HasPremium(this))
                throw new CoflnetException("premium_required", "Analysis beyond 30 days requires Premium");
        }

        var dictFilters = filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters));
        if (itemTag == "ENCHANTED_BOOK" && days > 7)
            dictFilters = null;
        if (dictFilters != null)
            dictFilters.Remove("days");

        Task<PricesService.AdvancedAnalysisResult> Load() =>
            priceService.GetAdvancedAnalysis(itemTag, DateTime.UtcNow - TimeSpan.FromDays(days), DateTime.UtcNow, dictFilters);
        if (days <= 7)
            return await Load();
        // premium range, the http cache is off so keep the expensive query on the server
        return await cache.GetOrCreateShared(SharedResultCache.Key("price-analysis", dictFilters, itemTag, days), TimeSpan.FromSeconds(300), Load);
    }

    /// <summary>
    /// Gets a live snapshot of the current market for an item: BIN price distribution,
    /// time-on-market buckets and active listing/seller counts. Auction-house only for now.
    /// </summary>
    /// <param name="itemTag">The item tag you want live market data for</param>
    /// <param name="filters">Filter parameters - can be added directly as query parameters</param>
    /// <returns></returns>
    [Route("item/price/{itemTag}/analysis/live")]
    [HttpGet]
    [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
    public async Task<PricesService.LiveMarketAnalysisResult> GetLiveAnalysis(string itemTag, [FromQuery] IDictionary<string, string> filters = null)
    {
        var dictFilters = filters as Dictionary<string, string> ?? (filters == null ? null : new Dictionary<string, string>(filters));
        return await priceService.GetLiveMarketAnalysis(itemTag, dictFilters);
    }

    /// <summary>
    /// Returns all available filters with all available options
    /// </summary>
    /// <returns></returns>
    [Route("filter/options")]
    [HttpGet]
    [ResponseCache(Duration = 3600 * 6, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "itemTag" })]
    public async Task<List<FilterOptions>> GetFilterOptions([FromServices] FilterPobularityService popularityService, string itemTag = "*")
    {
        var optionsTask = itemsApi.ItemItemTagModifiersAllGetAsync(itemTag);
        if (itemTag == "*" || string.IsNullOrEmpty(itemTag))
        {
            var all = await optionsTask
                ?? throw new ApiException("load_error", "Options not loadable");
            return fe.AvailableFilters.Where(CanGetOptions(all)).Select(f => new FilterOptions(f, all)).ToList();
        }
        var item = await itemsApi.ItemItemTagGetAsync(itemTag);
        var allOptions = await optionsTask ?? throw new ApiException("load_error", "Options not loadable");
        List<IFilter> filters;
        try
        {
            filters = fe.FiltersFor(item).ToList();
        }
        catch (System.Exception e)
        {
            logger.LogWarning(e, "failed to build filters for item {itemTag}, falling back to all filters", itemTag);
            filters = fe.AvailableFilters.Where(f => f != null).ToList();
        }
        filters = filters.Where(f => f != null).ToList();
        logger.LogInformation("filters for item {itemTag} : {count}", itemTag, filters.Count);

        return filters.Where(CanGetOptions(allOptions))
            .OrderByDescending(f => popularityService.GetFilterUseCount(itemTag, f.Name))
            .Select(f => new FilterOptions(f, allOptions)).ToList();

        static Func<IFilter, bool> CanGetOptions(Dictionary<string, List<string>> all)
        {
            return f =>
            {
                try
                {
                    var options = f.OptionsGet(new OptionValues(all));
                    if (f.Name.Contains("exp"))
                        Console.WriteLine("filter: " + f.Name + " options: " + JSON.Stringify(options));
                    return options.Count() > 0;
                }
                catch (System.Exception e)
                {
                    dev.Logger.Instance.Error(e, "retrieving filter options, filter: " + f.Name);
                    return false;
                }
            };
        }
    }

    /// <summary>
    /// Gets filter parameters for a specific item based on its properties
    /// </summary>
    /// <param name="item">The item to analyze for filters</param>
    /// <returns>Dictionary of applicable filters for the item</returns>
    [Route("item/filters")]
    [HttpPost]
    public async Task<Dictionary<string, string>> GetFiltersForItem(ItemRepresent item)
    {
        var allOptions = await itemsApi.ItemItemTagModifiersAllGetAsync(item.ItemName);

        var asAuction = auctionConverter.FromitemRepresent(new ItemRepresent[] { item }).First();
        var modList = item.Enchantments.Select(e => ("!ench" + e.Key, e.Value.ToString())).Concat(asAuction.FlatenedNBT.Select(m => (m.Key, m.Value)));
        var filterList = new List<(string key, string value)>();
        var alwaysMatch = fe.FiltersFor(new() { Modifiers = new() { new() { Slug = "!enchfeather_falling" } } }).ToDictionary(f => f.Name, null);
        foreach (var mod in modList)
        {
            var virtualItem = new Items.Client.Model.Item()
            {
                Modifiers = new(){new Items.Client.Model.Modifiers()
                {
                    Slug = mod.Item1,
                    Value = mod.Item2
                } }
            };
            var filters = fe.FiltersFor(virtualItem);
            filterList.AddRange(filters.Where(f => !alwaysMatch.ContainsKey(f.Name)).Select(f => (f.Name, mod.Item2)));
        }
        if (item.Count >= 2)
        {
            filterList.Add(("Count", item.Count.ToString()));
        }
        if (asAuction.Reforge != ItemReferences.Reforge.Unknown)
        {
            filterList.Add(("Reforge", asAuction.Reforge.ToString()));
        }
        if (asAuction.Tier != Tier.UNKNOWN)
        {
            filterList.Add(("Rarity", asAuction.Tier.ToString()));
        }
        var all = filterList.GroupBy(g => g.key).Select(g => g.OrderBy(f => f.value.Length).First()).ToDictionary(f => f.key, f => f.value);
        return RemoveUnsuitableItemFilters(all);
    }

    /// <summary>
    /// Filters that never produce a useful exact value filter from a single item.
    /// The counter filters grow continuously, so an exact value would match nothing.
    /// </summary>
    internal static readonly HashSet<string> NonExactItemFilters = new()
    {
        "UnlockedSlots", "PerfectGemsCount", "FlawlessGemsCount", "HasAttribute",
        "unknown", // not yet added enchants
        "CompactBlocks", "ChampionCombatXp", "HecatombRuns", "ToxophiliteCombatXp", "StatsBook", "SecondsHeld"
    };

    internal static Dictionary<string, string> RemoveUnsuitableItemFilters(Dictionary<string, string> filters)
    {
        foreach (var name in NonExactItemFilters)
            filters.Remove(name);
        return filters;
    }

    /// <summary>
    /// Returns price estimations for nbt data (for in game mods) 
    /// NOTE: THIS WILL probably BE A PAID FEATURE IN THE FUTURE
    /// </summary>
    /// <returns></returns>
    [Route("price/nbt")]
    [HttpPost]
    public async Task<IEnumerable<PriceEstimate>> GetFromNbt(InventoryData inventoryData)
    {
        var auctions = modDescriptionSerice.ConvertToAuctions(inventoryData).Take(90).ToList();
        var priceTask = modDescriptionSerice.GetPrices(auctions.Select(a => a.auction));
        try
        {
            var listedItems = auctions.Select(a => (item: a, hasUid: TryGetItemUid(a.auction, out var uid), uid))
                .Where(a => a.hasUid)
                .ToList();
            var newItemCount = 0;
            if (listedItems.Count > 0)
            {
                var itemUids = listedItems.Select(a => a.uid).ToHashSet();
                var uidKey = fe.NbtInstance.GetKeyId("uid");
                var activeUids = (await (from lookup in context.NBTLookups
                                         join auction in context.Auctions on lookup.AuctionId equals auction.Id
                                         where lookup.KeyId == uidKey && itemUids.Contains(lookup.Value) && auction.End > DateTime.Now
                                         select lookup.Value).ToListAsync()).ToHashSet();

                var newItems = listedItems.Where(a => !activeUids.Contains(a.uid)).ToList();
                newItemCount = newItems.Count;
                ahListChecker.CheckItems(newItems
                    .Select(a => new Item
                    {
                        Description = string.Join("\n", a.item.desc),
                        ItemName = a.item.auction.ItemName
                    }), "sender: " + inventoryData.SenderContactId, false);
            }
            if (!string.IsNullOrWhiteSpace(inventoryData.SenderContactId))
                logger.LogInformation("NBT request from {SenderId} contained {UuidItemCount} items with a UUID and {NewItemCount} new items",
                    inventoryData.SenderContactId, listedItems.Count, newItemCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, "failed to publish inventory nbt");
        }
        var data = await priceTask
            ?? throw new CoflnetException("sniper_unreachable", "The sniper service could not be reached for prices");
        counter.Inc();
        return data.Select(d =>
        {
            if (d == null || d.MedianKey == null && d.LbinKey == null)
                return null;
            try
            {
                return new PriceEstimate()
                {
                    Lbin = d.Lbin.Price,
                    LbinLink = d.Lbin.Price == 0 ? null : "https://sky.coflnet.com/a/" + AuctionService.Instance.GetUuid(d.Lbin.AuctionId),
                    Median = d.Median,
                    Volume = d.Volume,
                    FastSell = Math.Min(d.Lbin.Price, d.Median) * 85 / 100,
                    LbinKey = d.LbinKey,
                    MedianKey = d.MedianKey,
                    ItemKey = d.ItemKey
                };
            }
            catch (System.Exception e)
            {
                dev.Logger.Instance.Error(e, "converting price estimate\n" + JSON.Stringify(d));
                return null;
            }
        });
    }

    internal static bool TryGetItemUid(SaveAuction auction, out long uid)
    {
        uid = default;
        var itemUuid = auction?.FlatenedNBT?.GetValueOrDefault("uid");
        if (string.IsNullOrEmpty(itemUuid))
            itemUuid = auction?.FlatenedNBT?.GetValueOrDefault("uuid");
        if (string.IsNullOrEmpty(itemUuid))
            itemUuid = auction?.Context?.GetValueOrDefault("itemUuid");

        return itemUuid?.Length >= 12 && long.TryParse(itemUuid[^12..],
            System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uid);
    }

    /// <summary>
    /// Returns price in NEU format - but more accurate
    /// </summary>
    /// <returns></returns>
    [Route("prices/neu")]
    [HttpGet]
    [ResponseCache(Duration = 600, Location = ResponseCacheLocation.Any, NoStore = false)]
    public Dictionary<string, long> GetNeuPrices()
    {
        var cached = modDescriptionSerice.DeserializedCache.ItemPrices;
        return cached.Where(c => !c.Key.Contains("+")) // attributes
            .Select(c =>
            {
                var isPet = NBT.IsPet(c.Key);
                if (isPet)
                {
                    if (!c.Key.EndsWith("_0"))
                        return default;
                    var pet = c.Key.Substring(4, c.Key.Length - 6);
                    var afterLastUnderscore = pet.LastIndexOf('_');
                    var rarityText = pet.Substring(afterLastUnderscore + 1);
                    var petName = pet.Substring(0, afterLastUnderscore);
                    var rarity = Enum.TryParse<Tier>(rarityText, out var r) ? r : Tier.COMMON;
                    return new($"{petName};{(int)rarity - 1}", c.Value);
                }
                var match = Regex.Match(c.Key, "ENCHANTMENT_(\\D*)_(\\d+)");
                if (match.Success)
                {
                    var combined = match.Groups[1].Value + ";" + match.Groups[2].Value;
                    return new(combined, c.Value);
                }
                if (c.Key.Contains(':'))
                {
                    return new(c.Key.Replace(':', '-'), c.Value);
                }
                return c;
            }).Where(c => c.Key != default)
            .ToDictionary(c => c.Key, c => c.Value);

    }

    /// <summary>
    /// Returns how much prices changed in the last 24 hours for all requested items
    /// </summary>
    [HttpGet("prices/change")]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "itemTags" })]
    public async Task<Dictionary<string, Crafts.Client.Model.DropStatistic>> GetPriceChanges([FromQuery] List<string> itemTags, [FromServices] IDropApi dropApi)
    {
        var dropData = await dropApi.GetAllDropsAsync();
        var clearedTags = itemTags.SelectMany(t=>t.Split(',')).ToHashSet();
        return dropData.Distinct().Where(i => clearedTags.Contains(i.Tag) || clearedTags.Count == 0)
            .ToDictionary(d => d.Tag, d => d);
    }
    

    /// <summary>
    /// Returns price information for attribute-enhanced items (Deprecated)
    /// </summary>
    /// <returns>Dictionary of attribute prices by item type</returns>
    [Route("price/attributes")]
    [HttpGet]
    [Obsolete("not supported anymore, query items with filters directly via /api/item/price/{itemTag}")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<Dictionary<string, Dictionary<string, long>>> GetAttributePrices()
    {
        var tags = new HashSet<string>(){"FERVOR_HELMET",
                "FERVOR_CHESTPLATE", "FERVOR_LEGGINGS", "FERVOR_BOOTS",
                "HOLLOW_HELMET",  "HOLLOW_CHESTPLATE",  "HOLLOW_LEGGINGS",  "HOLLOW_BOOTS",
                "AURORA_HELMET",  "AURORA_CHESTPLATE",  "AURORA_LEGGINGS",  "AURORA_BOOTS",
                "TERROR_HELMET",  "TERROR_CHESTPLATE",  "TERROR_LEGGINGS",  "TERROR_BOOTS",
                "CRIMSON_HELMET",  "CRIMSON_CHESTPLATE",  "CRIMSON_LEGGINGS",  "CRIMSON_BOOTS",
                "IMPLOSION_BELT",  "GAUNTLET_OF_CONTAGION",
                "MOLTEN_BELT",  "MOLTEN_NECKLACE",  "MOLTEN_CLOAK",  "MOLTEN_BRACELET",
                "ATTRIBUTE_SHARD"};
        var reverseAttributeMap = new Dictionary<int, string>();
        var ids = tags.Select(t => itemDetails.GetItemIdForTag(t, true)).ToList();
        var attributeIds = await Task.WhenAll(Constants.AttributeKeys.Select(a =>
        {
            var id = fe.NbtInstance.GetKeyId(a);
            reverseAttributeMap[id] = a;
            return Task.FromResult(id);
        }));
        var ignoreIds = await Task.WhenAll(new HashSet<string>() { "boss_tier", "id" }.Select(a => Task.FromResult(fe.NbtInstance.GetKeyId(a))));
        var oldestTime = DateTime.UtcNow.AddDays(-1);
        ignoreIds = ignoreIds.Concat(attributeIds).ToArray();
        var prices = await context.Auctions.Where(a => ids.Contains(a.ItemId) && !a.NBTLookup.Any(l => !ignoreIds.Contains(l.KeyId)) && a.End > oldestTime && a.HighestBidAmount > 0 && a.End < DateTime.UtcNow)
            .Select(a => new { k1 = a.NBTLookup.Where(l => attributeIds.Contains(l.KeyId)).OrderBy(l => l.KeyId).First(), k2 = a.NBTLookup.Where(l => attributeIds.Contains(l.KeyId)).OrderBy(l => l.KeyId).Last(), a.HighestBidAmount, a.Tag })
            .ToListAsync();
        logger.LogInformation("found {count} auctions", prices.Count);
        return prices.GroupBy(p => p.Tag).ToDictionary(g => g.Key, g => g.Where(a => a.k1 != null && a.k2 != null).GroupBy(a => new { a.Tag, a.k1.KeyId, k1Val = a.k1.Value, k2Id = a.k2.KeyId, k2Val = a.k2.Value })
            .Select(g => new { g.First().Tag, g.Key.KeyId, g.Key.k1Val, g.Key.k2Id, g.Key.k2Val, sum = g.Average(a => a.HighestBidAmount) })
            .ToDictionary(p => $"{reverseAttributeMap[p.KeyId]}:{p.k1Val}&{reverseAttributeMap[p.k2Id]}:{p.k2Val}", p => (long)p.sum));
    }

    /// <summary>
    /// Returns bazaar history 
    /// </summary>
    /// <returns></returns>
    [Route("bazaar/item/history/{itemTag}/status")]
    [HttpGet]
    [ResponseCache(Duration = 3600 * 6, Location = ResponseCacheLocation.Any, NoStore = false)]
    [Obsolete("Uses an endpoint starting with /api/bazaar instead", true)]
    public string GetBazaar(string itemTag)
    {
        return "endpoint deprecated, use one starting with /api/bazaar";
    }

    /// <summary>
    /// Networth estimation for a profile based on market data
    /// </summary>
    [Route("networth")]
    [HttpPost]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
    public async Task<NetworthBreakDown> GetNetworth(Profile profile)
    {
        return await networthService.GetNetworth(profile);
    }
    /// <summary>
    /// Networth estimation for a profile based on market data
    /// </summary>
    [Route("profile/items")]
    [HttpPost]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
    public Dictionary<string, SaveAuction[]> GetItemsOnProfile(Member memberProfile)
    {
        return networthService.GetItemsInInventories(memberProfile).GroupBy(i => i.Key).ToDictionary(g => g.Key, g => g.Select(i => i.auction).ToArray());
    }
}
