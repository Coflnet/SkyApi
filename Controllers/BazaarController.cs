using Coflnet.Sky.Api.Helper;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Sky.Bazaar.Client.Api;
using Microsoft.Extensions.Logging;
using System.IO.Compression;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Coflnet.Sky.Api.Controller
{
    /// <summary>
    /// Main API endpoints
    /// </summary>
    [ApiController]
    [Route("api/bazaar")]
    [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false)]
    public class BazaarController : ControllerBase
    {
        private BazaarApi bazaarClient;
        private ILogger<BazaarController> logger;
        private TimeProvider timeProvider;
        /// <summary>
        /// Creates a new instance of <see cref="BazaarApi"/>
        /// </summary>
        /// <param name="bazaarClient"></param>
        /// <param name="logger"></param>
        /// <param name="timeProvider"></param>
        public BazaarController(BazaarApi bazaarClient, ILogger<BazaarController> logger, TimeProvider timeProvider)
        {
            this.bazaarClient = bazaarClient;
            this.logger = logger;
            this.timeProvider = timeProvider;
        }

        /// <summary>
        /// Gets the history data for display in a graph for one hour (in intervals of 20 seconds)
        /// </summary>
        /// <param name="itemTag">What item to get data for</param>
        /// <returns>An list of graph points</returns>
        [Route("{itemTag}/history/hour")]
        [HttpGet]
        [ResponseCache(Duration = 10, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<List<Sky.Bazaar.Client.Model.GraphResult>> HistoryGraphHour(string itemTag)
        {
            var data = await bazaarClient.GetHistoryGraphAsync(itemTag, Ago(TimeSpan.FromHours(1)), Ago(TimeSpan.FromSeconds(1)));
            return data;
        }

        private static DateTime Ago(TimeSpan ago)
        {
            return (DateTime.UtcNow - ago).RoundDown(new TimeSpan(10));
        }

        /// <summary>
        /// Gets the history data for display in a graph for one day ( in intervals of 5 minutes)
        /// </summary>
        /// <param name="itemTag">What item to get data for</param>
        /// <returns>An list of graph points</returns>
        [Route("{itemTag}/history/day")]
        [HttpGet]
        [ResponseCache(Duration = 300, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<List<Sky.Bazaar.Client.Model.GraphResult>> HistoryGraphDay(string itemTag)
        {
            return await bazaarClient.GetHistoryGraphAsync(itemTag, Ago(TimeSpan.FromDays(1)), Ago(TimeSpan.FromMilliseconds(2)));
        }
        /// <summary>
        /// Gets the history data for display in a graph for one week ( in intervals of 2 hours)
        /// </summary>
        /// <param name="itemTag">What item to get data for</param>
        /// <returns>An list of graph points</returns>
        [Route("{itemTag}/history/week")]
        [HttpGet]
        [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<List<Sky.Bazaar.Client.Model.GraphResult>> HistoryGraphWeek(string itemTag)
        {
            return await bazaarClient.GetHistoryGraphAsync(itemTag, Ago(TimeSpan.FromDays(7)), Ago(TimeSpan.FromMilliseconds(2)));
        }


        /// <summary>
        /// Gets the history data for display in a graph
        /// </summary>
        /// <param name="premiumTierService"></param>
        /// <param name="itemTag">What item to get data for</param>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <returns>An list of graph points</returns>
        [Route("{itemTag}/history")]
        [HttpGet]
        [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "start", "end" })]
        public async Task<List<Sky.Bazaar.Client.Model.GraphResult>> HistoryGraph(
            [FromServices] Coflnet.Sky.Api.Services.PremiumTierService premiumTierService,
            string itemTag, DateTime? start = null, DateTime? end = null)
        {
            if (start.HasValue && end.HasValue && end.Value.AddDays(-1) < start.Value && end.Value.AddDays(365) < DateTime.UtcNow)
            {
                // for short timeframes over a year ago this request needs to have a prem+ token
                var user = await premiumTierService.GetUserOrDefault(this);
                if (user == null || !await premiumTierService.HasPremiumPlus(this))
                {
                    throw new CoflnetException("no_premium_plus", "Sorry for custom timeframes of over a year ago you require prem+");
                }
                this.DisableResponseCaching();
            }
            var result = await bazaarClient.GetHistoryGraphAsync(itemTag,
                start.HasValue ? start!.Value.RoundDown(TimeSpan.FromMinutes(1)) : null,
                end.HasValue ? end!.Value.RoundDown(TimeSpan.FromMinutes(1)) : null);
            if (result.Count == 0)
            {
                logger.LogInformation("No data found for {itemTag} between {start} and {end}", itemTag, start, end);
            }
            return result;
        }

        /// <summary>
        /// Gets a snapshot of a specific item at a specific time
        /// </summary>
        /// <param name="itemTag">The search term to search for</param>
        /// <param name="timestamp">Whattime to retrieve the information at (defaults to now)</param>
        /// <returns>A quickstatus object representing the order book at that time</returns>
        /// <remarks>Past snapshots are cached for 6 minutes, the current one (no timestamp or one within 30 seconds of now) for a second.</remarks>
        [Route("{itemTag}/snapshot")]
        [HttpGet]
        [ResponseCache(Duration = 360, Location = ResponseCacheLocation.Any, NoStore = false, VaryByQueryKeys = new string[] { "timestamp" })]
        public async Task<Sky.Bazaar.Client.Model.StorageQuickStatus> GetSnapshot(string itemTag, DateTime timestamp = default)
        {
            var now = timeProvider.GetUtcNow().UtcDateTime;
            if (!BazaarSnapshotTime.IsLive(timestamp, now))
                return await bazaarClient.GetClosestToAsync(itemTag, BazaarSnapshotTime.HistoricQueryTime(timestamp));
            // overrides the attribute's 360 seconds, which kept the current order book in Cloudflare for minutes
            Response.Headers.CacheControl = BazaarSnapshotTime.LiveCacheControl;
            return await bazaarClient.GetClosestToAsync(itemTag, BazaarSnapshotTime.LiveQueryTime(now));
        }

        /// <summary>
        /// Exports detailed item data for a specific item, if there is no start/end specified it will return a compressed file with 20sec increments of the last 2 weeks
        /// For longer timeframes we only keep 5min increments and return those, optionally with full orderbook for each point.
        /// Note that this endpoint requires a google id token of an account with prem+ and is subject to strict non distribute and non profit license terms
        /// </summary>
        /// <param name="itemTag"></param>
        /// <param name="premiumTierService"></param>
        /// <param name="redis"></param>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <param name="fullOrderBook"></param>
        /// <returns></returns>
        [Route("{itemTag}/export")]
        [HttpGet]
        [Microsoft.AspNetCore.Authorization.Authorize]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
        public async Task<IActionResult> Export(string itemTag,
            [FromServices] Coflnet.Sky.Api.Services.PremiumTierService premiumTierService,
            [FromServices] StackExchange.Redis.IConnectionMultiplexer redis,
            DateTime? start = null, DateTime? end = null, bool fullOrderBook = false)
        {
            var user = await premiumTierService.GetUserOrDefault(this);
            if (user == null)
            {
                return Unauthorized();
            }
            var startTime = start ?? DateTime.UtcNow.AddDays(-14).AddSeconds(1);
            if (!await premiumTierService.HasPremiumPlus(this))
            {
                if (await premiumTierService.HasPremium(this))
                {
                    if (startTime < DateTime.UtcNow.AddDays(-180))
                    {
                        throw new CoflnetException("no_premium_plus", "Sorry for exports of more than half a year you require prem+");
                    }
                    else
                    {
                        // let the request through
                    }
                }
                else
                    throw new CoflnetException("no_premium_plus", "Sorry this feature is only available for premium+ users.");
            }

            var db = redis.GetDatabase();
            var now = DateTimeOffset.UtcNow;
            var windowStart = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, (now.Minute / 5) * 5, 0, now.Offset);
            var key = $"ratelimit:export:user:{user.Id}:{windowStart.ToUnixTimeSeconds()}";
            var amount = fullOrderBook ? 3 : 1; // full order book exports are more expensive, so they get a lower rate limit
            var count = await db.StringIncrementAsync(key, amount);
            if (count == amount)
            {
                await db.KeyExpireAsync(key, TimeSpan.FromMinutes(6));
            }

            if (count > 5)
            {
                return StatusCode(429, "Rate limit exceeded. You can make up to 5 requests per 5 minutes.");
            }

            // Use small chunks: fullOrderBook responses are ~14MB/day, without ~1MB/day
            var cancellationToken = HttpContext.RequestAborted;
            var endTime = end ?? DateTime.UtcNow;
            var chunkSize = fullOrderBook ? TimeSpan.FromDays(2) : TimeSpan.FromDays(14);

            // Disable response buffering so bytes flow to the client immediately,
            // preventing Cloudflare from timing out on long-running exports
            HttpContext.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            // ZipArchive.Dispose() writes the central directory synchronously
            var syncIoFeature = HttpContext.Features.Get<IHttpBodyControlFeature>();
            if (syncIoFeature != null) syncIoFeature.AllowSynchronousIO = true;

            Response.StatusCode = 200;
            Response.ContentType = "application/zip";
            Response.Headers.ContentDisposition = $"attachment; filename=\"{itemTag}.zip\"";
            // Send headers immediately so Cloudflare knows the response has started
            await Response.StartAsync(cancellationToken);

            // Stream the zip directly to the response body chunk by chunk
            using (var zip = new ZipArchive(Response.Body, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry($"{itemTag}.json", CompressionLevel.Fastest);
                using var entryStream = entry.Open();
                using var streamWriter = new System.IO.StreamWriter(entryStream);

                await streamWriter.WriteAsync("[");
                bool first = true;
                var currentStart = startTime;

                while (currentStart < endTime)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunkEnd = currentStart + chunkSize;
                    if (chunkEnd > endTime) chunkEnd = endTime;

                    List<Sky.Bazaar.Client.Model.AggregatedQuickStatus> data;
                    try
                    {
                        data = await bazaarClient.GetDataAsync(itemTag,
                            currentStart.RoundDown(TimeSpan.FromMinutes(1)),
                            chunkEnd.RoundDown(TimeSpan.FromMinutes(1)),
                            true, fullOrderBook, cancellationToken: cancellationToken);
                    }
                    catch (Coflnet.Sky.Bazaar.Client.Client.ApiException) when (!cancellationToken.IsCancellationRequested)
                    {
                        // If a chunk fails (e.g. upstream timeout), skip it and continue
                        logger.LogWarning("Bazaar API chunk failed for {itemTag} {start}-{end}, skipping",
                            itemTag, currentStart, chunkEnd);
                        currentStart = chunkEnd;
                        continue;
                    }

                    foreach (var item in data)
                    {
                        if (!first)
                            await streamWriter.WriteAsync(",");
                        var json = Newtonsoft.Json.JsonConvert.SerializeObject(item);
                        await streamWriter.WriteAsync(json);
                        first = false;
                    }

                    // Flush through to Response.Body after each chunk to keep the connection alive
                    await streamWriter.FlushAsync(cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    currentStart = chunkEnd;
                }

                await streamWriter.WriteAsync("]");
                await streamWriter.FlushAsync(cancellationToken);
            }

            // ZipArchive.Dispose wrote the central directory but didn't flush
            await Response.Body.FlushAsync(cancellationToken);
            await Response.CompleteAsync();
            return new EmptyResult();
        }
    }
}

