

using Coflnet.Sky.Api.Helper;
using System;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands;
using Coflnet.Sky.Filter;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RestSharp;
using Newtonsoft.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Commands.Shared;
using static Coflnet.Sky.Core.ItemPrices;
using Coflnet.Sky.PlayerName;
using Microsoft.AspNetCore.Http;
using Coflnet.Sky.Api.Services;
using System.Security.Cryptography;
using System.Text;
using Coflnet.Sky.Items.Client.Api;
using Microsoft.Extensions.DependencyInjection;
using Coflnet.Sky.Auctions.Client.Api;
using AutoMapper;
using System.Diagnostics;
using Prometheus;
using static Coflnet.Sky.Filter.Controllers.FilterController;

namespace Coflnet.Sky.Api.Controller
{
    /// <summary>
    /// Endpoints for retrieving information about auctions
    /// </summary>
    [ApiController]
    [Route("api")]
    public class AuctionsController : ControllerBase
    {
        AuctionService auctionService;
        HypixelContext context;
        ILogger<AuctionsController> logger;
        PricesService pricesService;
        IConfiguration config;
        PlayerNameService playerNameService;
        IServiceScopeFactory factory;
        IItemsApi itemsClient;
        FilterEngine fe;
        AuctionConverter transformer;
        ModDescriptionService modDescriptionService;
        IAuctionApi auctionApi;
        Auctions.Client.Api.IExportApi exportApi;
        ItemDetails itemDetails;
        IMapper mapper;
        private PremiumTierService premiumTierService;
        ActiveAuctionReplica activeReplica;
        ActiveAuctionQueryService activeQueryService;
        ActiveSearchQueryResolver activeSearchResolver;
        ActiveAuctionHintService hintService;
        ActiveAuctionDetails activeDetails;
        private readonly TimeProvider time;

        internal static readonly Counter DetailsSource = Metrics.CreateCounter("sky_api_auction_details_source",
            "Auction detail requests by the source that answered them", "source");

        /// <summary>How far back the archive is available with premium, premium plus has no limit</summary>
        private const int PremiumArchiveDays = 30;
        /// <summary>Added to <see cref="PremiumArchiveDays"/> so clock differences and slow requests don't reject a 30 day search</summary>
        private static readonly TimeSpan PremiumArchiveTolerance = TimeSpan.FromHours(1);
        private const int MaxPageWithoutPremiumPlus = 10;

        /// <summary>Database query used while the replica is not ready, replaceable for tests</summary>
        internal Func<ActiveAuctionQuery, string[], Dictionary<string, string>, Task<ActiveAuctionQueryResult>> DbFallback;

        /// <summary>
        /// Creates a new instance of <see cref="AuctionsController"/>
        /// </summary>
        /// <param name="auctionService"></param>
        /// <param name="context"></param>
        /// <param name="logger"></param>
        /// <param name="config"></param>
        /// <param name="pricesService"></param>
        /// <param name="playerNameService"></param>
        /// <param name="factory"></param>
        /// <param name="itemsClient"></param>
        /// <param name="fe"></param>
        /// <param name="transformer"></param>
        /// <param name="modDescriptionService"></param>
        /// <param name="auctionApi"></param>
        /// <param name="premiumTierService"></param>
        /// <param name="exportApi"></param>
        /// <param name="mapper"></param>
        /// <param name="itemDetails"></param>
        /// <param name="activeReplica"></param>
        /// <param name="activeQueryService"></param>
        /// <param name="activeSearchResolver"></param>
        /// <param name="hintService"></param>
        /// <param name="time">Clock for the archive date limit</param>
        /// <param name="activeDetails"></param>
        public AuctionsController(AuctionService auctionService,
                                  HypixelContext context,
                                  ILogger<AuctionsController> logger,
                                  IConfiguration config,
                                  PricesService pricesService,
                                  PlayerNameService playerNameService,
                                  IServiceScopeFactory factory,
                                  IItemsApi itemsClient,
                                  FilterEngine fe,
                                  AuctionConverter transformer,
                                  ModDescriptionService modDescriptionService,
                                  IAuctionApi auctionApi,
                                  PremiumTierService premiumTierService,
                                  Auctions.Client.Api.IExportApi exportApi,
                                  IMapper mapper,
                                  ItemDetails itemDetails,
                                  ActiveAuctionReplica activeReplica,
                                  ActiveAuctionQueryService activeQueryService,
                                  ActiveSearchQueryResolver activeSearchResolver,
                                  ActiveAuctionHintService hintService,
                                  TimeProvider time,
                                  ActiveAuctionDetails activeDetails)
        {
            this.activeDetails = activeDetails;
            this.time = time;
            this.activeReplica = activeReplica;
            this.activeQueryService = activeQueryService;
            this.activeSearchResolver = activeSearchResolver;
            this.hintService = hintService;
            DbFallback = QueryActiveFromDatabase;
            this.auctionService = auctionService;
            this.context = context;
            this.logger = logger;
            this.config = config;
            this.pricesService = pricesService;
            this.playerNameService = playerNameService;
            this.factory = factory;
            this.itemsClient = itemsClient;
            this.fe = fe;
            this.transformer = transformer;
            this.modDescriptionService = modDescriptionService;
            this.auctionApi = auctionApi;
            this.premiumTierService = premiumTierService;
            this.exportApi = exportApi;
            this.mapper = mapper;
            this.itemDetails = itemDetails;
        }

        private const long MaxUninsertedId = 5_000_000_000;

        /// <summary>
        /// Accepts a full guid (normalized to "N") or the short uid form of <see cref="AuctionService.GetUuid"/>.
        /// The archive only understands full guids, so <paramref name="isFullGuid"/> tells whether it may be asked.
        /// Everything else is rejected so the id parsing can't throw on garbage.
        /// </summary>
        private bool TryResolveAuctionId(string auctionUuid, out string normalized, out long uid, out bool isFullGuid)
        {
            normalized = null;
            uid = -1;
            isFullGuid = false;
            if (auctionUuid == null)
                return false;
            if (Guid.TryParse(auctionUuid, out var guid))
            {
                normalized = guid.ToString("N");
                uid = auctionService.GetId(normalized);
                isFullGuid = true;
                return true;
            }
            normalized = auctionUuid;
            return TryParseShortUid(auctionUuid, out uid);
        }

