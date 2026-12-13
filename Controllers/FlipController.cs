using Coflnet.Sky.Api.Helper;
using Microsoft.Extensions.Caching.Memory;
using System.Collections.Generic;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Commands;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Coflnet.Leaderboard.Client.Model;
using Microsoft.Extensions.Logging;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using System.Linq;
using Coflnet.Sky.Api.Models.Bazaar;
using Coflnet.Sky.Items.Client.Api;
using Microsoft.AspNetCore.Authorization;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.Sniper.Client.Api;
using Microsoft.AspNetCore.Http;

namespace Coflnet.Sky.Api.Controller
{
    /// <summary>
    /// Endpoints for flips
    /// </summary>
    [ApiController]
    [Route("api/flip")]
    [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false)]
    public partial class FlipController : ControllerBase
    {
        private IConfiguration config;
        private TfmService tfm;
        private FlipTrackingService flipService;
        private ILogger<FlipController> logger;
        private PremiumTierService premiumTierService;
    private IBazaarFlipperApi bazaarFlipperApi;
    private IFleetApi fleetApi;
    private IItemsApi itemsApi;
    private IAttributeApi attributeApi;
        private static readonly Dictionary<string, int> TierOrder = new(StringComparer.OrdinalIgnoreCase)
        {
            ["COMMON"] = 0,
            ["UNCOMMON"] = 1,
            ["RARE"] = 2,
            ["EPIC"] = 3,
            ["LEGENDARY"] = 4,
            ["MYTHIC"] = 5,
            ["DIVINE"] = 6,
            ["SPECIAL"] = 7,
            ["VERY_SPECIAL"] = 8
        };

        /// <summary>
        /// Creates a new instance of <see cref="FlipController"/>
        /// </summary>
        /// <param name="config"></param>
        /// <param name="tfm"></param>
        /// <param name="flipService"></param>
        /// <param name="logger"></param>
        /// <param name="premiumTierService"></param>
    /// <param name="bazaarFlipperApi"></param>
    /// <param name="fleetApi"></param>
    /// <param name="itemsApi"></param>
    /// <param name="attributeApi"></param>
        public FlipController(IConfiguration config,
                              TfmService tfm,
                              FlipTrackingService flipService,
                              ILogger<FlipController> logger,
                              PremiumTierService premiumTierService,
                              IBazaarFlipperApi bazaarFlipperApi,
                              IFleetApi fleetApi,
                              IItemsApi itemsApi,
                              IAttributeApi attributeApi)
        {
            this.config = config;
            this.tfm = tfm;
            this.flipService = flipService;
            this.logger = logger;
            this.premiumTierService = premiumTierService;
            this.bazaarFlipperApi = bazaarFlipperApi;
            this.fleetApi = fleetApi;
            this.itemsApi = itemsApi;
            this.attributeApi = attributeApi;
        }

        /// <summary>
        /// The next time the hypixel auction api updates
        /// You should only look at the second part
        /// </summary>
        /// <returns></returns>
        [Route("update/when")]
        [HttpGet]
        [ProducesResponseType(typeof(DateTime), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult<DateTime>> GetFlipTime([FromServices] FlipUpdateTimeService updateTime)
        {
            var next = await updateTime.GetNextUpdate(TimeSpan.FromSeconds(5), HttpContext.RequestAborted);
            if (next is not DateTime nextUpdate)
                return NoUpdateTimeYet();
            return nextUpdate;
        }

        private StatusCodeResult NoUpdateTimeYet()
        {
            // the class wide response cache would keep this answer for two minutes
            Response.Headers.CacheControl = "no-store";
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        /// <summary>
        /// Attribute-based craft flips
        /// </summary>
        /// <param name="sort">Optional sort key: profit, price, volume, age</param>
        [Route("attribute")]
        [HttpGet]
        [Authorize]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IEnumerable<AttributeFlip>> GetAttributeFlips(string sort = "profit", [FromServices] IMemoryCache cache = null)
        {
            if (!await premiumTierService.HasPremium(this))
                throw new CoflnetException("no_premium",
                    "Sorry this feature is only available for premium users.");
            return await cache.GetOrCreateShared("attribute-flips|" + sort?.ToLowerInvariant(), TimeSpan.FromSeconds(60), () => LoadAttributeFlips(sort));
        }

        private async Task<IEnumerable<AttributeFlip>> LoadAttributeFlips(string sort)
        {
            var itemNamesTask = itemsApi.ItemNamesGetAsync();
            var response = await attributeApi.ApiAttributeCraftsGetWithHttpInfoAsync();
            var flips = Newtonsoft.Json.JsonConvert.DeserializeObject<List<AttributeFlip>>(response.RawContent) ?? new List<AttributeFlip>();
            var names = (await itemNamesTask).ToDictionary(i => i.Tag, i => i.Name);

            for (int i = flips.Count - 1; i >= 0; i--)
            {
                var flip = flips[i];
                if (flip == null)
                {
                    flips.RemoveAt(i);
                    continue;
                }

                if (ShouldFilterPetFlip(flip))
                {
                    flips.RemoveAt(i);
                    continue;
                }

                flip.ItemName = BazaarUtils.GetSearchValue(flip.Tag, names.GetValueOrDefault(flip.Tag, flip.Tag));
            }

            var normalizedSort = sort?.ToLowerInvariant();
            return normalizedSort switch
            {
                "price" => flips.OrderByDescending(a => a.Target),
                "profit" or null or "" => flips.OrderByDescending(a => a.Target - a.EstimatedCraftingCost - a.AuctionPrice),
                "vol" or "volume" => flips.OrderByDescending(a => a.Volume),
                "age" => flips.OrderByDescending(a => a.FoundAt),
                _ => flips
            };
        }

        /// <summary>
        /// Spread based bazaar flips
        /// </summary>
        /// <returns></returns>
        [Route("bazaar/spread")]
        [HttpGet]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<SpreadFlip>> GetBazaarFlipper()
        {
            var flips = await bazaarFlipperApi.FlipsGetAsync();
            var names = (await itemsApi.ItemNamesGetAsync()).ToDictionary(i => i.Tag, i => i.Name);
            return flips.Select(f =>
            {
                if (!names.TryGetValue(f.ItemTag, out var itemName))
                {
                    logger.LogWarning("Item tag {ItemTag} not found in item names dictionary", f.ItemTag);
                    return null;
                }
                var profitmargin = f.BuyPrice / f.MedianBuyPrice;
                var isManipulated = profitmargin > 2 || profitmargin > 1.5 && f.BuyPrice > 7_500_000;
                return new SpreadFlip
                {
                    Flip = f,
                    ItemName = itemName,
                    IsManipulated = isManipulated
                };
            }).Where(f => f != null);
        }
        /// <summary>
        /// Spread based bazaar flips (top order to top order) with real time demand sorting
        /// </summary>
        /// <returns></returns>
        [Route("bazaar/spread/deemand")]
        [HttpGet]
        [Authorize]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None, Duration = 0)]
        public async Task<IEnumerable<DemandSpreadFlip>> GetDemandBazaarFlps()
        {
            if (!await premiumTierService.HasPremium(this))
            throw new CoflnetException("no_premium",
                "Sorry this feature is only available for premium users.");
            var flips = await bazaarFlipperApi.DemandGetAsync();
            var names = (await itemsApi.ItemNamesGetAsync()).ToDictionary(i => i.Tag, i => i.Name);
            return flips.Select(f =>
            {
            if (!names.TryGetValue(f.ItemTag, out var itemName))
            {
                logger.LogWarning("Item tag {ItemTag} not found in item names dictionary", f.ItemTag);
                return null;
            }
            return new DemandSpreadFlip
            {
                Flip = f,
                ItemName = itemName,
            };
            }).Where(f => f != null);
        }

        /// <summary>
        /// Underserved bazaar capacity feed: estimated market capacity the tracked trader fleet is NOT
        /// consuming this cycle, so (untracked) website users can place orders where they are not
        /// competing with the fleet. Ranked by value (remaining capacity x spread) descending.
        /// </summary>
        /// <param name="targetHoldTimeHours">Hold time used to scale hourly volume into the per-cycle capacity estimate.</param>
        [Route("bazaar/residual")]
        [HttpGet]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new[] { "targetHoldTimeHours" })]
        public async Task<IEnumerable<Bazaar.Flipper.Client.Model.ResidualEntryDto>> GetBazaarResidual(double targetHoldTimeHours = 1)
        {
            return await fleetApi.FleetResidualGetAsync(targetHoldTimeHours);
        }

        /// <summary>
        /// Get the current book flips on bazaar
        /// </summary>
        [Route("bazaar/books")]
        [HttpGet]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<Bazaar.Flipper.Client.Model.BookFlip>> GetBazaarBookFlipper()
        {
            return await bazaarFlipperApi.BooksGetAsync();
        }
        /// <summary>
        /// Gets mayor-differential flips showing price changes after mayor election results.
        /// </summary>
        [Route("mayor")]
        [HttpGet]
        [Authorize]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<ActionResult<IEnumerable<MayorDiffFlip>>> GetmayordiffFlips()
        {
            if (!await premiumTierService.HasPremium(this))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    slug = "no_premium",
                    message = "Sorry this feature requires premium.",
                    premiumUrl = "https://sky.coflnet.com/premium"
                });
            }

            var dtoFormat = await bazaarFlipperApi.MayorDiffsGetAsync();
            var names = (await itemsApi.ItemNamesGetAsync()).ToDictionary(i => i.Tag, i => i.Name);
            return Ok(dtoFormat.Select(f => new MayorDiffFlip
            {
                ItemTag = f.ItemTag,
                ItemName = names.GetValueOrDefault(f.ItemTag) ?? f.ItemTag,
                AverageMayorMedianDiff = f.AverageMayorMedianDiff,
                CurrentMayor = f.CurrentMayor,
                ExpectedPrice = f.ExpectedPrice,
                MedianPrice = f.MedianPrice,
                NextMayor = f.NextMayor,
                UsedPricesAfterCurrentMayor = f.CurrentMayor == f.NextMayor,
                UsedPricesBeforeNextMayor = f.CurrentMayor != f.NextMayor,
                Volume = f.Volume
            }));
        }

        /// <summary>
        /// Get profitable npc purchase ah/bazaar sell flips
        /// </summary>
        [Route("npc")]
        [HttpGet]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<ReverseNpcFlip>> GetNpcFlips([FromServices] INpcApi npcApi)
        {
            return await npcApi.GetReverseNpcFlipsAsync();
        }

        /// <summary>
        /// Get reverse npc flips (buy items and instasell to npc for guranteed profit)
        /// </summary>
        [Route("npc/reverse")]
        [HttpGet]
        [Authorize]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "requestRefresh" })]
        public async Task<IEnumerable<Crafts.Client.Model.NpcFlip>> GetReverseNpcFlips([FromServices] INpcApi npcApi, bool requestRefresh = false)
        {
            var refresh = requestRefresh && await premiumTierService.HasPremium(this);
            if (refresh)
                this.DisableResponseCaching();
            return await npcApi.GetNpcFlipsAsync(refresh);
        }
        /// <summary>
        /// Discover flips using the fusion machine
        /// </summary>
        [Route("fusion")]
        [HttpGet]
        [ResponseCache(Duration = 20, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<Bazaar.Flipper.Client.Model.FuseFlip>> GetFusionFlips()
        {
            return await bazaarFlipperApi.FusionGetAsync();
        }
        /// <summary>
        /// Discover multi-step flips using the fusion machine (up to 3 levels deep).
        /// Requires at least starter premium.
        /// </summary>
        [Route("fusion/multistep")]
        [HttpGet]
        [Authorize]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IEnumerable<Bazaar.Flipper.Client.Model.FuseFlip>> GetMultiStepFusionFlips([FromServices] IMemoryCache cache = null)
        {
            if (!await premiumTierService.HasStarterPremium(this))
                return new[] { new Bazaar.Flipper.Client.Model.FuseFlip() { Output = "Requires starter premium or better" } };
            // TODO: uncomment after bumping Coflnet.Sky.Bazaar.Flipper.Client to 0.7.0
            return await cache.GetOrCreateShared("fusion-multistep", TimeSpan.FromSeconds(20),
                async () => (IEnumerable<Bazaar.Flipper.Client.Model.FuseFlip>)await bazaarFlipperApi.FusionMultistepGetAsync());
        }
        /// <summary>
        /// Copper flips - buy greenhouse crops from bazaar, analyze for copper
        /// </summary>
        [Route("copper")]
        [HttpGet]
        [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<Bazaar.Flipper.Client.Model.CopperFlip>> GetCopperFlips()
        {
            return await bazaarFlipperApi.CopperGetAsync();
        }
        /// <summary>
        /// The best pet to level to 100 per exp category with the auction to buy it from, most profitable first
        /// </summary>
        [Route("pet/leveling")]
        [HttpGet]
        [ResponseCache(Duration = 120, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<PetLevelingFlip>> GetPetLevelingFlips([FromServices] PetLevelingService petLevelingService)
        {
            return await petLevelingService.GetFlips();
        }
        /// <summary>
        /// Forge flips from dwarfern mines
        /// </summary>
        [Route("forge")]
        [HttpGet]
        [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new[] { "uuid" })]
        public async Task<IEnumerable<Crafts.Client.Model.ForgeFlip>> GetForgeFlips([FromServices] ForgeFlipService forgeApi, string uuid = null)
        {
            var name = uuid == null ? null : await DiHandler.GetService<PlayerName.PlayerNameService>()
                    .GetName(uuid) ?? "unknown";
            return await forgeApi.GetForgeFlips(name, uuid);
        }

        /// <summary>
        /// Shows you the available settings options for the socket comand subFlip,
        /// Doesn't currently actually do anything.
        /// </summary>
        /// <returns>The default settings for modsocket v1</returns>
        [Route("settings/options")]
        [HttpGet]
        [Obsolete("This endpoint is deprecated. It doesn't do anything and is not used anywhere.")]
        public FlipSettings SeeOptions()
        {
            return null;//Sky.Commands.MC.MinecraftSocket.DEFAULT_SETTINGS;
        }


        /// <summary>
        /// Callback for external flip finders to be included in tracking
        /// </summary>
        /// <param name="auctionId">Id of found and purchased auction</param>
        /// <param name="finder">Identifier of finder</param>
        /// <param name="playerId">The uuid of the player</param>
        /// <param name="price">Sugested target price</param>
        /// <param name="timeStamp">Unix millisecond timestamp when the flip was found</param>
        /// <returns></returns>
        [Route("track/purchase/{auctionId}")]
        [HttpPost]
        public async Task TrackExternalFlip(string auctionId, string finder, string playerId, int price = -1, long timeStamp = 0)
        {
            var received = GetTime(timeStamp);

            var finderType = finder.ToLower() switch
            {
                "tfm" => LowPricedAuction.FinderType.TFM,
                "stonks" => LowPricedAuction.FinderType.LEIKO,
                "binmaster" => LowPricedAuction.FinderType.BINMASTER,
                _ => LowPricedAuction.FinderType.EXTERNAL,
            };

            if (finderType == LowPricedAuction.FinderType.TFM)
            {
                // from cloudflare header
                var clientIp = Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? Request.HttpContext.Connection.RemoteIpAddress.ToString();
                logger.LogInformation($"TFM found {auctionId} at {received} from {clientIp}");
            }

            await flipService.NewFlip(new LowPricedAuction()
            {
                Auction = new SaveAuction() { Uuid = auctionId },
                Finder = finderType,
                TargetPrice = price
            }, received);
            await flipService.ReceiveFlip(auctionId, playerId, received);
            await flipService.ClickFlip(auctionId, playerId);
        }

        /// <summary>
        /// Callback for external flip finders to be included in tracking. 
        /// </summary>
        /// <param name="finder">Identifier of finder</param>
        /// <param name="auctionId">The id of the found auction</param>
        /// <param name="price">Suggested target price</param>
        /// <param name="timeStamp">Unix millisecond timestamp when the flip was found</param>
        /// <returns></returns>
        [Route("track/found/{auctionId}")]
        [HttpPost]
        public async Task TrackExternalFlip(string auctionId, string finder, int price = -1, long timeStamp = 0)
        {
            DateTime time = GetTime(timeStamp);
            var finderParsed = finder.ToLower() == "rust" ? LowPricedAuction.FinderType.Rust : LowPricedAuction.FinderType.EXTERNAL;
            await flipService.NewFlip(new LowPricedAuction()
            {
                Auction = new SaveAuction() { Uuid = auctionId },
                Finder = finderParsed,
                TargetPrice = price
            }, time);
            if (finder.Equals("rust", StringComparison.CurrentCultureIgnoreCase) && price > 1_000_000)
                Console.WriteLine($"Rust found {auctionId} at {timeStamp}");
        }

        private static DateTime GetTime(long timeStamp)
        {
            DateTime time = DateTime.UtcNow;
            if (timeStamp != 0)
            {
                time = (new DateTime(1970, 1, 1)).AddMilliseconds(timeStamp);
                if (time > DateTime.UtcNow)
                    throw new CoflnetException("invalid_time", "Flips can't be found in the future");
                if (time < DateTime.UtcNow - TimeSpan.FromSeconds(10))
                    throw new CoflnetException("invalid_time", "Provided timestamp is more than 10 seconds in the past. Make sure you are providing timestamp as miliseconds");
            }
            return time;
        }


        /// <summary>
        /// Get flips stats for player
        /// </summary>
        /// <param name="playerUuid">Uuid of player to get stats for</param>
        /// <param name="start"></param>
        /// <param name="end">The end time to retrieve</param>
        /// <returns></returns>
        [Route("stats/player/{playerUuid}")]
        [HttpGet]
        [ResponseCache(Duration = 600, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "start", "end" })]
        public async Task<FlipSumary> GetStats(string playerUuid, DateTime start, DateTime end)
        {
            if (end == default)
                end = DateTime.UtcNow;
            if (start == default)
                start = end.AddDays(-7);
            Console.WriteLine($"Getting stats for {playerUuid} from {start} to {end}");
            var length = (end - start);
            if (length.TotalDays > 7 || start < DateTime.UtcNow.AddDays(-7.1))
            {
                if (!await premiumTierService.HasPremium(this))
                    throw new CoflnetException("invalid_time",
                        "Sorry but this is currently limited to one week for non premium users. "
                        + $"Please provide a google token as `{premiumTierService.HeaderName}` header to get further history");
                // premium range, must not be served to other users from a shared cache
                this.DisableResponseCaching();
            }
            if (length.TotalDays <= 0)
                throw new CoflnetException("invalid_time", "End has to be after start");
            var result = await flipService.GetPlayerFlips(playerUuid, length, end);
            return result;
        }

        /// <summary>
        /// Get flips stats for player for the last hour (faster)
        /// </summary>
        /// <param name="playerUuid">Uuid of player</param>
        /// <returns>List of lips</returns>
        [Route("stats/player/{playerUuid}/hour")]
        [HttpGet]
        [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<FlipSumary> GetHourStats(string playerUuid)
        {
            Console.WriteLine("called hourly flip profit");
            return await flipService.GetPlayerFlips(playerUuid, TimeSpan.FromHours(1));
        }


        /// <summary>
        /// Get flips stats for one type of flip finder
        /// </summary>
        /// <param name="finderName">Name of finder to get stats for, eg SNIPER,FLIPPER or STONKS</param>
        /// <param name="start">The start time of flips to get (inclusive)</param>
        /// <param name="end">The end time of flips to get (exclusive)</param>
        /// <returns></returns>
        [Route("stats/finder/{finderName}")]
        [HttpGet]
        [Obsolete("This endpoint got deprecated. This was made for tfm which doesn't use it anymore. If you do, please open a suggestion thread on our discord.")]
        public async Task<List<FlipDetails>> GetFlipsForFinder(string finderName, DateTime start = default, DateTime end = default)
        {
            throw new CoflnetException("deprecated", "This endpoint got deprecated. This was made for tfm which doesn't use it anymore. If you do, please open a suggestion thread on our discord.");
        }

        /// <summary>
        /// Gets unknown flips that were not matched to known item patterns.
        /// </summary>
        /// <param name="end">The end time for the query window.</param>
        [HttpGet("unknown")]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IEnumerable<FlipDetails>> GetUnknownFlips(DateTime end)
        {
            if (!await premiumTierService.HasPremiumPlus(this))
                throw new CoflnetException("no_premium_plus",
                    "Sorry this feature is only available for premium plus users.");
            if (end < new DateTime(2024, 6, 20))
                end = DateTime.UtcNow;
            var flips = await flipService.flipTracking.GetUnknownFlipsAsync(end.AddHours(-1), end);
            return flips.Select(FlipTrackingService.Convert);
        }

        private static bool ShouldFilterPetFlip(AttributeFlip flip)
        {
            if (!NBT.IsPet(flip.Tag))
                return false;

            if (IsHigherTier(flip.StartingKey?.Tier, flip.EndingKey?.Tier))
                return true;

            var startExp = GetModifierValue(flip.StartingKey, "exp");
            var endExp = GetModifierValue(flip.EndingKey, "exp");
            return !string.Equals(startExp, endExp, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsHigherTier(Core.Tier? startTier, Core.Tier? endTier)
        {
            return endTier > startTier;
        }

        private static string GetModifierValue(AttributeFlipAuctionKey key, string modifierKey)
        {
            if (key?.Modifiers == null)
                return null;

            return key.Modifiers.FirstOrDefault(m => string.Equals(m.Key, modifierKey, StringComparison.OrdinalIgnoreCase))?.Value;
        }
    }
}
