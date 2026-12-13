using System.Linq;
using Coflnet.Sky.Commands.Shared;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Api.Services;
using System.Threading;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;
using StackExchange.Redis;

#nullable enable annotations

namespace Coflnet.Sky.Api.Controller
{
    /// <summary>
    /// Endpoints for related to paid services
    /// </summary>
    [ApiController]
    [Route("api")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public partial class PremiumController : ControllerBase
    {
        private const string LinkvertisePublicKey = """
            -----BEGIN PUBLIC KEY-----
            MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA1piHDY9WRIehbfC3Fpol
            Ly/WrJF8TKFVdDMobj3fkNjN/69dTv9JgXt+gcJxVn/h4NCMtQ2mCQXNBMXzLOky
            HJipiFMoyPtOOlMlbWRAiaQE1GpMebGNRcsxYnWzF53v63+hUQgrMahH9X0Ii/NJ
            hvDyFlPX77+z9xiyd45L+xrgayePpOxvQpj6VJDlpNNKWbuIkFvkMmUVRM2TLulL
            JSgs4EgoBZgTYRpmhgR8tYfDOW+cOctffggcMAzKUC2CzYNmhzX15O7DKaZdYgfa
            BR/hqvyNAxBepHOJnBfHkQqaox5diHGqdwXXLwiJKzoK5R26vaI3jg2+d69VPSGL
            0QIDAQAB
            -----END PUBLIC KEY-----
            """;

        private ProductsApi productsService;
        private TopUpApi topUpApi;
        private UserApi userApi;
        private GoogletokenService tokenService;
        private ITransactionApi transactionApi;
        private ILogger<PremiumController> logger;
        private ISubscriptionApi subscriptionApi;
        private IConfiguration configuration;
        private LegalManifestService legalManifest;

        /// <summary>
        /// Creates a new intance of <see cref="PremiumController"/>
        /// </summary>
        /// <param name="productsService"></param>
        /// <param name="topUpApi"></param>
        /// <param name="userApi"></param>
        /// <param name="premiumService"></param>
        /// <param name="transactionApi"></param>
        /// <param name="logger"></param>
        /// <param name="subscriptionApi"></param>
        /// <param name="configuration"></param>
        /// <param name="legalManifest"></param>
        public PremiumController(
            ProductsApi productsService,
            TopUpApi topUpApi,
            UserApi userApi,
            GoogletokenService premiumService,
            ITransactionApi transactionApi,
            ILogger<PremiumController> logger,
            ISubscriptionApi subscriptionApi,
            IConfiguration configuration,
            LegalManifestService legalManifest)
        {
            this.productsService = productsService;
            this.topUpApi = topUpApi;
            this.userApi = userApi;
            this.tokenService = premiumService;
            this.transactionApi = transactionApi;
            this.logger = logger;
            this.subscriptionApi = subscriptionApi;
            this.configuration = configuration;
            this.legalManifest = legalManifest;
        }

        /// <summary>
        /// Products to top up
        /// </summary>
        /// <returns></returns>
        [Route("topup/options")]
        [HttpGet]
        [ResponseCache(Duration = 60, Location = ResponseCacheLocation.Any, NoStore = false)]
        public async Task<IEnumerable<Payments.Client.Model.TopUpProduct>> TopupOptions()
        {
            var products = await productsService.ProductsTopupGetAsync(amount: 100);
            return products;
        }

        /// <summary>
        /// Start a new topup session with stripe
        /// </summary>
        /// <returns></returns>
        [Route("topup/stripe/{productSlug}")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TopUpIdResponse>> StartTopUp(string productSlug, [FromBody] TopUpArguments args)
        {
            foreach (var item in Request.Headers)
            {
                Console.WriteLine(item.Key + ": " + String.Join(", ", item.Value));
            }

            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();

            TopUpOptions options = GetOptions(args, user);
            try
            {
                var session = await topUpApi.TopUpStripePostAsync(user.Id.ToString(), productSlug, options);
                if (options.UserIp == "172.93.179.188")
                    throw new CoflnetException("blacklisted_ip", "You are banned from using this service");
                return Ok(session);
            }
            catch (Exception ex)
            {
                ForwardPaymentErrors(ex);
                throw;
            }
        }

        internal static void ForwardPaymentErrors(Exception ex)
        {
            var message = UpstreamPaymentMessage(ex);
            if (message != null)
                throw new CoflnetException("payment_error", message);
        }

        /// <summary>The user facing message from a Payments error body, falling back to the exception message.</summary>
        internal static string PaymentErrorMessage(Exception ex) => UpstreamPaymentMessage(ex) ?? ex.Message;

        private static string? UpstreamPaymentMessage(Exception ex)
        {
            if (ex is not Coflnet.Payments.Client.Client.ApiException { ErrorContent: string errorContent })
                return null;
            try
            {
                var message = JsonConvert.DeserializeObject<ErrorResponse>(errorContent)?.Message;
                return string.IsNullOrWhiteSpace(message) ? null : message;
            }
            catch (JsonException)
            {
                // The upstream body is not an error object; keep the original exception message.
                return null;
            }
        }

        private TopUpOptions GetOptions(TopUpArguments args, GoogleUser user)
        {
            var realIp = (Request.Headers.Where(h => h.Key.ToLower() == "x-original-forwarded-for" || h.Key.ToLower() == "cf-connecting-ip").Select(h => h.Value).First()).ToString();
            Console.WriteLine("RealIp: " + realIp);
            var fingerprint = GetBrowserFingerprint();
            Console.WriteLine("Fingerprint: " + fingerprint);
            string locale = GetLocale();
            var options = new TopUpOptions()
            {
                UserEmail = user.Email,
                TopUpAmount = args.CoinAmount,
                UserIp = realIp,
                Fingerprint = fingerprint,
                Locale = locale,
                CreatorCode = args.CreatorCode,
                SuccessUrl = args.SuccessUrl,
                CancelUrl = args.CancelUrl,
                DiscountCode = args.Discountcode
            };
            return options;
        }

        private string GetLocale()
        {
            var locale = "de-DE";
            if (Request.Headers.TryGetValue("cf-ipcountry", out StringValues country))
            {
                locale = country.ToString();
            }
            else if (Request.Headers.TryGetValue("accept-language", out StringValues acceptLanguage))
            {
                locale = acceptLanguage.First().ToString();
            }

            return locale;
        }

        /// <summary>
        /// Start a new topup session with paypal
        /// </summary>
        /// <returns></returns>
        [Route("topup/paypal/{productSlug}")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TopUpIdResponse>> StartTopUpPaypal(string productSlug, [FromBody] TopUpArguments args)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();

            try
            {
                var session = await topUpApi.TopUpPaypalPostAsync(user.Id.ToString(), productSlug, GetOptions(args, user));
                return Ok(session);
            }
            catch (System.Exception ex)
            {
                ForwardPaymentErrors(ex);
                throw;
            }
        }

        /// <summary>
        /// What happened to a PayPal order the user approved. Tells for example that the payment was rejected
        /// because of the country of the PayPal account. 404 if the order does not belong to the user.
        /// </summary>
        /// <param name="orderId">The order id returned by the paypal top-up start</param>
        [Route("topup/paypal/{orderId}/status")]
        [HttpGet]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<PayPalOrderStatus>> GetTopUpPaypalStatus(string orderId)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            return await PaypalOrderStatusOf(user.Id.ToString(), orderId);
        }

        internal async Task<ActionResult<PayPalOrderStatus>> PaypalOrderStatusOf(string userId, string orderId)
        {
            try
            {
                return Ok(await topUpApi.TopUpPaypalOrderIdStatusGetAsync(orderId, userId));
            }
            catch (Coflnet.Payments.Client.Client.ApiException e) when (e.ErrorCode == 404)
            {
                return NotFound();
            }
            catch (System.Exception ex)
            {
                ForwardPaymentErrors(ex);
                throw;
            }
        }


        /// <summary>Starts a Google Play top-up.</summary>
        [Route("topup/playstore")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<PlaystorTopup>> StartTopUpPlayStore()
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            return new PlaystorTopup()
            {
                UserId = user.Id.ToString()
            };
        }

        /// <summary>Identifies a Google Play top-up user.</summary>
        public class PlaystorTopup
        {
            /// <summary>Gets or sets the user ID.</summary>
            public string UserId { get; set; }
        }

        /// <summary>Completes a Google Play top-up.</summary>
        [Route("topup/playstore/complete")]
        [HttpPost]
        public async Task<ActionResult<bool>> CompleteTopUpPlayStore([FromBody] GooglePlayPurchaseRequest args, [FromServices] IGooglePayApi googlePayApi)
        {
            var result = await googlePayApi.ApiGooglePayVerifyPostAsync(args);
            if (!result.IsValid)
            {
                logger.LogWarning("Invalid google play purchase for user {userId}: {errorMessage}", args.UserId, result.ErrorMessage);
                return BadRequest(result.ErrorMessage);
            }
            return result.IsValid;
        }

        /// <summary>Gets regional pricing for a batch of products.</summary>
        [Route("topup/rates")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<BatchProductPricingResponse>> GetPriceRate([FromBody] PricingRequest request,
            [FromServices] ICreatorCodeApi creatorCodeApi, CancellationToken cancellationToken)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var response = await creatorCodeApi.ApiCreatorCodePricingBatchPostAsync(new()
            {
                CountryCode = request.CountryCode,
                CreatorCode = request.CreatorCode,
                ProductSlugs = request.ProductSlugs
            }, 0, cts.Token);
            return response;
        }

        /// <summary>Gets discount code details.</summary>
        [Route("discount/{code}")]
        [HttpGet]
        public async Task<ValidatedDiscount> GetDiscountCodeDetails(string code, bool? isSubscription = null, string provider = null)
        {
            return await topUpApi.TopUpDiscountValidateGetAsync(code, isSubscription, provider);
        }

        /// <summary>Represents a pricing request.</summary>
        public class PricingRequest
        {
            /// <summary>Gets or sets the product slugs.</summary>
            public List<string> ProductSlugs { get; set; }
            /// <summary>Gets or sets the country code.</summary>
            public string CountryCode { get; set; }
            /// <summary>Gets or sets the creator code.</summary>
            public string? CreatorCode { get; set; }
        }

        /// <summary>
        /// Start a new topup session with lemonsqueezy
        /// </summary>
        /// <returns></returns>
        [Route("topup/lemonsqueezy/{productSlug}")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TopUpIdResponse>> StartTopUpLemonSqueezy(string productSlug, [FromBody] TopUpArguments args)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();

            try
            {
                var session = await topUpApi.TopUpLemonsqueezyPostAsync(user.Id.ToString(), productSlug, GetOptions(args, user));
                return Ok(session);
            }
            catch (System.Exception ex)
            {
                ForwardPaymentErrors(ex);
                throw;
            }
        }

        private string GetBrowserFingerprint()
        {
            var userAgent = this.Request.Headers["User-Agent"].ToString();
            var acceptLanguage = this.Request.Headers["Accept-Language"].ToString();
            var acceptEncoding = this.Request.Headers["Accept-Encoding"].ToString();
            var accept = this.Request.Headers["Accept"].ToString();
            var referer = this.Request.Headers["Referer"].ToString();
            var host = this.Request.Headers["Host"].ToString();
            var connection = this.Request.Headers["Connection"].ToString();
            var md5hash = System.Security.Cryptography.MD5.Create().ComputeHash(System.Text.Encoding.UTF8.GetBytes(userAgent + acceptLanguage + acceptEncoding + accept + referer + host + connection));
            var hash = BitConverter.ToString(md5hash).Replace("-", "").ToLowerInvariant();
            return hash;
        }


        /// <summary>
        /// Rewards a user for completing an ad-link offer.
        /// Called twice: once without a hash to obtain the link the user has to complete and once by
        /// the provider (linkvertise or lootlabs) when the user returns after finishing the offer.
        /// </summary>
        /// <param name="hash">anti-bypass token added on the return trip (linkvertise hash / lootlabs signed token)</param>
        /// <param name="state">one-time server state binding the callback to the user who started the offer</param>
        /// <param name="httpClient"></param>
        /// <param name="redis"></param>
        /// <param name="provider">ad provider to use, either "linkvertise" (default) or "lootlabs"</param>
        [Route("linkvertise")]
        [HttpGet]
        [ProducesResponseType(typeof(string), StatusCodes.Status200OK, "text/plain")]
        [ProducesResponseType(StatusCodes.Status302Found)]
        [ProducesResponseType(typeof(string), StatusCodes.Status400BadRequest, "text/plain")]
        [ProducesResponseType(typeof(string), StatusCodes.Status401Unauthorized, "text/plain")]
        public async Task<IActionResult> Linkvertise(
            string? hash,
            string? state,
            [FromServices] HttpClient httpClient,
            [FromServices] IConnectionMultiplexer redis,
            string provider = "linkvertise")
        {
            if (!TryNormalizeAdProvider(provider, out provider))
                return BadRequest("unsupported ad provider");
            var isLootlabs = provider == "lootlabs";
            var database = redis.GetDatabase();
            if (isLootlabs && string.IsNullOrEmpty(hash) && !string.IsNullOrEmpty(state))
            {
                if (!IsValidAdState(state))
                {
                    logger.LogWarning(
                        "Lootlabs browser callback rejected due to invalid state length {stateLength}",
                        state?.Length ?? 0);
                    return Redirect("https://sky.coflnet.com/linkvertise/fail?reason=invalid-callback");
                }
                return await RedirectAfterLootlabsPostback(database, state);
            }
            if (string.IsNullOrEmpty(hash))
            {
                var user = await GetUserOrDefault();
                if (user == default)
                    return Unauthorized("no auth header passed");
                state = System.Security.Cryptography.RandomNumberGenerator.GetHexString(32).ToLowerInvariant();
                var stateKey = GetAdStateKey(provider, state);
                if (!await database.StringSetAsync(
                        stateKey,
                        user.Id.ToString(),
                        TimeSpan.FromHours(4),
                        When.NotExists))
                    throw new CoflnetException("ad_session_error", "Could not create an ad session, please try again");
                string redirectTo;
                if (isLootlabs)
                    redirectTo = await CreateLootlabsRedirect(state, httpClient);
                else
                {
                    var callback = $"https://sky.coflnet.com/api/linkvertise?provider={provider}&state={state}";
                    redirectTo = CreateLinkvertiseRedirect(callback, state);
                }
                return Ok(redirectTo);
            }
            if (!IsValidAdCompletionToken(hash) || !IsValidAdState(state))
            {
                logger.LogWarning(
                    "Ad callback rejected for provider {provider} due to invalid token lengths hash={hashLength}, state={stateLength}",
                    provider,
                    hash?.Length ?? 0,
                    state?.Length ?? 0);
                return Redirect("https://sky.coflnet.com/linkvertise/fail?reason=invalid-callback");
            }
            bool completed;
            if (isLootlabs)
            {
                completed = VerifyLootlabsToken(state, hash, configuration["LOOTLABS_API_TOKEN"]);
                logger.LogInformation("Lootlabs callback has valid result {result}", completed);
            }
            else
            {
                var linkvertiseToken = configuration["LINKVERTISE_ANTI_BYPASS_TOKEN"];
                if (string.IsNullOrWhiteSpace(linkvertiseToken))
                    throw new CoflnetException(
                        "linkvertise_unconfigured",
                        "Linkvertise is currently unavailable. Please try LootLabs or try again later.");
                var url = $"https://publisher.linkvertise.com/api/v1/anti_bypassing?token={Uri.EscapeDataString(linkvertiseToken)}&hash={Uri.EscapeDataString(hash)}";
                var response = await httpClient.PostAsync(url, new StringContent(""));
                var responseString = await response.Content.ReadAsStringAsync();
                completed = response.IsSuccessStatusCode && IsSuccessfulLinkvertiseResponse(responseString);
                logger.LogInformation(
                    "Linkvertise callback has valid result {result} (status {status}, response {response})",
                    completed,
                    (int)response.StatusCode,
                    TruncateForLog(responseString));
            }
            var credited = false;
            var granted = await TryCompleteAdSession(
                completed,
                database,
                provider,
                state,
                hash,
                async userId => credited = await GrantAdReward(userId, hash));
            if (!granted)
                logger.LogWarning(
                    "Ad callback did not claim a session for provider {provider}; providerConfirmed={providerConfirmed}",
                    provider,
                    completed);
            return Redirect(GetAdCallbackRedirectUrl(completed, granted, credited));
        }

        internal static string GetAdCallbackRedirectUrl(bool providerConfirmed, bool sessionClaimed, bool credited)
        {
            const string failBase = "https://sky.coflnet.com/linkvertise/fail?reason=";
            if (sessionClaimed)
                return credited
                    ? "https://sky.coflnet.com/linkvertise/success"
                    : failBase + "cooldown";
            return failBase + (providerConfirmed ? "expired" : "unconfirmed");
        }

        /// <summary>
        /// Receives LootLabs' server-to-server completion confirmation. The shared token is
        /// configured as part of the postback URL in the LootLabs dashboard.
        /// </summary>
        [Route("linkvertise/lootlabs/postback")]
        [HttpGet]
        [ApiExplorerSettings(IgnoreApi = true)]
        public async Task<IActionResult> LootlabsPostback(
            [FromQuery(Name = "token")] string token,
            [FromQuery(Name = "click_id")] string state,
            [FromQuery(Name = "unique_id")] string uniqueId,
            [FromServices] IConnectionMultiplexer redis)
        {
            if (!IsValidLootlabsPostbackToken(configuration["LOOTLABS_POSTBACK_TOKEN"], token))
            {
                logger.LogWarning("Rejected Lootlabs postback with invalid authentication");
                return Unauthorized();
            }
            var completionHash = GetLootlabsCompletionHash(uniqueId);
            if (!IsValidAdState(state) || completionHash == null)
            {
                logger.LogWarning(
                    "Rejected Lootlabs postback with invalid identifiers stateLength={stateLength}, uniqueIdLength={uniqueIdLength}",
                    state?.Length ?? 0,
                    uniqueId?.Length ?? 0);
                return BadRequest();
            }

            var database = redis.GetDatabase();
            var resultKey = GetAdResultKey("lootlabs", state);
            if (IsFinalAdResult(await database.StringGetAsync(resultKey)))
                return Ok();

            var granted = await TryCompleteLootlabsPostback(
                configuration["LOOTLABS_POSTBACK_TOKEN"],
                token,
                database,
                state,
                uniqueId,
                async (userId, hash) =>
                {
                    var credited = await GrantAdReward(userId, hash);
                    await database.StringSetAsync(
                        resultKey,
                        credited ? AdResultSuccess : AdResultCooldown,
                        TimeSpan.FromHours(4));
                });
            if (!granted)
            {
                if (IsFinalAdResult(await database.StringGetAsync(resultKey)))
                    return Ok();
                logger.LogWarning("Lootlabs postback did not claim a pending session");
                return BadRequest();
            }
            logger.LogInformation("Lootlabs postback completed a pending ad session");
            return Ok();
        }

        internal static bool TryNormalizeAdProvider(string provider, out string normalized)
        {
            normalized = provider?.Trim().ToLowerInvariant();
            return normalized is "linkvertise" or "lootlabs";
        }

        internal static bool IsValidAdCompletionToken(string token) =>
            token?.Length == 64;

        internal static bool IsValidAdState(string state) =>
            state?.Length == 32;

        internal static bool IsValidLootlabsPostbackToken(string expected, string supplied)
        {
            var expectedBytes = Encoding.UTF8.GetBytes(expected ?? "");
            var suppliedBytes = Encoding.UTF8.GetBytes(supplied ?? "");
            return expectedBytes.Length >= 32
                && expectedBytes.Length == suppliedBytes.Length
                && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    expectedBytes,
                    suppliedBytes);
        }

        internal static string GetLootlabsCompletionHash(string uniqueId)
        {
            if (string.IsNullOrWhiteSpace(uniqueId) || uniqueId.Length > 256)
                return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(uniqueId)))
                .ToLowerInvariant();
        }

        internal static Task<bool> TryCompleteLootlabsPostback(
            string expectedToken,
            string suppliedToken,
            IDatabase database,
            string state,
            string uniqueId,
            Func<string, string, Task> grant)
        {
            var completionHash = GetLootlabsCompletionHash(uniqueId);
            if (!IsValidLootlabsPostbackToken(expectedToken, suppliedToken)
                || !IsValidAdState(state)
                || completionHash == null)
                return Task.FromResult(false);
            return TryCompleteAdSession(
                true,
                database,
                "lootlabs",
                state,
                completionHash,
                userId => grant(userId, completionHash));
        }

        internal static bool IsSuccessfulLinkvertiseResponse(string response)
        {
            if (string.Equals(response?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                return true;
            try
            {
                var status = Newtonsoft.Json.Linq.JObject.Parse(response ?? "")["status"];
                return status?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean && (bool)status;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        internal static string TruncateForLog(string value, int maxLength = 200)
        {
            if (string.IsNullOrEmpty(value))
                return "";
            var singleLine = value.ReplaceLineEndings(" ");
            return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "...";
        }

        internal static string CreateLinkvertiseRedirect(string callback, string nonce)
        {
            const int encryptedPrefixLength = 67;
            using var rsa = System.Security.Cryptography.RSA.Create();
            rsa.ImportFromPem(LinkvertisePublicKey);
            var encrypted = rsa.Encrypt(
                Encoding.UTF8.GetBytes(callback[..encryptedPrefixLength]),
                System.Security.Cryptography.RSAEncryptionPadding.OaepSHA256);
            var payload = Convert.ToBase64String(encrypted) + callback[encryptedPrefixLength..];
            return $"https://link-to.net/1216620/{nonce}/dynamic/?r={payload}&v=2";
        }

        internal static bool IsRecentAdReward(
            string productId,
            string reference,
            DateTime timestamp,
            DateTime now) =>
            productId is "compensation" or "starter_premium-hour"
            && (reference?.StartsWith("ad-", StringComparison.Ordinal) == true
                || reference?.StartsWith("ap-", StringComparison.Ordinal) == true)
            && timestamp > now.AddMinutes(-50);

        /// <summary>
        /// Looks at the newest transactions (a reward writes a top-up and a purchase).
        /// The second client parameter is the offset, not the limit: passing 2 there skipped
        /// exactly the last reward and let one user be rewarded twice within minutes.
        /// </summary>
        internal static async Task<bool> HasRecentAdReward(
            ITransactionApi transactionApi,
            string userId,
            DateTime now)
        {
            var transactions = await transactionApi.TransactionUUserIdGetAsync(userId, offset: 0, limit: 10);
            return transactions.Any(t => IsRecentAdReward(t.ProductId, t.Reference, t.TimeStamp, now));
        }

        internal static RedisKey GetAdStateKey(string provider, string state) =>
            $"ad-link:state:{provider}:{state}";

        internal static RedisKey GetAdResultKey(string provider, string state) =>
            $"ad-link:result:{provider}:{state}";

        /// <summary>
        /// How long the browser return waits for the LootLabs postback. The postback can arrive a few
        /// seconds after the browser and only marks the result once the reward is granted, which takes
        /// several Payments calls (2-8s in production), so a short window showed legit users the fail page.
        /// </summary>
        internal static readonly TimeSpan AdResultWaitTime = TimeSpan.FromSeconds(25);
        internal static readonly TimeSpan AdResultPollInterval = TimeSpan.FromMilliseconds(500);

        private async Task<IActionResult> RedirectAfterLootlabsPostback(IDatabase database, string state)
        {
            var aborted = HttpContext.RequestAborted;
            var result = await WaitForAdResult(
                database,
                GetAdResultKey("lootlabs", state),
                interval => Task.Delay(interval, aborted),
                aborted);
            logger.LogInformation("Lootlabs browser return result {result}", result);
            if (result == AdResultSuccess)
                return Redirect("https://sky.coflnet.com/linkvertise/success");
            if (result == AdResultCooldown)
                return Redirect("https://sky.coflnet.com/linkvertise/fail?reason=cooldown");
            // still open = the postback never claimed the session; otherwise unknown state or a slow grant
            var sessionStillOpen = await database.KeyExistsAsync(GetAdStateKey("lootlabs", state));
            logger.LogWarning(
                "Lootlabs browser return not confirmed within {seconds}s; sessionStillOpen={sessionStillOpen}",
                AdResultWaitTime.TotalSeconds,
                sessionStillOpen);
            return Redirect("https://sky.coflnet.com/linkvertise/fail?reason=unconfirmed");
        }

        internal const string AdResultSuccess = "success";
        internal const string AdResultCooldown = "cooldown";

        internal static bool IsFinalAdResult(RedisValue value) =>
            value == AdResultSuccess || value == AdResultCooldown;

        /// <summary>
        /// Polls for the postback result; returns "success", "cooldown" or null when nothing arrived
        /// in time or the client disconnected.
        /// </summary>
        internal static async Task<string> WaitForAdResult(
            IDatabase database,
            RedisKey resultKey,
            Func<TimeSpan, Task> delay,
            CancellationToken cancellationToken = default)
        {
            var attempts = (int)(AdResultWaitTime / AdResultPollInterval);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var result = await database.StringGetAsync(resultKey);
                if (IsFinalAdResult(result))
                    return result.ToString();
                if (!await TryDelay(delay, cancellationToken))
                    return null;
            }
            var last = await database.StringGetAsync(resultKey);
            return IsFinalAdResult(last) ? last.ToString() : null;
        }

        private static async Task<bool> TryDelay(Func<TimeSpan, Task> delay, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
                return false;
            try
            {
                await delay(AdResultPollInterval);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        internal static async Task<bool> TryCompleteAdSession(
            bool providerConfirmed,
            IDatabase database,
            string provider,
            string state,
            string hash,
            Func<string, Task> grant)
        {
            if (!providerConfirmed)
                return false;
            var stateKey = GetAdStateKey(provider, state);
            var userId = await database.StringGetAsync(stateKey);
            if (userId.IsNull)
                return false;

            var completionKey = (RedisKey)$"ad-link:completion:{provider}:{hash}";
            var transaction = database.CreateTransaction();
            transaction.AddCondition(Condition.StringEqual(stateKey, userId));
            transaction.AddCondition(Condition.KeyNotExists(completionKey));
            _ = transaction.KeyDeleteAsync(stateKey);
            // Keep the completion claim permanently: provider hashes must never credit a second session.
            _ = transaction.StringSetAsync(completionKey, userId);
            if (!await transaction.ExecuteAsync())
                return false;

            try
            {
                await grant(userId.ToString());
                return true;
            }
            catch
            {
                var rollback = database.CreateTransaction();
                rollback.AddCondition(Condition.StringEqual(completionKey, userId));
                rollback.AddCondition(Condition.KeyNotExists(stateKey));
                _ = rollback.KeyDeleteAsync(completionKey);
                _ = rollback.StringSetAsync(stateKey, userId, TimeSpan.FromHours(4));
                await rollback.ExecuteAsync();
                throw;
            }
        }

        /// <summary>
        /// Encrypts the reward destination with the lootlabs api key and returns the anti-bypass
        /// content locker link the user has to complete before getting redirected back.
        /// </summary>
        private async Task<string> CreateLootlabsRedirect(string state, HttpClient httpClient)
        {
            var apiToken = configuration["LOOTLABS_API_TOKEN"];
            var lockerUrl = configuration["LOOTLABS_LOCKER_URL"];
            var postbackToken = configuration["LOOTLABS_POSTBACK_TOKEN"];
            if (string.IsNullOrEmpty(apiToken)
                || string.IsNullOrEmpty(lockerUrl)
                || Encoding.UTF8.GetByteCount(postbackToken ?? "") < 32)
                throw new CoflnetException(
                    "lootlabs_unconfigured",
                    "LootLabs is currently unavailable. Please try Linkvertise or try again later.");
            var destination = $"https://sky.coflnet.com/api/linkvertise?provider=lootlabs&state={state}";
            using var request = CreateLootlabsEncryptionRequest(destination, apiToken);
            using var response = await httpClient.SendAsync(request);
            var responseString = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                logger.LogError("Could not create lootlabs link {status} {body}", response.StatusCode, responseString);
                throw new CoflnetException("lootlabs_error", "Could not create lootlabs link, please try again later");
            }
            // the returned message is the aes encrypted destination and already url encoded
            var encrypted = System.Text.Json.JsonDocument.Parse(responseString).RootElement.GetProperty("message").GetString();
            return $"{lockerUrl}&puid={state}&data={encrypted}";
        }

        internal static HttpRequestMessage CreateLootlabsEncryptionRequest(string destination, string apiToken)
        {
            var request = new HttpRequestMessage(
                HttpMethod.Post,
                "https://creators.lootlabs.gg/api/public/url_encryptor")
            {
                Content = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(new { destination_url = destination }),
                    Encoding.UTF8,
                    "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiToken);
            return request;
        }

        /// <summary>Returns false when nothing was credited because of the ad reward cooldown.</summary>
        private async Task<bool> GrantAdReward(string userId, string hash)
        {
            if (await HasRecentAdReward(transactionApi, userId, DateTime.UtcNow))
            {
                logger.LogInformation("Skipping ad reward for {userId}, one was granted recently", userId);
                return false;
            }

            logger.LogInformation("Granting ad reward to session user {userId}", userId);
            await topUpApi.TopUpCustomPostAsync(userId, new CustomTopUp()
            {
                Amount = 4,
                ProductId = "compensation",
                Reference = "ad-" + hash
            });
            await userApi.UserUserIdServicePurchaseProductSlugPostAsync(
                userId,
                "starter_premium-hour",
                "ap-" + hash,
                1);
            return true;
        }

        /// <summary>
        /// Deterministic per session and hour token used to verify a lootlabs completion.
        /// The destination url carrying it is aes encrypted by lootlabs, so a user only learns a
        /// valid token after actually completing the offer and can not forge one for another account.
        /// </summary>
        private static string GetLootlabsToken(string state, long hourBucket, string apiToken)
        {
            using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(apiToken));
            var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes($"{state}|{hourBucket}"));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static bool VerifyLootlabsToken(string state, string token, string apiToken)
        {
            if (string.IsNullOrEmpty(state) || string.IsNullOrEmpty(token) || string.IsNullOrEmpty(apiToken))
                return false;
            var currentBucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600;
            // accept the current and the two previous hours so the user has time to finish the offer
            for (var bucket = currentBucket; bucket >= currentBucket - 2; bucket--)
            {
                var expected = GetLootlabsToken(state, bucket, apiToken);
                if (System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(expected)))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Purchase a service 
        /// </summary>
        /// <returns></returns>
        [Route("service/purchase")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<IActionResult> PurchaseService([FromBody] PurchaseArgs args)
        {
            var user = await GetUserOrDefault(true);
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            try
            {
                var reference = args.reference;
                var count = args.count == 0 ? 1 : args.count;
                if (string.IsNullOrEmpty(reference))
                    reference = "apiautofill" + DateTime.UtcNow;
                if (!UsesDeclaredPurchase(args))
                {
                    if (args.slotIds != null)
                        return BadRequest("Slot extensions require the service declaration.");
                    await userApi.UserUserIdServicePurchaseProductSlugPostAsync(
                        user.Id.ToString(),
                        args.slug,
                        reference,
                        count);
                    return Ok();
                }
                if (MustRejectDeclaredPurchase(
                        await HasCurrentAgreement(user.Id)))
                    return TermsAcceptanceRequired();
                var legalLocale = SubscriptionDeclarationMapper.ResolveLegalLocale(
                    args.legalLocale, GetLocale());
                var declaration = legalManifest.PremiumEarlyStart
                    ?? throw new InvalidOperationException(
                        "The Premium declaration is unavailable.");
                var agreement = legalManifest.Agreement
                    ?? throw new InvalidOperationException(
                        "The SkyCofl agreement identity is unavailable.");
                var withdrawal = legalManifest.Withdrawal
                    ?? throw new InvalidOperationException(
                        "The withdrawal identity is unavailable.");
                if (!string.Equals(
                        args.declarationVersion,
                        declaration.Version,
                        StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        "The Premium declaration changed. Review it and try again.");
                var purchaseRequest = new ServicePurchaseRequest(
                    reference: reference,
                    count: count,
                    slotIds: args.slotIds?.ToList(),
                    immediatePerformanceRequested:
                        args.immediatePerformanceRequested ?? false,
                    withdrawalConsequenceAcknowledged:
                        args.withdrawalConsequenceAcknowledged ?? false,
                    locale: legalLocale,
                    declarationVersion: declaration.Version,
                    declarationText: declaration.Locales[legalLocale],
                    declarationSha256: declaration.Sha256[legalLocale],
                    agreementId: agreement.Id,
                    agreementHash: agreement.Hash,
                    withdrawalVersion: withdrawal.Version,
                    withdrawalSha256: withdrawal.Sha256[legalLocale],
                    requestId: args.declarationRequestId);
                await userApi.UserUserIdServicePurchaseDeclaredProductSlugPostAsync(
                    user.Id.ToString(), args.slug, purchaseRequest);
                return Ok();
            }
            catch (Exception e)
            {
                throw new CoflnetException("payment_error", e.Message);
            }
        }

        internal static bool UsesDeclaredPurchase(PurchaseArgs args) =>
            !string.IsNullOrWhiteSpace(args?.declarationRequestId);

        internal static bool MustRejectDeclaredPurchase(bool hasCurrentAgreement) =>
            !TermsAcceptancePolicy.IsCurrent(hasCurrentAgreement);

        /// <summary>
        /// Get adjusted prices
        /// </summary>
        /// <returns></returns>
        [Route("premium/prices/adjusted")]
        [Obsolete("endpoint will be removed no service has adusted pricing")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<IActionResult> PurchaseService([FromBody] IEnumerable<string> slugs)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            try
            {
                var adjusted = await productsService.ProductsUserUserIdGetAsync(user.Id.ToString(), slugs.ToList());
                if (adjusted == null)
                    return NotFound();
                return Ok(adjusted);
            }
            catch (Exception e)
            {
                throw new CoflnetException("payment_error", e.Message);
            }
        }
        /// <summary>
        /// Get adjusted prices
        /// </summary>
        /// <returns></returns>
        [Route("premium/user/owns")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<Dictionary<string, Models.OwnerShip>>> GetOwnerShips([FromBody] List<string> slugsToTest)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            try
            {
                var access = await userApi.UserUserIdOwnsDetailsPostAsync(user.Id.ToString(), requestBody: slugsToTest.ToList());
                return Ok(access.Where(o => o.Value.ExpiresAt > DateTime.UtcNow).ToDictionary(o => o.Key,
                    o => new Models.OwnerShip { ExpiresAt = o.Value.ExpiresAt, OwnerId = o.Value.OwnerId,
                        SlotId = o.Value.SlotId, CanManage = o.Value.CanManage }));
            }
            catch (Exception e)
            {
                logger.LogError(e, "Error while checking ownership");
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    "Premium access could not be loaded. Please try again.");
            }
        }

        /// <summary>
        /// Get transaction history for the signed-in user. Third-party spending apps are intended
        /// to use this read-only endpoint with a Google ID token issued to their own OAuth client.
        /// </summary>
        /// <returns></returns>
        [Route("premium/transactions")]
        [HttpGet]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<IEnumerable<CoinTransaction>>> GetTransactions()
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            try
            {
                if (user.Id == 28258)
                    throw new CoflnetException("unavailable", "No transactions available for this user");
                var transactions = await transactionApi.TransactionUUserIdGetAsync(user.Id.ToString());
                if (transactions == null)
                    return NotFound();
                return Ok(transactions);
            }
            catch (Exception e)
            {
                throw new CoflnetException("payment_error", e.Message);
            }
        }
        /// <summary>
        /// Purchase a service 
        /// </summary>
        /// <param name="subscriptionSlug">Slug of the subscription plan</param>
        /// <param name="creatorCode">Optional creator code</param>
        /// <param name="discountcode">Optional discount code</param>
        /// <param name="assignSlots">Return to the slot management page after checkout</param>
        /// <param name="provider">stripe, paypal or lemonsqueezy; defaults to lemonsqueezy</param>
        /// <param name="country">Optional ISO country the buyer selected; defaults to the request country</param>
        /// <param name="declaration">Optional early performance declaration (withdrawal right); required by Payments once its enforcement is on</param>
        /// <returns></returns>
        [Route("premium/subscription/{subscriptionSlug}")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TopUpIdResponse>> PurchaseServiceSubscription(string subscriptionSlug, string creatorCode = null, string discountcode = null, bool assignSlots = false, string provider = null, string country = null, [FromBody] SubscriptionDeclarationArgs declaration = null)
        {
            if (!SubscriptionCheckoutRouter.TryNormalize(provider, out var normalizedProvider))
                return BadRequest("Unknown subscription provider");
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            try
            {
                TopUpOptions options = GetOptions(new(), user);
                options.CreatorCode = creatorCode;
                options.EnableTrial = false;
                options.DiscountCode = discountcode;
                if (assignSlots)
                    options.SuccessUrl = "https://sky.coflnet.com/account?slots=checkout#purchased-slots";
                options.Country = NormalizeCountry(country);
                options.Region = RequestBuyerRegion(country);
                options.ServicePerformanceDeclaration = SubscriptionDeclarationMapper.ToDeclaration(
                    declaration, GetLocale(), legalManifest.PremiumEarlyStart, legalManifest.Agreement, legalManifest.Withdrawal);
                var link = await SubscriptionCheckoutRouter.Subscribe(topUpApi, normalizedProvider, user.Id.ToString(), subscriptionSlug, options);
                return Ok(link);
            }
            catch (Exception e)
            {
                // Payments explains country mismatches and unavailable providers in the error body.
                var message = PaymentErrorMessage(e);
                var slug = SubscriptionDeclarationMapper.DeclarationErrorSlug(message);
                throw new CoflnetException(slug ?? "payment_error", message);
            }
        }
        /// <summary>Gets the country of the caller as seen by Cloudflare; never cached.</summary>
        /// <returns>The two letter country, null when unknown</returns>
        [HttpGet]
        [Route("premium/country")]
        [ProducesResponseType(typeof(CountryResponse), 200)]
        public CountryResponse GetCountry()
        {
            Request.Headers.TryGetValue("cf-ipcountry", out StringValues ipCountry);
            // A CDN keys by url and would hand one visitor's country to every other visitor
            Response.Headers["Cache-Control"] = "private, no-store";
            return new CountryResponse { Country = CountryOfRequest(ipCountry.ToString()) };
        }

        /// <summary>The Cloudflare country; null when missing, XX (unknown) or T1 (Tor)</summary>
        internal static string CountryOfRequest(string ipCountry)
        {
            var country = NormalizeCountry(ipCountry);
            return country == "XX" ? null : country;
        }

        /// <summary>Gets the subscription providers the buyer can choose for a plan.</summary>
        /// <param name="country">ISO country of the buyer</param>
        /// <param name="productSlug">Optional plan slug; PayPal is only offered for plans it supports</param>
        [HttpGet]
        [Route("premium/subscription/providers")]
        public async Task<IEnumerable<SubscriptionProviderOption>> GetSubscriptionProviders(string country = null, string productSlug = null)
        {
            var buyerCountry = RequestBuyerCountry(country);
            var region = RequestBuyerRegion(country);
            return await FallbackWhenPaymentsLacksEndpoint(
                () => topUpApi.TopUpSubscribeProvidersGetAsync(buyerCountry, productSlug, region),
                new List<SubscriptionProviderOption>());
        }

        /// <summary>
        /// A Payments version without the endpoint answers 404; the website then keeps the Lemon Squeezy
        /// checkout and shows no promotion, so answer "nothing new" instead of a 500 on every premium page view.
        /// </summary>
        internal static async Task<T> FallbackWhenPaymentsLacksEndpoint<T>(Func<Task<T>> call, T fallback)
        {
            try
            {
                return await call();
            }
            catch (Coflnet.Payments.Client.Client.ApiException e) when (e.ErrorCode == 404)
            {
                return fallback;
            }
        }

        /// <summary>Gets the promotion applied automatically to new subscriptions.</summary>
        /// <param name="country">ISO country of the buyer</param>
        /// <returns>The discount, or 204 when there is none</returns>
        [HttpGet]
        [Route("premium/discount/auto")]
        [ProducesResponseType(typeof(AutoDiscount), 200)]
        [ProducesResponseType(204)]
        public async Task<ActionResult<AutoDiscount>> GetAutoDiscount(string country = null, [FromServices] IMemoryCache cache = null)
        {
            var normalizedCountry = RequestBuyerCountry(country);
            var region = RequestBuyerRegion(country);
            var discount = await cache.GetOrCreateAsync(AutoDiscountCacheKey(normalizedCountry, region), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(60);
                return FallbackWhenPaymentsLacksEndpoint(() => topUpApi.TopUpDiscountAutoGetAsync(normalizedCountry, region), (AutoDiscount)null);
            });
            if (discount == null)
                return NoContent();
            return Ok(discount);
        }

        internal static string AutoDiscountCacheKey(string country, string region = null)
            => "premium-auto-discount-" + country + (region == null ? "" : "-" + region);

        internal string RequestBuyerRegion(string country)
        {
            Request.Headers.TryGetValue("cf-ipcountry", out StringValues ipCountry);
            Request.Headers.TryGetValue("cf-region-code", out StringValues regionCode);
            return BuyerRegion(country, ipCountry.ToString(), regionCode.ToString());
        }

        /// <summary>
        /// The Cloudflare region of the IP, only when the buyer country is the IP country; a selected
        /// country elsewhere must not inherit the region of the IP.
        /// </summary>
        internal static string BuyerRegion(string country, string ipCountry, string regionCode)
        {
            var buyerCountry = BuyerCountry(country, ipCountry);
            if (buyerCountry == null || buyerCountry != NormalizeCountry(ipCountry))
                return null;
            return NormalizeRegion(regionCode);
        }

        /// <summary>1-3 upper case ASCII letters or digits (ISO 3166-2 subdivision without country prefix) or null.</summary>
        internal static string NormalizeRegion(string region)
        {
            var trimmed = region?.Trim();
            if (trimmed is not { Length: >= 1 and <= 3 } || !trimmed.All(char.IsAsciiLetterOrDigit))
                return null;
            return trimmed.ToUpperInvariant();
        }

        private string RequestBuyerCountry(string country)
        {
            Request.Headers.TryGetValue("cf-ipcountry", out StringValues ipCountry);
            return BuyerCountry(country, ipCountry.ToString());
        }

        /// <summary>
        /// The selected country, else the Cloudflare IP country. Without any country Payments would list
        /// every direct provider, so a buyer who can only use Lemon Squeezy would see promotion prices.
        /// </summary>
        internal static string BuyerCountry(string country, string ipCountry)
        {
            return NormalizeCountry(country) ?? NormalizeCountry(ipCountry);
        }

        /// <summary>Two letter upper case country or null; keeps the cache key space bounded.</summary>
        internal static string NormalizeCountry(string country)
        {
            var trimmed = country?.Trim();
            if (trimmed is not { Length: 2 } || !trimmed.All(char.IsAsciiLetter))
                return null;
            return trimmed.ToUpperInvariant();
        }

        internal static PremiumSubscription ToPremiumSubscription(UserSubscription s) => new()
        {
            ExternalId = s.ExternalId,
            EndsAt = s.EndsAt,
            ProductName = s.Product?.Title,
            SlotCount = s.Product?.SlotCount ?? 0,
            PaymentAmount = s.PaymentAmount,
            RenewsAt = s.RenewsAt,
            CreatedAt = s.CreatedAt,
            ProviderSlug = s.ProviderSlug,
            ManageUrl = s.ManageUrl,
            CanResume = s.CanResume,
            CanChangePlan = s.CanChangePlan,
            Currency = s.Currency,
            CurrentTermEndsAt = s.CurrentTermEndsAt,
            CanExtendLongTerm = s.CanExtendLongTerm,
            ExtensionPrice = (decimal)s.ExtensionPrice,
            ExtensionTaxTreatment = s.ExtensionTaxTreatment,
            RenewalPrice = (decimal)s.RenewalPrice,
            ExtendedUntil = s.ExtendedUntil,
            TermWeeks = s.Product == null ? null : TermWeeksOf(s.Product.OwnershipSeconds)
        };

        /// <summary>Term length in weeks with the ranges Payments uses to classify a plan: 4, 13 or 52; null otherwise.</summary>
        internal static int? TermWeeksOf(long ownershipSeconds) => ownershipSeconds switch
        {
            >= 2332800 and <= 2678400 => 4,
            >= 7516800 and <= 8035200 => 13,
            31536000 => 52,
            _ => null
        };

        /// <summary>Gets the current user's subscriptions.</summary>
        [HttpGet]
        [Route("premium/subscription")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<PremiumSubscription[]>> GetSubscription()
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");

            var subscriptions = await subscriptionApi.ApiSubscriptionUUserIdGetAsync(user.Id.ToString());
            var publicSubscriptions = subscriptions.Select(ToPremiumSubscription).ToArray();
            return Ok(publicSubscriptions);
        }

        /// <summary>Cancels a subscription.</summary>
        [HttpDelete]
        [Route("premium/subscription/{externalId}")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult> CancelSubscription(string externalId)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");

            await subscriptionApi.ApiSubscriptionCancelSubscriptionIdDeleteAsync(externalId, user.Id.ToString());
            return Ok();
        }

        /// <summary>Reactivates a subscription.</summary>
        [HttpPut]
        [Route("premium/subscription/{externalId}/reactivate")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult> ReactivateSubscription(string externalId)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            try
            {
                await subscriptionApi.ApiSubscriptionResumeSubscriptionIdPostAsync(externalId, user.Id.ToString());
            }
            catch (Exception e)
            {
                throw new CoflnetException("reactivate_failed", e.Message);
            }
            return Ok();
        }

        /// <summary>
        /// Renews a 13 or 52 week subscription for another term instead of continuing every 4 weeks.
        /// Stripe extends immediately, PayPal returns an approval url the buyer has to be redirected to.
        /// </summary>
        /// <param name="externalId">External id of the subscription as listed by the subscription endpoint</param>
        /// <param name="declaration">Early performance declaration, the same body the subscription checkout takes</param>
        /// <returns>Whether the term was extended or where to approve the extension</returns>
        [HttpPost]
        [Route("premium/subscription/{externalId}/extend")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        [ProducesResponseType(typeof(SubscriptionExtensionResponse), 200)]
        [ProducesResponseType(StatusCodes.Status428PreconditionRequired)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult<SubscriptionExtensionResponse>> ExtendSubscription(string externalId, [FromBody] SubscriptionDeclarationArgs declaration)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            SubscriptionExtensionRequest request;
            try
            {
                request = BuildExtensionRequest(
                    externalId, declaration, GetLocale(), legalManifest.PremiumEarlyStart, legalManifest.Agreement, legalManifest.Withdrawal);
            }
            catch (InvalidOperationException e)
            {
                // the manifest changed while the page was open, same answer as the checkout
                throw new CoflnetException("payment_error", e.Message);
            }
            return await RequestExtension(subscriptionApi, user.Id.ToString(), externalId, request, logger);
        }

        internal static SubscriptionExtensionRequest BuildExtensionRequest(
            string externalId,
            SubscriptionDeclarationArgs declaration,
            string requestLocale,
            LegalDeclarationSnapshot earlyStart,
            LegalAgreementSnapshot agreement,
            LegalDocumentSnapshot withdrawal)
        {
            var mapped = SubscriptionDeclarationMapper.ToDeclaration(declaration, requestLocale, earlyStart, agreement, withdrawal)
                ?? throw new CoflnetException("service_performance_declaration_required",
                    "The extension needs the early performance declaration.");
            return new(mapped, ExtensionReturnUrl(externalId), ExtensionCancelUrl(externalId));
        }

        internal static string ExtensionReturnUrl(string externalId) =>
            $"https://sky.coflnet.com/account?extended={Uri.EscapeDataString(externalId)}";

        internal static string ExtensionCancelUrl(string externalId) =>
            $"https://sky.coflnet.com/account?extend={Uri.EscapeDataString(externalId)}";

        internal static async Task<SubscriptionExtensionResponse> RequestExtension(
            ISubscriptionApi api, string userId, string externalId, SubscriptionExtensionRequest request, ILogger logger = null)
        {
            SubscriptionExtensionResult result;
            try
            {
                result = await api.ApiSubscriptionUUserIdSubscriptionIdExtendPostAsync(userId, externalId, request);
            }
            catch (Coflnet.Payments.Client.Client.ApiException ex)
            {
                throw ToExtensionException(ex);
            }
            if (result.ApprovalUrl != null && !IsPayPalUrl(result.ApprovalUrl))
            {
                logger?.LogError("Payments returned an approval url outside paypal.com for a subscription extension");
                throw new CoflnetException("extension_failed", "The extension could not be started. Try again later.");
            }
            return new SubscriptionExtensionResponse
            {
                Extended = result.Extended,
                ApprovalUrl = result.ApprovalUrl,
                TermEndsAt = result.TermEndsAt,
                ExtendedUntil = result.ExtendedUntil
            };
        }

        internal static bool IsPayPalUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return false;
            return uri.Host == "paypal.com" || uri.Host.EndsWith(".paypal.com", StringComparison.Ordinal);
        }

        private static CoflnetException ToExtensionException(Coflnet.Payments.Client.Client.ApiException ex)
        {
            if (ex.ErrorCode is < 400 or >= 500)
                return new CoflnetException("extension_failed", "The extension could not be started. Try again later.");
            var message = PaymentErrorMessage(ex);
            var slug = SubscriptionDeclarationMapper.DeclarationErrorSlug(message)
                ?? (message == "extension_unavailable" ? "extension_unavailable" : "extension_failed");
            return new CoflnetException(slug, message);
        }

        /// <summary>
        /// Lists the longer terms (13 or 52 weeks of the same tier) a running subscription can switch to now:
        /// what each charges now, how the paid days left are kept and how it continues every 4 weeks afterwards.
        /// An empty list comes with an unavailableReason.
        /// </summary>
        /// <param name="externalId">External id of the subscription as listed by the subscription endpoint</param>
        /// <returns>The terms that can be switched to</returns>
        [HttpGet]
        [Route("premium/subscription/{externalId}/terms")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        [ProducesResponseType(typeof(SubscriptionTermOptionsResponse), 200)]
        public async Task<ActionResult<SubscriptionTermOptionsResponse>> GetSubscriptionTerms(string externalId)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            return await RequestTermOptions(subscriptionApi, user.Id.ToString(), externalId);
        }

        /// <summary>
        /// Switches a running subscription to a longer term, charged now; the paid days left are kept on top.
        /// Stripe completes it or returns the page to confirm the payment at, PayPal returns an approval url.
        /// Rejections carry a slug such as term_switch_price_changed when the price shown is no longer the price charged.
        /// </summary>
        /// <param name="externalId">External id of the subscription as listed by the subscription endpoint</param>
        /// <param name="args">The term, the early performance declaration and the price shown to the buyer</param>
        /// <returns>Whether the term was switched or where to pay or approve it</returns>
        [HttpPost]
        [Route("premium/subscription/{externalId}/term")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        [ProducesResponseType(typeof(SubscriptionTermSwitchResponse), 200)]
        [ProducesResponseType(StatusCodes.Status428PreconditionRequired)]
        [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
        public async Task<ActionResult<SubscriptionTermSwitchResponse>> SwitchSubscriptionTerm(string externalId, [FromBody] SubscriptionTermSwitchArgs args)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            SubscriptionTermSwitchRequest request;
            try
            {
                request = BuildTermSwitchRequest(
                    externalId, args, GetLocale(), legalManifest.PremiumEarlyStart, legalManifest.Agreement, legalManifest.Withdrawal);
            }
            catch (InvalidOperationException e)
            {
                // the manifest changed while the page was open, same answer as the checkout
                throw new CoflnetException("payment_error", e.Message);
            }
            return await RequestTermSwitch(subscriptionApi, user.Id.ToString(), externalId, request, logger);
        }

        internal static SubscriptionTermSwitchRequest BuildTermSwitchRequest(
            string externalId,
            SubscriptionTermSwitchArgs args,
            string requestLocale,
            LegalDeclarationSnapshot earlyStart,
            LegalAgreementSnapshot agreement,
            LegalDocumentSnapshot withdrawal)
        {
            if (args == null)
                throw new CoflnetException("term_switch_failed", "The request body is missing.");
            var declaration = SubscriptionDeclarationMapper.ToDeclaration(args.Declaration, requestLocale, earlyStart, agreement, withdrawal)
                ?? throw new CoflnetException("service_performance_declaration_required",
                    "The term switch needs the early performance declaration.");
            var expected = args.ExpectedChargedNow
                ?? throw new CoflnetException("expected_charged_now_required", "The price shown to the buyer is required.");
            return new(args.Weeks, declaration, (double)expected, TermSwitchReturnUrl(externalId), TermSwitchCancelUrl(externalId));
        }

        internal static string TermSwitchReturnUrl(string externalId) =>
            $"https://sky.coflnet.com/account?switched={Uri.EscapeDataString(externalId)}";

        internal static string TermSwitchCancelUrl(string externalId) =>
            $"https://sky.coflnet.com/account?switch={Uri.EscapeDataString(externalId)}";

        internal static async Task<SubscriptionTermOptionsResponse> RequestTermOptions(
            ISubscriptionApi api, string userId, string externalId)
        {
            Coflnet.Payments.Client.Model.SubscriptionTermOptions options;
            try
            {
                options = await api.ApiSubscriptionUUserIdSubscriptionIdTermsGetAsync(userId, externalId);
            }
            catch (Coflnet.Payments.Client.Client.ApiException ex)
            {
                throw ToTermSwitchException(ex);
            }
            return new SubscriptionTermOptionsResponse
            {
                SubscriptionId = options.SubscriptionId,
                CurrentWeeks = options.CurrentWeeks,
                CurrentAccessEndsAt = options.CurrentAccessEndsAt,
                UnavailableReason = options.UnavailableReason,
                Pending = ToSafePending(options.Pending),
                Terms = (options.Terms ?? []).Select(ToTermOption).ToList()
            };
        }

        /// <summary>A pending switch is only passed on with a payment link the website may redirect to (same allowlist as the switch itself)</summary>
        private static SubscriptionTermSwitchResponse ToSafePending(Coflnet.Payments.Client.Model.SubscriptionTermSwitchResult pending)
        {
            if (pending == null)
                return null;
            if (pending.ApprovalUrl != null && !IsPaymentApprovalUrl(pending.ApprovalUrl))
                throw new CoflnetException("term_switch_failed", "The pending term switch has an unexpected payment link. Please contact support.");
            return ToSwitchResponse(pending);
        }

        private static SubscriptionTermOptionResponse ToTermOption(Coflnet.Payments.Client.Model.SubscriptionTermOption t) => new()
        {
            Weeks = t.Weeks,
            ProductSlug = t.ProductSlug,
            Title = t.Title,
            RegularPrice = (decimal)t.RegularPrice,
            ChargedNow = (decimal)t.ChargedNow,
            Currency = t.Currency,
            TaxTreatment = t.TaxTreatment,
            Promotion = t.Promotion == null ? null : new SubscriptionTermPromotionResponse
            {
                Code = t.Promotion.Code,
                Name = t.Promotion.Name,
                AmountType = t.Promotion.AmountType,
                Amount = (decimal)t.Promotion.Amount,
                ExpiresAt = t.Promotion.ExpiresAt
            },
            CurrentAccessEndsAt = t.CurrentAccessEndsAt,
            NewAccessEndsAt = t.NewAccessEndsAt,
            CarriedOverDays = t.CarriedOverDays,
            FirstRenewalAt = t.FirstRenewalAt,
            RenewsAsProductSlug = t.RenewsAsProductSlug,
            RenewalPrice = (decimal)t.RenewalPrice,
            RenewalWeeks = t.RenewalWeeks
        };

        private static SubscriptionTermSwitchResponse ToSwitchResponse(SubscriptionTermSwitchResult r) => new()
        {
            Switched = r.Switched,
            Status = r.Status,
            ApprovalUrl = r.ApprovalUrl,
            Weeks = r.Weeks,
            ProductSlug = r.ProductSlug,
            ChargedNow = (decimal)r.ChargedNow,
            Currency = r.Currency,
            TaxTreatment = r.TaxTreatment,
            PromotionCode = r.PromotionCode,
            AccessUntil = r.AccessUntil,
            FirstRenewalAt = r.FirstRenewalAt,
            RenewsAsProductSlug = r.RenewsAsProductSlug,
            RenewalPrice = (decimal)r.RenewalPrice,
            RenewalWeeks = r.RenewalWeeks
        };

        internal static async Task<SubscriptionTermSwitchResponse> RequestTermSwitch(
            ISubscriptionApi api, string userId, string externalId, SubscriptionTermSwitchRequest request, ILogger logger = null)
        {
            SubscriptionTermSwitchResult result;
            try
            {
                result = await api.ApiSubscriptionUUserIdSubscriptionIdTermPostAsync(userId, externalId, request);
            }
            catch (Coflnet.Payments.Client.Client.ApiException ex)
            {
                throw ToTermSwitchException(ex);
            }
            if (result.ApprovalUrl != null && !IsPaymentApprovalUrl(result.ApprovalUrl))
            {
                logger?.LogError("Payments returned an approval url outside stripe and paypal for a term switch");
                throw new CoflnetException("term_switch_failed", "The term switch could not be started. Try again later.");
            }
            return ToSwitchResponse(result);
        }

        private static readonly HashSet<string> TermSwitchSlugs =
        [
            "term_switch_unavailable", "subscription_not_active", "extension_booked", "term_not_paid", "no_longer_term",
            "term_switch_not_offered", "subscription_not_switchable", "term_switch_pending", "term_switch_price_changed",
            "renewal_due", "expected_charged_now_required"
        ];

        private static readonly string[] StripeHosts = ["invoice.stripe.com", "checkout.stripe.com", "billing.stripe.com"];

        /// <summary>Whether the url is an https page of Stripe's hosted invoice, checkout or billing portal.</summary>
        internal static bool IsStripeUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return false;
            return StripeHosts.Contains(uri.Host);
        }

        internal static bool IsPaymentApprovalUrl(string url) => IsStripeUrl(url) || IsPayPalUrl(url);

        private static CoflnetException ToTermSwitchException(Coflnet.Payments.Client.Client.ApiException ex)
        {
            if (ex.ErrorCode is < 400 or >= 500)
                return new CoflnetException("term_switch_failed", "Switching the term is not available right now. Try again later.");
            var message = PaymentErrorMessage(ex);
            var slug = SubscriptionDeclarationMapper.DeclarationErrorSlug(message)
                ?? (TermSwitchSlugs.Contains(message) ? message : "term_switch_failed");
            return new CoflnetException(slug, message);
        }

        private ObjectResult TermsAcceptanceRequired()
        {
            if (!TermsAcceptancePolicy.IsEffective())
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    slug = "terms_publication_unavailable",
                    message = "New purchases and subscription changes are temporarily unavailable because the Terms publication time is not configured."
                });
            return StatusCode(StatusCodes.Status428PreconditionRequired, new
            {
                slug = "terms_acceptance_required",
                message = "Accept the current SkyCofl Agreement at https://sky.coflnet.com/premium before starting a new purchase, top-up, upgrade, subscription reactivation or subscription renewal.",
                agreementId = TermsAcceptancePolicy.CurrentAgreementId,
                version = TermsAcceptancePolicy.CurrentVersion,
                hash = TermsAcceptancePolicy.CurrentHash,
                agreementUrl = TermsAcceptancePolicy.CurrentAgreementUrl
            });
        }

        private static async Task<bool> MustRejectNewContract(
            int userId,
            IConfiguration configuration) =>
            MustRejectNewContract(
                await HasCurrentAgreement(userId),
                configuration);

        internal static bool MustRejectNewContract(
            bool hasCurrentAgreement,
            IConfiguration configuration) =>
            configuration?.GetValue<bool>(
                "LEGAL:ENFORCE_CURRENT_TERMS") == true
            && !TermsAcceptancePolicy.CanStartNewContract(hasCurrentAgreement);

        private static async Task<bool> HasCurrentAgreement(int userId)
        {
            if (string.IsNullOrEmpty(TermsAcceptancePolicy.CurrentHash))
                return false;
            return await UserService.Instance.GetAgreementAcceptance(
                userId,
                TermsAcceptancePolicy.CurrentAgreementId,
                TermsAcceptancePolicy.CurrentHash) != null;
        }

        /// <summary>Switches a subscription to another tier.</summary>
        [HttpPut]
        [Route("premium/subscription/{externalId}/switch")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<SubscriptionChangeResult>> SwitchSubscriptionTier(string externalId, [FromQuery] string targetProductSlug)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            if (await MustRejectNewContract(user.Id, configuration))
                return TermsAcceptanceRequired();
            if (string.IsNullOrWhiteSpace(targetProductSlug))
                return BadRequest("Select a subscription plan.");
            return await ForwardSubscriptionResponse(subscriptionApi.ApiSubscriptionSubscriptionIdSwitchPutAsync(
                externalId, userId: user.Id.ToString(), targetProductSlug: targetProductSlug));
        }

        /// <summary>Gets the available plan changes for an owned subscription.</summary>
        [HttpGet("premium/subscription/{externalId}/plans")]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<List<SubscriptionPlan>>> GetSubscriptionPlans(string externalId)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            return await ForwardSubscriptionResponse(subscriptionApi.ApiSubscriptionSubscriptionIdPlansGetAsync(
                externalId, userId: user.Id.ToString()));
        }

        internal static async Task<ActionResult<T>> ForwardSubscriptionResponse<T>(Task<T> request)
        {
            try
            {
                return await request;
            }
            catch (Coflnet.Payments.Client.Client.ApiException ex) when (ex.ErrorCode is >= 400 and <= 599)
            {
                return new ContentResult { StatusCode = ex.ErrorCode, ContentType = "application/json",
                    Content = ex.ErrorContent as string };
            }
        }

        private async Task<GoogleUser?> GetUserOrDefault(bool isPurchase = false, bool authenticatedOnly = false)
        {
            if (authenticatedOnly)
                return User.Identity?.IsAuthenticated == true && int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
                    ? new GoogleUser { Id = id }
                    : null;

            if (!Request.Headers.TryGetValue("GoogleToken", out StringValues value)
                && !Request.Headers.TryGetValue("Authorization", out value))
                return null;
            return await tokenService.GetUserWithToken(value, isPurchase);
        }

        /// <summary>
        /// Check if the caller's IP is currently blacklisted
        /// </summary>
        [HttpGet]
        [Route("blacklist/status")]
        public IActionResult GetBlacklistStatus([FromServices] IScrapingDetectionService scrapingDetector)
        {
            var ip = GetClientIp();
            var banned = !string.IsNullOrEmpty(ip) && scrapingDetector.IsIpBanned(ip);
            return Ok(new { ip, banned });
        }

        /// <summary>
        /// Unblock the caller's IP. Requires Premium+ subscription.
        /// </summary>
        [HttpPost]
        [Route("blacklist/unblock")]
        public async Task<IActionResult> UnblockIp([FromServices] IScrapingDetectionService scrapingDetector, [FromServices] PremiumTierService premiumTierService)
        {
            if (!await premiumTierService.HasPremiumPlus(this))
                return StatusCode(403, new { error = "premium_plus_required", message = "You need an active Premium+ subscription to unblock your IP.", premiumUrl = "https://sky.coflnet.com/premium" });

            var ip = GetClientIp();
            if (string.IsNullOrEmpty(ip))
                return BadRequest(new { error = "no_ip", message = "Could not determine your IP address." });

            var wasUnbanned = scrapingDetector.UnbanIp(ip);
            return Ok(new { ip, unblocked = true, wasBanned = wasUnbanned });
        }

        private string GetClientIp()
        {
            if (Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp))
                return cfIp.ToString().Split(',').First().Trim();
            if (Request.Headers.TryGetValue("X-Forwarded-For", out var xff))
                return xff.ToString().Split(',').First().Trim();
            return HttpContext.Connection.RemoteIpAddress?.ToString();
        }
    }
}