        /// <summary>
        /// Reverse of <see cref="AuctionService.GetUuid"/>. GetUuid prints the id as hex and inserts a "4" at index 12
        /// unless 0 &lt;= id &lt; 5e9. Hence 1-9 chars are a plain hex id below 5e9 and 13-17 chars have the char at index 12 removed.
        /// 10-12 chars are never produced: ids from 5e9 up to 11 hex digits make Insert(12) throw and
        /// 12 hex digits append the "4" at index 12, giving 13 chars.
        /// </summary>
        internal static bool TryParseShortUid(string shortUid, out long uid)
        {
            uid = -1;
            if (string.IsNullOrEmpty(shortUid) || shortUid.Length > 17 || !shortUid.All(Uri.IsHexDigit))
                return false;
            if (shortUid.Length is > 9 and < 13)
                return false;
            var hex = shortUid.Length >= 13 ? shortUid.Remove(12, 1) : shortUid;
            uid = Convert.ToInt64(hex, 16);
            if (shortUid.Length < 13 && uid >= MaxUninsertedId)
                return false;
            if (uid == 0)
                uid = 1; // same quirk as AuctionService.GetId
            return true;
        }

        /// <summary>
        /// Retrieve details of a specific auction
        /// </summary>
        /// <param name="auctionUuid">The uuid of the auction you want the details for</param>
        /// <returns></returns>
        [Route("auction/{auctionUuid}")]
        [HttpGet]
        //[ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false)]
        [CacheControl(120)]
        [ProducesResponseType(typeof(EnchantColorMapper.ColorSaveAuction), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
        public async Task<ActionResult<EnchantColorMapper.ColorSaveAuction>> getAuctionDetails(string auctionUuid)
        {
            if (!TryResolveAuctionId(auctionUuid, out var normalizedUuid, out var uid, out var isFullGuid))
                return BadRequest(new ErrorResponse { Slug = "invalid_auction_uuid", Message = "The auction UUID is invalid" });
            var (result, source) = await FindAuctionDetails(uid, isFullGuid ? normalizedUuid : null);
            DetailsSource.WithLabels(source).Inc();
            if (result == null)
                return NotFound(new ErrorResponse { Slug = "auction_not_found", Message = $"The auction {auctionUuid} could not be found" });
            if (string.IsNullOrEmpty(result.ItemName))
                result.ItemName = ItemDetails.TagToName(result.Tag);
            if (activeReplica != null && hintService != null && activeReplica.Set.TryGet(uid, out var active))
                hintService.HintSeller(active);
            // order enchants
            var prices = modDescriptionService.GetEnchantBreakdown(result, modDescriptionService.DeserializedCache.BazaarItems)
                .GroupBy(e => e.e.Type).Select(g => g.First()).ToDictionary(e => e.e.Type, e => e.Item2);
            var colored = EnchantColorMapper.Instance.AddColors(result);
            if (colored.Bids is { Count: > 0 })
                colored.HighestBidAmount = Math.Max(colored.HighestBidAmount, colored.Bids.Max(b => b.Amount));
            foreach (var item in colored.Enchantments)
            {
                item.Value = prices.GetValueOrDefault(item.Type, 0);
            }
            colored.Enchantments = colored.Enchantments.OrderByDescending(e => e.Value).ToList();
            return colored;
        }

        /// <summary>
        /// Asks MariaDB, the running auctions in memory (not committed by the indexer yet) and the archive.
        /// The archive needs the full uuid, <paramref name="uuid"/> is null for a request by shortened id.
        /// </summary>
        private async Task<(SaveAuction auction, string source)> FindAuctionDetails(long uid, string uuid)
        {
            var stored = await context.Auctions.Where(a => a.UId == uid)
                        .Include(a => a.Enchantments)
                        .Include(a => a.NbtData)
                        .Include(a => a.Bids).FirstOrDefaultAsync();
            if (stored != null)
                return (stored, "mariadb");
            var running = activeDetails?.Find(uid, uuid);
            if (running != null)
                return (running, "replica");
            var archived = uuid == null ? null : await FindArchivedDetails(uuid);
            return (archived, archived == null ? "miss" : "archive");
        }

        private async Task<SaveAuction> FindArchivedDetails(string uuid)
        {
            try
            {
                var archived = await auctionApi.ApiAuctionUuidGetWithHttpInfoAsync(uuid);
                if (archived.StatusCode == System.Net.HttpStatusCode.NotFound)
                    return null;
                if (archived.StatusCode != System.Net.HttpStatusCode.OK)
                    throw new Coflnet.Sky.Auctions.Client.Client.ApiException((int)archived.StatusCode, "Unexpected status from the auction archive");
                logger.LogInformation("Got auction {AuctionUuid} from archive", uuid);
                return JsonConvert.DeserializeObject<ApiSaveAuction>(archived.RawContent);
            }
            catch (Coflnet.Sky.Auctions.Client.Client.ApiException e) when (e.ErrorCode == StatusCodes.Status404NotFound)
            {
                // The generated client throws for a missing archive entry.
                return null;
            }
        }

        /// <summary>
        /// Retrieve the uid of an auction (mainly a helper to get the lookup id for another service)
        /// </summary>
        /// <param name="auctionUuid">The uuid of the auction you want the details for</param>
        /// <returns></returns>
        [Route("auction/{auctionUuid}/uid")]
        [HttpGet]
        [ResponseCache(Duration = 3, Location = ResponseCacheLocation.Any, NoStore = false)]
        public string getAuctionUid(string auctionUuid)
        {
            if (auctionUuid.Length < 30)
                return auctionService.GetUuid(long.Parse(auctionUuid));
            return auctionService.GetId(auctionUuid).ToString();
        }

        /// <summary>
        /// Get a random auction from the database, built for Thomases guessing game
        /// </summary>
        [Route("auction/random")]
        [HttpGet]
        [ResponseCache(Duration = 3, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "token" })]
        public async Task<SaveAuction> GetRandomAuction(string token)
        {
            if (GetTokenHash(token) != "A1D897D3B8DDE4E7119F9624C6A3150E198F0A27279A505B17A1A2DF0C2D7403")
                throw new CoflnetException("not_allowed", "You are not allowed to access this endpoint, please contact us on discord if you want to use it");

            // Get a random uid between -minValue and 80% of the +maxValue
            var randomId = new Random().NextInt64(long.MinValue, (long.MaxValue / 5) * 4);
            return await context.Auctions.Where(a => a.UId >= randomId && a.HighestBidAmount > 0)
                .Take(1)
                .Include(a => a.Enchantments)
                .Include(a => a.NbtData)
                .Include(a => a.Bids)
                .FirstOrDefaultAsync();
        }

        /// <summary>
        /// Get the 10 (or how many are available) lowest bins
        /// </summary>
        /// <param name="itemTag">The itemTag to get bins for</param>
        /// <param name="query">Filters for the auctions</param>
        /// <returns></returns>
        [Route("auctions/tag/{itemTag}/active/bin")]
        [HttpGet]
        [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["*"])]
        public async Task<List<SaveAuction>> GetLowestBins(string itemTag, [FromQuery] IDictionary<string, string> query)
        {
            var itemId = itemDetails.GetItemIdForTag(itemTag);
            var filter = new Dictionary<string, string>(query);
            int page = 0;
            if (filter.ContainsKey("page"))
            {
                int.TryParse(filter["page"], out page);
                filter.Remove("page");
            }
            filter["ItemId"] = itemId.ToString();
            var pageSize = 10;
            var select = fe.AddFilters(context.Auctions
                        .Where(a => a.ItemId == itemId && a.End > DateTime.Now && a.HighestBidAmount == 0 && a.Bin), filter)
                        .Include(a => a.Enchantments)
                        .Include(a => a.NbtData)
                        .OrderBy(a => a.StartingBid)
                        .Skip(page * pageSize)
                        .Take(pageSize);
            var result = await select.ToListAsync();
            return result;
        }
        /// <summary>
        /// Explore all currently active auctions across every item (served from memory).
        /// Query parameters: <c>page</c> (0 based), <c>pageSize</c> (1-100, default 50),
        /// <c>orderBy</c> (LOWEST_PRICE, HIGHEST_PRICE, ENDING_SOON, NEWEST), <c>tags</c> (comma separated item tags),
        /// <c>armorSet</c>, <c>categories</c> (comma separated), <c>itemNameContains</c>, <c>perTagLimit</c>,
        /// <c>q</c> (free text like "final destination 7 sharpness", searched as item name contains plus filters).
        /// With <c>q</c> the response also carries <c>suggestions</c>: array of <c>{kind: "armorSet"|"item", key, label, tags}</c>
        /// that can be selected by repeating the request with <c>armorSet</c> or <c>tags</c> set (<c>q</c> then stays as name predicate).
        /// Every other parameter is an item filter.
        /// </summary>
        /// <param name="query">All query parameters</param>
        /// <param name="cancellationToken"></param>
        /// <returns>A page of matching auctions plus per tag counts</returns>
        [Route("auctions/active/filter")]
        [HttpGet]
        [ResponseCache(Duration = 5, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["*"])]
        public async Task<ActionResult<ActiveAuctionQueryResult>> GetActiveFiltered(
            [FromQuery] IDictionary<string, string> query, CancellationToken cancellationToken = default)
        {
            var p = new Dictionary<string, string>(query ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            string Get(string key) => p.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            string[] List(string key) => Get(key)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            int.TryParse(Get("page"), out var page);
            if (!int.TryParse(Get("pageSize"), out var pageSize))
                pageSize = 50;
            var order = ActiveSortOrder.LOWEST_PRICE;
            if (Get("orderBy") != null && !Enum.TryParse(Get("orderBy"), true, out order))
                throw new CoflnetException("invalid_order", $"orderBy has to be one of {string.Join(", ", Enum.GetNames<ActiveSortOrder>())}");
            int? perTagLimit = int.TryParse(Get("perTagLimit"), out var limit) && limit > 0 ? limit : null;

            var filters = ActiveAuctionQueryService.CleanFilters(p);
            var tags = List("tags") ?? Array.Empty<string>();
            var armorSet = Get("armorSet");
            var nameContains = Get("itemNameContains");
            ActiveQuerySuggestion[] suggestions = null;
            if (Get("q") != null)
            {
                var resolved = await activeSearchResolver.ResolveAsync(Get("q"), cancellationToken);
                tags = tags.Concat(resolved.Tags).ToArray();
                foreach (var f in resolved.Filters)
                    filters.TryAdd(f.Key, f.Value); // explicit parameters win
                nameContains ??= resolved.ItemNameContains;
                suggestions = resolved.Suggestions;
            }
            var activeQuery = new ActiveAuctionQuery(filters, tags, armorSet, List("categories"), nameContains,
                order, Math.Max(0, page), Math.Clamp(pageSize, 1, ActiveAuctionQueryEngine.MaxPageSize), perTagLimit);

            if (activeReplica.IsReady)
                return WithSuggestions(await activeQueryService.QueryAsync(activeQuery, cancellationToken), suggestions);

            var resolvedTags = await activeQueryService.ResolveTagsAsync(activeQuery);
            if (resolvedTags.Length is >= 1 and <= 4)
                return WithSuggestions(await DbFallback(activeQuery, resolvedTags, filters), suggestions);
            Response.Headers["Retry-After"] = "30";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "not_ready" });
        }

