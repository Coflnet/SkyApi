using Coflnet.Sky.Api.Helper;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Sky.Api.Models;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Filter;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.PlayerState.Client.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Caching.Memory;
using Coflnet.Sky.Core.Archive;

namespace Coflnet.Sky.Api.Controller
{
    /// <summary>
    /// The playerController handles all player related endpoints.
    /// </summary>
    [ApiController]
    [Route("api/player")]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "apiKey" })]
    public class PlayerController : ControllerBase
    {
        const int pageSize = 10;
        HypixelContext context;
        private FilterEngine filterEngine;
        private PlayerNameService playerNameApi;
        private IPlayerStateApi playerStateApi;
        private ItemDetails itemDetails;
        private readonly GoogletokenService googletokenService;
        private readonly McConnect.Api.IConnectApi connectApi;
        private readonly IArchivedAuctionsReader archive;
        private readonly ILogger<PlayerController> logger;

        /// <summary>
        /// Creates a new instance of <see cref="PlayerController"/>
        /// </summary>
        /// <param name="context"></param>
        /// <param name="filterEngine"></param>
        /// <param name="playerNameApi"></param>
        /// <param name="itemDetails"></param>
        /// <param name="playerStateApi"></param>
        /// <param name="googletokenService"></param>
        /// <param name="connectApi"></param>
        /// <param name="archive">Reader for auctions that only exist in the auction archive (null: MariaDB only)</param>
        /// <param name="logger">Logger for archive fallback failures</param>
        public PlayerController(HypixelContext context, FilterEngine filterEngine, PlayerNameService playerNameApi, ItemDetails itemDetails, IPlayerStateApi playerStateApi, GoogletokenService googletokenService, McConnect.Api.IConnectApi connectApi, IArchivedAuctionsReader archive = null, ILogger<PlayerController> logger = null)
        {
            this.archive = archive;
            this.logger = logger;
            this.context = context;
            this.filterEngine = filterEngine;
            this.playerNameApi = playerNameApi;
            this.itemDetails = itemDetails;
            this.playerStateApi = playerStateApi;
            this.googletokenService = googletokenService;
            this.connectApi = connectApi;
        }


        /// <summary>
        /// The last 10 bids (with auction) a player did
        /// </summary>
        /// <param name="playerUuid">The uuid of the player</param>
        /// <param name="page">Page of auctions (another 10)</param>
        /// <param name="filters"></param>
        /// <returns></returns>
        [Route("{playerUuid}/bids")]
        [HttpGet]
        [ResponseCache(Duration = 10, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
        public async Task<List<BidResult>> GetPlayerBids(string playerUuid, int page = 0, [FromQuery] Dictionary<string, string> filters = null)
        {
            AssertUuid(playerUuid);
            var offset = pageSize * page;
            var baseSelect = context.Bids.Where(b => b.BidderId == context.Players.Where(p => p.UuId == playerUuid).Select(p => p.Id).FirstOrDefault() && b.BidderId != 0);
            filters ??= new();
            filters.Remove("page");
            if (filters.TryGetValue("tag", out string itemTag))
            {
                int itemId = ExtractItemIdFromFilter(filters, itemTag);
                baseSelect = baseSelect.Where(b => b.Auction.ItemId == itemId);
            }
            if (filters.Count > 0)
            {
                var expression = filterEngine.GetMatchExpression(filters, true);
                baseSelect = baseSelect.Select(b => b.Auction).Where(expression).Select(a => a.Bids.FirstOrDefault());
            }
            //.Include (p => p.Auction)
            var playerBids = await baseSelect.OrderByDescending(auction => auction.Id).Skip(offset)
                        .Take(pageSize).Select(b => new
                        {
                            b.Auction.Uuid,
                            b.Auction.ItemName,
                            b.Auction.Tag,
                            HighestBidAmount = (long?)b.Auction.HighestBidAmount,
                            End = (DateTime?)b.Auction.End,
                            Amount = (long?)b.Amount,
                            StartingBid = (long?)b.Auction.StartingBid,
                            Bin = (bool?)b.Auction.Bin

                        }).GroupBy(b => b.Uuid)
                    .Select(bid => new
                    {
                        bid.Key,
                        Amount = bid.Max(b => b.Amount),
                        HighestBid = bid.Max(b => b.HighestBidAmount),
                        ItemName = bid.Max(b => b.ItemName),
                        Tag = bid.Max(b => b.Tag),
                        HighestOwnBid = bid.Max(b => b.Amount),
                        End = bid.Max(b => b.End),
                        StartBid = bid.Max(b => b.StartingBid),
                        Bin = bid.Max(b => b.Bin)
                    })
                    .ToListAsync();

            var aggregatedBids = playerBids
                        .Select(b => new BidResult()
                        {
                            HighestBid = (b.HighestBid ?? 0) == 0 && (b.Bin ?? false) ? (b.HighestOwnBid ?? 0) : (b.HighestBid ?? 0),
                            AuctionId = b.Key,
                            End = b.End ?? DateTime.MinValue,
                            HighestOwnBid = b.HighestOwnBid ?? 0,
                            ItemName = b.ItemName,
                            Tag = b.Tag,
                            StartingBid = b.StartBid ?? 0,
                            Bin = b.Bin ?? false
                        })
                        .OrderByDescending(b => b.End)
                        .ToList();
            return aggregatedBids;
        }

        /// <summary>
        /// The last 10 auctions a player created
        /// </summary>
        /// <param name="playerUuid">The uuid of the player</param>
        /// <param name="page">Page of auctions (another 10)</param>
        /// <param name="filters"></param>
        /// <returns></returns>
        [Route("{playerUuid}/auctions")]
        [HttpGet]
        [ResponseCache(Duration = 10, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "*" })]
        public async Task<List<AuctionResult>> GetPlayerAuctions(string playerUuid, int page = 0, [FromQuery] Dictionary<string, string> filters = null)
        {
            AssertUuid(playerUuid);
            var offset = pageSize * page;
            filters?.Remove("page");
            var baseSelect = context.Auctions
                        .Where(a => a.SellerId == context.Players.Where(p => p.UuId == playerUuid).Select(p => p.Id).FirstOrDefault() && a.SellerId != 0);
            if (filters?.TryGetValue("tag", out string itemTag) ?? false)
            {
                int itemId = ExtractItemIdFromFilter(filters, itemTag);
                baseSelect = baseSelect.Where(a => a.ItemId == itemId);
            }
            if (filters != null && filters.Count > 0)
            {
                var expression = filterEngine.GetMatchExpression(filters, true);
                baseSelect = baseSelect.Where(expression);
            }
            var hasFilters = filters != null && filters.Count > 0;
            if (page < 30)
            {
                var auctions = await baseSelect.OrderByDescending(a => a.Id).Take(300).ToListAsync();
                var sorted = auctions.OrderByDescending(a => a.End).ToList();
                var results = sorted.Skip(offset).Take(pageSize).Select(a => new AuctionResult(a)).ToList();
                // fewer than 300 rows means MariaDB has no more: older auctions (months deleted from MariaDB) continue in the archive
                if (results.Count < pageSize && auctions.Count < 300 && !hasFilters)
                    results.AddRange(await GetArchivedContinuationAsync(playerUuid, Math.Max(0, offset - sorted.Count), pageSize - results.Count));
                return results;
            }
            var batch = await baseSelect
                        .OrderByDescending(a => a.Id)
                        .Skip(offset)
                        .Take(pageSize)
                        .ToListAsync();

            var page2 = batch.OrderByDescending(a => a.End)
                    .Select(a => new AuctionResult(a))
                    .ToList();
            if (page2.Count < pageSize && !hasFilters)
            {
                var dbTotal = batch.Count > 0 ? offset + batch.Count : await baseSelect.CountAsync();
                page2.AddRange(await GetArchivedContinuationAsync(playerUuid, Math.Max(0, offset - dbTotal), pageSize - page2.Count));
            }
            return page2;
        }

        /// <summary>
        /// Auctions of the player that are only in the auction archive (not in MariaDB any more), after skipping <paramref name="skip"/> of them.
        /// Filters can not be applied to archived rows, so filtered requests stay MariaDB-only (documented degradation).
        /// </summary>
        private async Task<List<AuctionResult>> GetArchivedContinuationAsync(string playerUuid, long skip, int take)
        {
            if (archive?.Options.Enabled != true)
                return new List<AuctionResult>();
            var sellerId = await context.Players.Where(p => p.UuId == playerUuid).Select(p => p.Id).FirstOrDefaultAsync();
            var archived = await ArchivedPlayerAuctions.TryCollectForPageAsync(archive, InMariaDbAsync, sellerId, skip, take, logger, HttpContext?.RequestAborted ?? default);
            return archived.Select(ArchivedPlayerAuctions.ToAuctionResult).ToList();
        }

        private async Task<HashSet<long>> InMariaDbAsync(IReadOnlyCollection<long> uids)
        {
            var list = uids.ToList();
            return (await context.Auctions.Where(a => list.Contains(a.UId)).Select(a => a.UId).ToListAsync()).ToHashSet();
        }

        /// <summary>
        /// Export all recorded auctions for the specified player as JSON.
        /// The authenticated caller must have that player verified (connected via mod).
        /// </summary>
        /// <param name="playerUuid">The uuid of the player</param>
        /// <returns>All available auctions for the verified player</returns>
        [Route("{playerUuid}/auctions/export")]
        [HttpGet]
        [Authorize]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<List<SoldAuction>> ExportPlayerAuctions(string playerUuid)
        {
            AssertUuid(playerUuid);
            var user = await googletokenService.GetUserWithToken(this);
            var verifiedUuid = await GetVerifiedPlayerUuid(user);
            if (!string.Equals(verifiedUuid, playerUuid, StringComparison.OrdinalIgnoreCase))
                throw new CoflnetException("not_verified_for_player", "You can only export auctions for your verified minecraft account");

            var auctions = await context.Auctions
                        .AsNoTracking()
                        .Where(a => a.AuctioneerId == playerUuid)
                        .Include(a => a.Enchantments)
                        .Include(a => a.NbtData)
                        .OrderByDescending(a => a.End)
                        .ToListAsync();

            var exported = auctions.Select(a => new SoldAuction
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
            if (archive?.Options.Enabled != true)
                return exported;
            var archived = await GetArchivedForExportAsync(playerUuid);
            exported.AddRange(archived.Select(a => ArchivedPlayerAuctions.ToSoldAuction(a, playerUuid)));
            return exported.OrderByDescending(a => a.End).ToList();
        }

        /// <summary>
        /// Months already deleted from MariaDB only exist in the archive (every page, bounded by the page cap). A failing page is not hidden:
        /// a short export would look complete, so the request fails with <c>archive_unavailable</c> and the caller retries.
        /// Hitting the page cap while the archive reports more rows fails the same way with <c>archive_export_truncated</c>
        /// (the export format has no truncation marker; the error middleware answers CoflnetException with HTTP 400).
        /// </summary>
        private async Task<List<ArchivedAuctionDto>> GetArchivedForExportAsync(string playerUuid)
        {
            var sellerId = await context.Players.Where(p => p.UuId == playerUuid).Select(p => p.Id).FirstOrDefaultAsync();
            try
            {
                return await ArchivedPlayerAuctions.CollectAsync(archive, InMariaDbAsync, sellerId, 0, int.MaxValue, ExportMaxPages, archive.Options.ExportTimeout, HttpContext?.RequestAborted ?? default, failOnTruncation: true);
            }
            catch (ArchiveTruncatedException ex)
            {
                logger?.LogWarning(ex, "Archive export of player {PlayerUuid} hit the page cap", playerUuid);
                throw new CoflnetException("archive_export_truncated", "The player has more archived auctions than one export can contain, the export would be incomplete.");
            }
            catch (ArchiveReadException ex)
            {
                logger?.LogWarning(ex, "Archive read failed during export of player {PlayerUuid}", playerUuid);
                throw new CoflnetException("archive_unavailable", "Older auctions could not be loaded from the archive, the export would be incomplete. Please try again later.");
            }
        }

        /// <summary>Archive pages (1000 auctions each) read for one export.</summary>
        internal const int ExportMaxPages = 200;

        private int ExtractItemIdFromFilter(Dictionary<string, string> filters, string itemTag)
        {
            var itemId = itemDetails.GetItemIdForTag(itemTag);
            filters["ItemId"] = itemId.ToString();
            filters.Remove("tag");
            return itemId;
        }

        /// <summary>
        /// The name for a given uuid
        /// </summary>
        /// <param name="playerUuid">The uuid of the player</param>
        /// <returns></returns>
        [Route("{playerUuid}/name")]
        [HttpGet]
        [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<string> GetPlayerName(string playerUuid)
        {
            AssertUuid(playerUuid);
            try
            {
                return await playerNameApi.GetName(playerUuid) ?? "unknown!";
            }
            catch (Exception e)
            {
                Console.WriteLine("Error fetching player name for uuid " + playerUuid + ": " + e);
                
                return "unknown!";
            }
        }

        /// <summary>
        /// Batch name retrieval
        /// </summary>
        /// <param name="playerUuids"></param>
        /// <returns></returns>
        /// <exception cref="CoflnetException"></exception>
        [Route("names")]
        [HttpPost]
        public async Task<Dictionary<string, string>> GetPlayerNames([FromBody] List<string> playerUuids)
        {
            if (playerUuids.Count > 100)
                throw new CoflnetException("too_many_uuids", "You can only request the names for 100 uuids at once. Please make two requests.");
            return await playerNameApi.GetNames(playerUuids);
        }


        /// <summary>
        /// The name for a given uuid
        /// </summary>
        /// <param name="playerUuid">The uuid of the player</param>
        /// <returns></returns>
        [Route("{playerUuid}/name")]
        [HttpPost]
        [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<string> UpdateName(string playerUuid, [FromServices] IMemoryCache cache)
        {
            if (!Guid.TryParseExact(playerUuid, "N", out var player))
                throw new CoflnetException("invalid_uuid", "Expected a Minecraft account UUID.");
            return await cache.GetOrCreateShared($"name-update:{player:N}", TimeSpan.FromMinutes(1), async () =>
            {
                var response = await IndexerClient.TriggerNameUpdate(player.ToString("N"));
                if (!response.IsSuccessful)
                    throw new CoflnetException("update_failed", "Unable to refresh the name. Please try again later.");
                return "ok";
            });
        }

        private static void AssertUuid(string playerUuid)
        {
            if (playerUuid.Length != 32)
                throw new CoflnetException("invalid_uuid", "The provided string does not seem to be a valid minecraft account uuid.");
        }

        private Task<string> GetVerifiedPlayerUuid(GoogleUser user)
            => new VerifiedAccountResolver(connectApi).GetVerifiedUuid(user);


        /// <summary>
        /// Returns tracked Bazaar orders with live filled amounts and estimate flags
        /// </summary>
        /// <returns></returns>
        [Route("bazaar/orders")]
        [HttpGet]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<List<BazaarPlayerOrder>> GetPlayerOrders([FromServices] ApiKeyService keyService,
            [FromServices] BazaarUserOrders orders, string apiKey = null)
        {
            var keyInfo = await keyService.GetKeyInfo(this);
            return await orders.Get(keyInfo.UserId, keyInfo.MinecraftName);
        }

        /// <summary>
        /// Bazaar flips a player made while using our mod
        /// </summary>
        /// <param name="keyService"></param>
        /// <param name="profitApi"></param>
        /// <param name="apiKey">Key generated from /cofl api in game</param>
        /// <returns></returns>
        [Route("bazaar/flips")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<List<PlayerState.Client.Model.CompletedBazaarFlip>> GetPlayerBazaarFlips([FromServices] ApiKeyService keyService,[FromServices] IBazaarProfitApi profitApi, string apiKey = null)
        {
            var keyInfo = await keyService.GetKeyInfo(this);
            return await profitApi.BazaarProfitFlipsPlayerUuidGetAsync(Guid.Parse(keyInfo.MinecraftUuid));
        }
        /// <summary>
        /// Gives access to extracted player information like hotf, booster cookie expiry time, attribute levels etc.
        /// </summary>
        /// <returns></returns>
        [Route("extracted")]
        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<PlayerState.Client.Model.ExtractedInfo> GetPlayerSate([FromServices] ApiKeyService keyService, string apiKey = null)
        {
            var keyInfo = await keyService.GetKeyInfo(this);
            return (await playerStateApi.PlayerStatePlayerIdGetAsync(keyInfo.MinecraftUuid))?.ExtractedInfo;
        }
    }
}