        private static ActiveAuctionQueryResult WithSuggestions(ActiveAuctionQueryResult result, ActiveQuerySuggestion[] suggestions)
            => suggestions == null ? result : result with { Suggestions = suggestions };

        private async Task<ActiveAuctionQueryResult> QueryActiveFromDatabase(ActiveAuctionQuery q, string[] tags, Dictionary<string, string> filters)
        {
            var itemIds = tags.Select(t => itemDetails.GetItemIdForTag(t)).ToArray();
            var now = DateTime.UtcNow;
            var select = fe.AddFilters(context.Auctions.AsNoTracking()
                .Where(a => itemIds.Contains(a.ItemId) && a.End > now), filters);
            if (!string.IsNullOrEmpty(q.ItemNameContains))
                select = select.Where(a => a.ItemName.Contains(q.ItemNameContains));
            if (q.SellerId != null)
                select = select.Where(a => a.AuctioneerId == q.SellerId);
            var ordered = q.OrderBy switch
            {
                ActiveSortOrder.ENDING_SOON => select.OrderBy(a => a.End),
                ActiveSortOrder.NEWEST => select.OrderByDescending(a => a.Start),
                ActiveSortOrder.HIGHEST_PRICE => select.OrderByDescending(a => a.HighestBidAmount == 0 ? a.StartingBid : a.HighestBidAmount),
                _ => select.OrderBy(a => a.HighestBidAmount == 0 ? a.StartingBid : a.HighestBidAmount)
            };
            var items = await ordered.ThenBy(a => a.UId).Skip(q.Page * q.PageSize).Take(q.PageSize)
                .Select(a => new ActiveAuctionPreview
                {
                    Uuid = a.Uuid,
                    Tag = a.Tag,
                    ItemName = a.ItemName,
                    Tier = a.Tier,
                    Bin = a.Bin,
                    StartingBid = a.StartingBid,
                    HighestBidAmount = a.HighestBidAmount,
                    Start = a.Start,
                    End = a.End,
                    Count = a.Count,
                    AuctioneerId = a.AuctioneerId
                }).ToListAsync();
            // no facets without the replica, the total is only a lower bound
            return new ActiveAuctionQueryResult(items, q.Page * q.PageSize + items.Count, new Dictionary<string, int>(),
                false, DateTime.UtcNow, tags);
        }

        /// <summary>
        /// Number of active auctions the explorer knows about
        /// </summary>
        /// <returns>count, whether the store is ready and when it was last snapshotted</returns>
        [Route("auctions/active/count")]
        [HttpGet]
        [ResponseCache(Duration = 5, Location = ResponseCacheLocation.Any, NoStore = false)]
        public object GetActiveCount()
        {
            return new { count = activeReplica.Set.Count, ready = activeReplica.IsReady, snapshotAt = activeReplica.Set.Snapshot.BuiltAt };
        }

        /// <summary>
        /// Shows how a free text search is interpreted by the explorer (tags, filters, name)
        /// </summary>
        /// <param name="q">Search text like "final destination 7 sharpness"</param>
        /// <param name="cancellationToken"></param>
        [Route("auctions/active/resolve")]
        [HttpGet]
        [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["q"])]
        public Task<ResolvedActiveQuery> ResolveActiveQuery(string q, CancellationToken cancellationToken = default)
            => activeSearchResolver.ResolveAsync(q, cancellationToken);

        /// <summary>
        /// Please credit us with providing data for whatever you are doing.
        /// You can also manually request a review to get older data on the discord.
        /// </summary>
        /// <param name="itemTag">The itemTag to get auctions for</param>
        /// <param name="page">Page of auctions to get</param>
        /// <param name="pageSize">how many auctions to get per page 1-1000</param>
        /// <param name="token">Partner token to get more data</param>
        /// <returns></returns>
        [Route("auctions/tag/{itemTag}/sold")]
        [HttpGet]
        [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["page", "pageSize", "token"])]
        public async Task<List<SoldAuction>> GetHistory(string itemTag, int page = 0, int pageSize = 1000, string token = null)
        {
            var itemId = itemDetails.GetItemIdForTag(itemTag);
            var max = 1000;
            var isPartner = IsValidPartner(token);
            if (isPartner)
                max = 10000;
            if (pageSize < 0 || pageSize > max)
                pageSize = max;
            var daysToReturn = config["MAX_SELL_LOOKBACK_ENDPOINT_DAYS"] ?? "7";
            var isSherly = GetTokenHash(token) == "9364BF7E16C578C95E0991A2618225D5B270943684EE0337B2BDEF2EC7A201E5";
            var isZander = GetTokenHash(token) == "FCA4798A3D8F604E340727A7899B069C83FD3AB11401E5AA18DB80AF086A0F5E";

            if (!string.IsNullOrEmpty(token) && IsValidPartner(token))
                daysToReturn = "30";
            var startTime = DateTime.Now.RoundDown(TimeSpan.FromHours(1)) - TimeSpan.FromDays(int.Parse(daysToReturn));
            Console.WriteLine($"Getting history for {itemTag} from {startTime} to now, page {page}, pageSize {pageSize}, isPartner: {isPartner}");
            var bidNotEqualTo = 0;
            var result = await context.Auctions
                        .Where(a => a.ItemId == itemId && a.End > startTime && a.End < DateTime.Now && a.HighestBidAmount != bidNotEqualTo)
                        .Include(a => a.Enchantments)
                        .Include(a => a.NbtData)
                        .OrderByDescending(a => a.End)
                        .Skip(page * pageSize)
                        .Take(pageSize).ToListAsync();

            return result.Select(a => new SoldAuction
            {
                Id = a.Id,
                Uuid = a.Uuid,
                Tag = a.Tag,
                ItemName = a.ItemName,
                AuctioneerId = a.AuctioneerId,
                StartingBid = a.StartingBid,
                HighestBidAmount = a.HighestBidAmount,
                Start = a.Start,
                End = a.End,
                Bin = a.Bin,
                Count = a.Count,
                Tier = a.Tier,
                Enchantments = a.Enchantments,
                FlattenedNbt = a.FlatenedNBT
            }).ToList();
        }

        /// <summary>
        /// Batch raw item value export, requires token
        /// </summary>
        /// <param name="page">Page of auctions to get</param>
        /// <param name="tag"></param>
        /// <param name="token">Secret token to access data</param>
        /// <param name="count"></param>
        /// <returns></returns>
        [Route("auctions/batch")]
        [HttpGet]
        [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["page", "tag", "count"])]
        public async Task GetHistory(string page = "last", string tag = "*", string token = "", int count = 50)
        {
            // unused by anyone
        }

        private bool IsValidPartner(string token)
        {
            var tokens = config.GetSection("PartnerTokenHashes").Get<string[]>();
            return tokens.Contains(GetTokenHash(token));
        }

        private static string GetTokenHash(string token)
        {
            if (token == null)
                return null;
            using var mySHA256 = SHA256.Create();
            var hash = mySHA256.ComputeHash(Encoding.UTF8.GetBytes(token));
            return BitConverter.ToString(hash).Replace("-", "").ToUpper();
        }

        /// <summary>
        /// Gets a preview of recent auctions useful in overviews
        /// </summary>
        /// <param name="itemTag">The itemTag to get auctions for</param>
        /// <param name="query"></param>
        /// <param name="popularityService"></param>
        /// <returns></returns>
        [Route("auctions/tag/{itemTag}/recent/overview")]
        [HttpGet]
        [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["*"])]
        public async Task<List<AuctionPreview>> GetRecent(string itemTag, [FromQuery] IDictionary<string, string> query, [FromServices] FilterPobularityService popularityService)
        {
            List<AuctionPreview> preview = await GetRecentFor(itemTag, query, 1);
            var referrer = Request.Headers["Referer"].ToString();
            if (referrer?.Contains("sky.coflnet.com") ?? false)
                foreach (var item in query)
                {
                    popularityService.AddFilterUse(itemTag, item.Key);
                }
            if (preview.Count >= 12)
                return preview;
            preview = await GetRecentFor(itemTag, query, 14);
            if (preview.Count >= 12 || query.Count > 2)
                return preview;
            preview = await GetRecentFor(itemTag, query, 90);
            return preview;
        }

        private async Task<List<AuctionPreview>> GetRecentFor(string itemTag, IDictionary<string, string> query, int days)
        {
            try
            {
                var minTime = DateTime.Now.Subtract(TimeSpan.FromDays(days));
                var itemId = itemDetails.GetItemIdForTag(itemTag);
                var baseSelect = context.Auctions
                            .Where(a => a.ItemId == itemId && a.End < DateTime.Now && a.End > minTime)
                            .OrderByDescending(a => a.End);
                var preview = await ToPreview(query, itemId, baseSelect);
                return preview;
            }
            catch (Exception e)
            {
                if (e.Message.Contains("max_statement_time exceeded"))
                    throw new CoflnetException("timeout", "The query took to long to execute, please try again with a smaller time frame");
                throw;
            }
        }

        /// <summary>
        /// Longer time overview of auctions.
        /// Premium plus can search any date, premium only if EndAfter is within the last 30 days (older: premplus_required).
        /// Every other user gets premplus_required. Pages above 10 need premium plus (max_page_exceeded).
        /// </summary>
        /// <param name="itemTag"></param>
        /// <param name="query">Item filters, has to contain EndAfter and EndBefore (unix timestamp in seconds).
        /// With premium these two names must not be repeated in another spelling (invalid_params).</param>
        /// <param name="cache"></param>
        /// <returns></returns>
        /// <exception cref="CoflnetException"></exception>
        [Route("auctions/tag/{itemTag}/archive/overview")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<ArchiveResponse> GetArchived(string itemTag, [FromQuery] IDictionary<string, string> query, [FromServices] IMemoryCache cache = null)
        {
            var hasPremiumPlus = await AssertArchiveAccess(query);
            if (!hasPremiumPlus && GetPage(query) > MaxPageWithoutPremiumPlus) // has to run before the cache, it may hold a page loaded for premium plus
                throw MaxPageExceeded();
            return await cache.GetOrCreateShared(SharedResultCache.Key("archive-overview", query, itemTag),
                        TimeSpan.FromSeconds(120), () => LoadArchived(itemTag, query));
        }

        private async Task<ArchiveResponse> LoadArchived(string itemTag, IDictionary<string, string> query)
        {
            await Task.Delay(2000); // soft ratelimit for db
            List<AuctionPreview> preview = await GetRecentFor(itemTag, query, 1500);
            return new ArchiveResponse()
            {
                Auctions = preview,
                queryStatus = ArchiveResponse.QueryStatus.Success // from the main db there are only full answers
            };
        }

        /// <summary>
        /// The access rule of the archive search and export: premium plus has no date limit, premium only covers the last days.
        /// Premium plus is checked first because owning it doesn't have to include the premium product.
        /// </summary>
        /// <returns>true with premium plus, false with premium</returns>
        private async Task<bool> AssertArchiveAccess(IDictionary<string, string> query)
        {
            if (await premiumTierService.HasPremiumPlus(this))
            {
                AssertArchiveQuery(query);
                return true;
            }
            if (!await premiumTierService.HasPremium(this))
                throw new CoflnetException("premplus_required",
                           $"Sorry but you need to be a premium plus member to access this data (premium covers the last {PremiumArchiveDays} days), Authorization header with google/account token");
            AssertArchiveQuery(query);
            AssertUnambiguousDates(query);
            AssertWithinPremiumArchive(long.Parse(query["EndAfter"]));
            return false;
        }

        /// <summary>Filter names are matched ignoring case further down, so only the exact, checked keys may be present</summary>
        private static void AssertUnambiguousDates(IDictionary<string, string> query)
        {
            if (query.Keys.Any(k => IsOtherSpelling(k, "EndAfter") || IsOtherSpelling(k, "EndBefore")))
                throw new CoflnetException("invalid_params", "Please provide EndAfter and EndBefore only once and in exactly this spelling");
        }

        private static bool IsOtherSpelling(string key, string name)
            => key != name && key.Trim().Equals(name, StringComparison.OrdinalIgnoreCase);

        private void AssertWithinPremiumArchive(long endAfter)
        {
            var oldestAllowed = time.GetUtcNow() - TimeSpan.FromDays(PremiumArchiveDays) - PremiumArchiveTolerance;
            if (endAfter < oldestAllowed.ToUnixTimeSeconds())
                throw new CoflnetException("premplus_required",
                           $"Premium covers the last {PremiumArchiveDays} days, you need premium plus to access older data");
        }

        private static void AssertArchiveQuery(IDictionary<string, string> query)
        {
            if (query == null || !query.ContainsKey("EndAfter") || !query.ContainsKey("EndBefore"))
                throw new CoflnetException("missing_params", "Please provide EndAfter and EndBefore filters in query");
            if (!long.TryParse(query["EndAfter"], out var after) || !long.TryParse(query["EndBefore"], out var before))
                throw new CoflnetException("invalid_params", "Please provide valid dates in EndAfter and EndBefore filters in query (unix timestamp in seconds)");
            if (after > before)
                throw new CoflnetException("invalid_params", "EndAfter must be before EndBefore (lower unix timestamp)");
        }
        /// <summary>
        /// Request an export of auction data to discord webhook
        /// Export can contain contact details and inventory checks, access will be revoked if missuse is reported.
        /// Premium plus can export any date, premium only if EndAfter is within the last 30 days (older: premplus_required).
        /// Every other user gets premplus_required.
        /// </summary>
        /// <param name="itemTag"></param>
        /// <param name="request">The filters have to contain EndAfter and EndBefore (unix timestamp in seconds).
        /// With premium these two names must not be repeated in another spelling (invalid_params).</param>
        /// <returns></returns>
        /// <exception cref="CoflnetException"></exception>
        [Route("auctions/tag/{itemTag}/archive/export")]
        [HttpPost]
        public async Task<ArchiveExportSummary> RequestExport(string itemTag, [FromBody] ExportRequestCreate request)
        {
            await AssertArchiveAccess(request.Filters);
            var mapped = mapper.Map<Auctions.Client.Model.ExportRequest>(request);
            mapped.ItemTag = itemTag;
            mapped.Columns = request.FullAuctions ? new List<string> { ArchiveExportSummary.FullColumnsPreset } : null;
            var user = await premiumTierService.GetUserOrDefault(this);
            mapped.ByEmail = user.Email;
            return ArchiveExportSummary.From(await FromExportService(() => exportApi.ExportPostAsync(mapped)));
        }

        /// <summary>
        /// The archive exports of the signed-in user, newest first: waiting and running ones, and finished ones for 7 days, with a download
        /// link while the file is available. Needs a login, no premium (an export stays downloadable after premium ran out).
        /// </summary>
        /// <returns></returns>
        /// <exception cref="CoflnetException">not_logged_in</exception>
        [Route("auctions/archive/exports")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<List<ArchiveExportSummary>> GetArchiveExports()
        {
            var user = await RequireUser("see your exports");
            var jobs = await FromExportService(() => exportApi.ExportJobsEmailGetAsync(user.Email));
            return ArchiveExportSummary.Visible(jobs, time.GetUtcNow().UtcDateTime);
        }

        /// <summary>
        /// Stops a waiting or running archive export of the signed-in user.
        /// </summary>
        /// <param name="jobId">Id of the export</param>
        /// <returns></returns>
        /// <exception cref="CoflnetException">not_logged_in, or not_found / not_abortable from the export service</exception>
        [Route("auctions/archive/exports/{jobId:guid}/abort")]
        [HttpPost]
        public async Task AbortArchiveExport(Guid jobId)
        {
            var user = await RequireUser("stop an export");
            await FromExportService(async () =>
            {
                await exportApi.ExportJobsEmailJobIdAbortPostAsync(user.Email, jobId);
                return true;
            });
        }

        /// <summary>
        /// Rejections of the export service (too_many_exports, invalid_filter, not_found ...) become a <see cref="CoflnetException"/>,
        /// so the user gets a 400 with the service's slug and message instead of an internal error.
        /// </summary>
        internal static async Task<T> FromExportService<T>(Func<Task<T>> call)
        {
            try
            {
                return await call();
            }
            catch (Auctions.Client.Client.ApiException e) when (e.ErrorCode is >= 400 and < 500 && ReadServiceError(e.ErrorContent) is { } error)
            {
                throw new CoflnetException(error.slug, error.message);
            }
        }

        internal static (string slug, string message)? ReadServiceError(object content)
        {
            try
            {
                var body = Newtonsoft.Json.Linq.JObject.Parse(content?.ToString() ?? "");
                var slug = body.GetValue("slug", StringComparison.OrdinalIgnoreCase)?.ToString();
                if (string.IsNullOrWhiteSpace(slug))
                    return null;
                return (slug, body.GetValue("message", StringComparison.OrdinalIgnoreCase)?.ToString() ?? slug);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private async Task<GoogleUser> RequireUser(string action)
        {
            var user = await premiumTierService.GetUserOrDefault(this);
            if (string.IsNullOrEmpty(user?.Email))
                throw new CoflnetException("not_logged_in", $"Please log in to {action}");
            return user;
        }

        /// <summary>
        /// Gets a preview of active auctions useful in overviews, available orderBy options 
        /// HIGHEST_PRICE, LOWEST_PRICE (default), ENDING_SOON
        /// </summary>
        /// <param name="itemTag">The itemTag to get auctions for</param>
        /// <param name="query"></param>
        /// <returns></returns>
        [Route("auctions/tag/{itemTag}/active/overview")]
        [HttpGet]
        [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = ["*"])]
        public async Task<List<AuctionPreview>> GetActive(string itemTag, [FromQuery] IDictionary<string, string> query)
        {
            var filter = new Dictionary<string, string>(query, StringComparer.OrdinalIgnoreCase);
            var itemId = itemDetails.GetItemIdForTag(itemTag);
            var order = ActiveItemSearchQuery.SortOrder.LOWEST_PRICE;
            if (filter.ContainsKey("orderBy"))
            {
                Enum.TryParse<ActiveItemSearchQuery.SortOrder>(filter["orderBy"], out order);
                filter.Remove("orderBy");
            }
            var baseSelect = context.Auctions
                                        .Where(a => a.ItemId == itemId && a.End > DateTime.Now);//.OrderByDescending(a => a.End);
            var orderedSelect = order switch
            {
                ActiveItemSearchQuery.SortOrder.ENDING_SOON => baseSelect.OrderBy(b => b.End),
                ActiveItemSearchQuery.SortOrder.HIGHEST_PRICE => baseSelect.OrderByDescending(a => a.HighestBidAmount == 0 ? a.StartingBid : a.HighestBidAmount),
                _ => baseSelect.OrderBy(a => a.HighestBidAmount == 0 ? a.StartingBid : a.HighestBidAmount)
            };
            return await ToPreview(filter, itemId, orderedSelect);
        }

        private async Task RequirePremiumPlusForDeepPages()
        {
            if (!await premiumTierService.HasPremiumPlus(this))
                throw MaxPageExceeded();
            this.DisableResponseCaching();
        }

        private static CoflnetException MaxPageExceeded()
            => new("max_page_exceeded", $"Sorry you are only allowed to query {MaxPageWithoutPremiumPlus} pages");

        private static int GetPage(IDictionary<string, string> query)
            => query.TryGetValue("page", out var value) && int.TryParse(value, out var page) ? page : 0;

        private async Task<List<AuctionPreview>> ToPreview(IDictionary<string, string> query, int itemId, IOrderedQueryable<SaveAuction> baseSelect)
        {
            var filter = new Dictionary<string, string>(query);
            var page = GetPage(filter);
            filter.Remove("page");
            if (page > MaxPageWithoutPremiumPlus)
                await RequirePremiumPlusForDeepPages();
            filter["ItemId"] = itemId.ToString();
            var pageSize = 12;
            var select = fe.AddFilters(baseSelect, filter)
                        .Skip(page * pageSize)
                        .Take(pageSize);

            var result = await select.ToListAsync();
            var names = await playerNameService.GetNames(result.Select(a => a.AuctioneerId).ToList());
            if (names == null)
                names = new Dictionary<string, string>();
            return result.Select(a => new AuctionPreview()
            {
                End = a.End,
                Price = a.HighestBidAmount == 0 ? a.StartingBid : a.HighestBidAmount,
                Seller = a.AuctioneerId,
                Uuid = a.Uuid,
                PlayerName = names.GetValueOrDefault(a.AuctioneerId)
            }).ToList();
        }

        /// <summary>
        /// Gets all recorded past sells of an item with a specific uuid
        /// meant for dupe detection
        /// </summary>
        /// <param name="uid">The Item uuid or just uid</param>
        /// <returns></returns>
        [Route("auctions/uid/{uid}/sold")]
        [HttpGet]
        [ResponseCache(Duration = 600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<ItemSell>> GetUidHistory(string uid)
        {
            var numericId = GetUidFromString(uid);
            var uidKey = fe.NbtInstance.GetKeyId("uid");
            var heldItemUuidKey = fe.NbtInstance.GetKeyId("heldItemUuid");
            var result = await context.Auctions
                        .Where(a => a.NBTLookup.Where(l => (l.KeyId == uidKey || l.KeyId == heldItemUuidKey) && l.Value == numericId).Any())
                        .Where(a => a.HighestBidAmount > 0)
                        .Select(a => new
                        {
                            a.AuctioneerId,
                            a.Tag,
                            a.HighestBidAmount,
                            a.Uuid,
                            a.End,
                            Buyer = a.Bids.OrderByDescending(b => b.Amount).Select(b => b.Bidder).FirstOrDefault()
                        })
                        .AsSplitQuery()
                        .ToListAsync();

            return result.Select(i => new ItemSell()
            {
                Buyer = i.Buyer,
                Seller = i.AuctioneerId,
                Timestamp = i.End,
                Uuid = i.Uuid,
                ItemTag = i.Tag,
                HighestBid = i.HighestBidAmount
            });
        }
        /// <summary>
        /// Gets all recorded past sells of a batch of items by uuid
        /// meant for dupe detection of whole inventories
        /// </summary>
        /// <param name="request">The Item uuid or just uid</param>
        /// <returns></returns>
        [Route("auctions/uids/sold")]
        [HttpPost]
        [ResponseCache(Duration = 600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<Dictionary<string, IEnumerable<ItemSell>>> GetUidsHistory([FromBody] InventoryBatchLookup request)
        {
            var limit = 120;
            if (request.Uuids.Length > limit)
                throw new CoflnetException("to_many_uuid", $"Please do batch lookups on no more than {limit} uuids at a time");
            var numericIds = request.Uuids.GroupBy(id => id).Select(ids => ids.First()).ToDictionary(uid => GetUidFromString(uid));
            var key = fe.NbtInstance.GetKeyId("uid");
            var maxEnd = DateTime.UtcNow + TimeSpan.FromMinutes(2);
            var result = await context.Auctions
                        .Where(a => a.NBTLookup.Where(l => l.KeyId == key && numericIds.Keys.Contains(l.Value)).Any() && a.End < maxEnd)
                        .Where(a => a.HighestBidAmount > 0)
                        .Select(a => new
                        {
                            a.AuctioneerId,
                            a.Uuid,
                            a.End,
                            Buyer = a.Bids.OrderByDescending(b => b.Amount).Select(b => b.Bidder).FirstOrDefault(),
                            uid = a.NBTLookup.Where(l => l.KeyId == key).Select(l => l.Value).FirstOrDefault(),
                            a.HighestBidAmount
                        })
                        .AsSplitQuery()
                        .ToListAsync();

            var sells = result.GroupBy(i => i.uid).ToDictionary(i => numericIds[i.Key], items => items.Select(i => new ItemSell()
            {
                Buyer = i.Buyer,
                Seller = i.AuctioneerId,
                Timestamp = i.End,
                Uuid = i.Uuid,
                HighestBid = i.HighestBidAmount
            }));
            var defaultVal = new ItemSell[0];
            return numericIds.ToDictionary(id => id.Value, id => sells.GetValueOrDefault(id.Value, defaultVal));
        }

        /// <summary>
        /// Checks an array of item uuids if they are active on the ah
        /// </summary>
        /// <param name="uuids">The list of uuids to check</param>
        /// <returns>A list of found uuids with active auctions</returns>
        [Route("auctions/active/uuid")]
        [HttpPost]
        [ResponseCache(Duration = 1800, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<string>> CheckIfIdsActive([FromBody] List<string> uuids)
        {
            var key = fe.NbtInstance.GetKeyId("uid");
            var uIds = uuids.Select(u =>
            {
                return GetUidFromString(u);
            }).ToHashSet();
            var lookups = context.NBTLookups.Where(l => l.KeyId == key && uIds.Contains(l.Value)).Select(l => l.AuctionId);

            var result = await context.Auctions
                        .Where(a => context.NBTLookups.Where(l => l.KeyId == key && uIds.Contains(l.Value)).Select(l => l.AuctionId).Contains(a.Id) && a.End > DateTime.Now)
                        .Include(a => a.NBTLookup)
                        .Select(a => a.NBTLookup.Where(l => l.KeyId == key).Select(l => l.Value).FirstOrDefault()).ToListAsync();
            var endings = result.Select(id => id.ToString("x")).ToHashSet();
            return uuids.Where(id => endings.Contains(id.Substring(id.Length - 12)));
        }

        private static long GetUidFromString(string u)
        {
            if (u.Length < 12)
                throw new CoflnetException("invalid_uuid", "One or more passed uuids are invalid (too short)");
            return NBT.UidToLong(u.Substring(u.Length - 12));
        }

        /// <summary>
        /// Get items that are in low supply. Requires an account token with Premium or Premium+.
        /// </summary>
        [Route("auctions/supply/low")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        [ProducesResponseType(typeof(List<SupplyElement>), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status403Forbidden)]
        public async Task<ActionResult<List<SupplyElement>>> GetLowSupply([FromServices] IMemoryCache cache)
        {
            try
            {
                var (user, tier) = await premiumTierService.GetUserAndTier(this);
                if (user == null)
                    return Unauthorized(new ErrorResponse { Slug = "login_required", Message = "Sign in to view low-supply items." });
                if (tier is not ("premium" or "premium_plus"))
                    return StatusCode(StatusCodes.Status403Forbidden,
                        new ErrorResponse { Slug = "premium_required", Message = "Low-supply items require Premium or Premium+." });
            }
            catch (CoflnetException ex) when (ex.Slug == "invalid_token")
            {
                return Unauthorized(new ErrorResponse { Slug = ex.Slug, Message = ex.Message });
            }

            return await cache.GetOrCreateShared("low-supply", TimeSpan.FromMinutes(1), LoadLowSupply);
        }

        private async Task<List<SupplyElement>> LoadLowSupply()
        {
            var lowSupply = await IndexerClient.LowSupply();
            var candidates = lowSupply.Where(s => s.Value > 2).Select(s => (tag: s.Key, supply: (long)s.Value));
            return await BuildSupplyElements(candidates);
        }

        private const int SupplyLookupConcurrency = 16;
        private static readonly TimeSpan SupplyLookupTimeout = TimeSpan.FromSeconds(3);

        /// <summary>Loads the lowest bin of an item in its own scope (a DbContext can't be shared between tasks), replaceable for tests</summary>
        internal Func<IServiceProvider, string, CancellationToken, Task<(long cost, string uuid, long slbin)>> LowestBinLookup =
            (services, tag, token) => services.GetRequiredService<PricesService>().GetLowestBinData(tag, null, token);

        internal async Task<List<SupplyElement>> BuildSupplyElements(IEnumerable<(string tag, long supply)> candidates)
        {
            var list = candidates.ToList();
            var elements = new SupplyElement[list.Count];
            // bounded so the lookups can't exhaust the database connection pool
            await Parallel.ForEachAsync(Enumerable.Range(0, list.Count),
                new ParallelOptions { MaxDegreeOfParallelism = SupplyLookupConcurrency },
                async (i, _) => elements[i] = await TryBuildSupplyElement(list[i].tag, list[i].supply));
            var result = elements.Where(e => e != null).ToList();
            WarnIfMostFailed(list.Count, result.Count);
            return result;
        }

        private void WarnIfMostFailed(int total, int succeeded)
        {
            var failed = total - succeeded;
            if (failed * 2 > total)
                logger.LogWarning("Low supply page: {failed} of {total} candidates were skipped", failed, total);
        }

        private async Task<SupplyElement> TryBuildSupplyElement(string tag, long supply)
        {
            try
            {
                using var scope = factory.CreateScope();
                var data = await scope.ServiceProvider.GetRequiredService<Client.Api.IPricesApi>().ApiItemPriceItemTagGetAsync(tag);
                if (data.Median < 1_000_000 && data.Volume > 0)
                    return null;

                using var timeout = new CancellationTokenSource(SupplyLookupTimeout);
                var lbin = await LowestBinLookup(scope.ServiceProvider, tag, timeout.Token);
                return new SupplyElement()
                {
                    Supply = supply,
                    Tag = tag,
                    Median = data.Median,
                    LbinData = new BinResponse(lbin.cost, lbin.uuid, lbin.slbin),
                    Volume = data.Volume
                };
            }
            catch (Exception e)
            {
                // a single item without price data is not worth an error, the page works without it
                logger.LogDebug(e, "getting price data for low supply item {tag}", tag);
                return null;
            }
        }

        /*
                /// <summary>
                /// Get recently sold auctions
                /// </summary>
                /// <returns></returns>
                [Route("auctions/sold/recent")]
                [HttpGet]
                [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
                public async Task<List<AuctionPreview>> SoldRecent(string itemTag, [FromQuery] IDictionary<string, string> query)
                {
                    var itemId = itemDetails.GetItemIdForTag(itemTag);
                    var filter = new Dictionary<string, string>(query);
                    int page = 0;
                    if (filter.ContainsKey("page"))
                    {
                        int.TryParse(filter["page"], out page);
                        filter.Remove("page");
                    }
                    filter["ItemId"] = itemId.ToString();
                    var pageSize = 20;
                    var select = fe.AddFilters(context.Auctions
                                .Where(a => a.ItemId == itemId && a.End > DateTime.Now && a.HighestBidAmount == 0 && a.Bin), filter)
                                .Include(a => a.Enchantments)
                                .Include(a => a.NbtData)
                                .OrderBy(a => a.StartingBid)
                                .Skip(page * pageSize)
                                .Take(pageSize);

                    var result = select
                                .OrderByDescending(a => a.End).Take(pageSize).Select(a => new
                                {
                                    a.End,
                                    Price = a.HighestBidAmount,
                                    a.AuctioneerId,
                                    a.Uuid
                                }).ToList();
                    return result.Select(async a => new AuctionPreview()
                    {
                        End = a.End,
                        Price = a.Price,
                        Seller = a.AuctioneerId,
                        Uuid = a.Uuid,
                        PlayerName = await PlayerSearch.Instance.GetNameWithCacheAsync(a.AuctioneerId)
                    }).Select(a => a.Result).ToList();
                }
        */
    }
}

