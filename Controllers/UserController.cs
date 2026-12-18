using System;
using System.Threading.Tasks;
using Coflnet.Sky.Api;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using IndexerTermsAcceptance = Coflnet.Sky.Indexer.Client.Model.TermsAcceptance;
using IndexerUserApi = Coflnet.Sky.Indexer.Client.Api.IUserApi;

namespace Coflnet.Sky.Api.Controller;

#nullable enable
    /// <summary>
    /// Endpoints for flips
    /// </summary>
    [ApiController]
    [Route("api/user")]
    [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
    public class UserController : ControllerBase
    {
        private GoogletokenService tokenService;
        private SettingsService settingsService;
        private AccountDeletionService accountDeletionService;
        private readonly LegalManifestService legalManifest;

        /// <summary>
        /// Creates a new instance of <see cref="UserController"/>
        /// </summary>
        /// <param name="premiumService"></param>
        /// <param name="settingsService"></param>
        /// <param name="accountDeletionService"></param>
        /// <param name="legalManifest">Verified agreements for sign-in and purchases.</param>
        public UserController(
            GoogletokenService premiumService,
            SettingsService settingsService,
            AccountDeletionService accountDeletionService,
            LegalManifestService legalManifest)
        {
            this.tokenService = premiumService;
            this.settingsService = settingsService;
            this.accountDeletionService = accountDeletionService;
            this.legalManifest = legalManifest;
        }

        /// <summary>
        /// Get the users privacy settings (requires google token)
        /// </summary>
        /// <returns></returns>
        [Route("privacy")]
        [HttpGet]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<PrivacySettings>> GetPrivacySettings()
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            return await settingsService.GetCurrentValue(user.Id.ToString(), "privacySettings", () => new PrivacySettings()
            {
                CollectInventory = true,
                ExtendDescriptions = true,
                ChatRegex = "^(�r�eSell Offer|�r�6[Bazaar]|�r�cCancelled|�r�6Bazaar!|�r�eYou collected|�6[Auction]|�r�eBIN Auction started|�r�eYou �r�ccancelled|[Test]| - | + |Trade completed).*",
                CollectChat = true,
                CollectScoreboard = true,
                CollectChatClicks = true,
                CommandPrefixes = new string[] { "/cofl", "/colf", "/ch" },
                AutoStart = true
            });
        }

        /// <summary>
        /// Update users privacy settings (requires google token)
        /// </summary>
        /// <param name="settings">The new settings</param>
        /// <returns></returns>
        [Route("privacy")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult> SetPrivacySettings(PrivacySettings settings)
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            await settingsService.UpdateSetting(user.Id.ToString(), "privacySettings", settings);
            return Ok();
        }

        /// <summary>
        /// Returns whether the authenticated user has accepted the current
        /// SkyCofl Agreement Root.
        /// </summary>
        [Route("terms")]
        [HttpGet]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TermsStatus>> GetTermsStatus(
            [FromQuery] string locale = "en")
        {
            var user = await GetUserOrDefault();
            if (user == default)
                return Unauthorized("no googletoken header");
            var policy = legalManifest.Policy;
            var acceptance = await legalManifest.GetAcceptance(user.Id, policy.Active?.Agreement);
            var canContinue = acceptance != null
                || await UserService.Instance.CanSignInUnderPriorAgreement(user);
            return Ok(policy.GetStatus(
                acceptance != null,
                acceptance?.AcceptedAtUtc,
                locale: locale,
                canContinueWithoutAccepting: canContinue));
        }

        /// <summary>
        /// Records an express acceptance of the exact current SkyCofl
        /// Agreement Root.
        /// </summary>
        [Route("terms")]
        [HttpPost]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<TermsStatus>> AcceptTerms(
            AcceptTermsRequest request,
            [FromServices] IndexerUserApi indexerUserApi,
            [FromQuery] string locale = "en")
        {
            if (request is null)
                return BadRequest("request body is required");
            var user = await GetUserOrDefault(siteOnly: true);
            if (user == default)
                return Unauthorized("no googletoken header");
            var policy = legalManifest.Policy;
            var existing = await legalManifest.GetAcceptance(user.Id, policy.Active?.Agreement);
            var canContinue = existing != null
                || await UserService.Instance.CanSignInUnderPriorAgreement(user);
            var manifest = policy.ForAcceptance(canContinue);
            if (manifest == null)
                return Conflict(new
                {
                    slug = "terms_not_effective",
                    message = "This SkyCofl agreement is not yet available for acceptance.",
                    effectiveAtUtc = policy.Pending?.Agreement.EffectiveFromUtc
                });
            var agreement = manifest.Agreement;
            if (!string.Equals(
                    request.Hash,
                    agreement.Hash,
                    StringComparison.OrdinalIgnoreCase))
                return Conflict(new
                {
                    slug = "terms_version_changed",
                    message = "The SkyCofl agreement changed. Review the current version before accepting.",
                    current = policy.GetStatus(
                        existing != null,
                        existing?.AcceptedAtUtc,
                        locale: locale,
                        canContinueWithoutAccepting: canContinue)
                });
            var source = TermsAcceptancePolicy.NormalizeAcceptanceSource(
                request.Source,
                locale);
            var acceptedAtUtc = DateTime.UtcNow;
            await indexerUserApi.UserUserIdAgreementsAgreementPostAsync(
                user.Id,
                agreement.Id,
                new IndexerTermsAcceptance(
                agreement.Version,
                agreement.Hash,
                acceptedAtUtc,
                source));
            return Ok(policy.GetStatus(
                true,
                acceptedAtUtc,
                locale: locale,
                canContinueWithoutAccepting: true,
                acceptedManifest: manifest));
        }

        /// <summary>
        /// Deletes the caller's account (requires google token).
        /// See <see cref="AccountDeletionService"/> for exactly what this does and does not cover -
        /// it cascades what SkyApi and SkyIndexer can reach (account record, connected minecraft
        /// accounts, player state, settings incl. privacy settings), but purchase history is kept
        /// where legally required and some other Coflnet services are not wired into the cascade yet.
        /// Because of that this is never a guarantee of full erasure across every downstream service -
        /// the response lists what was erased and what is retained.
        /// </summary>
        /// <returns>202 Accepted with a breakdown of what was erased/retained</returns>
        [Route("me")]
        [HttpDelete]
        [Microsoft.AspNetCore.Authorization.Authorize]
        public async Task<ActionResult<AccountDeletionResult>> DeleteAccount()
        {
            var user = await GetUserOrDefault(siteOnly: true);
            if (user == default)
                return Unauthorized("no googletoken header");
            var result = await accountDeletionService.DeleteAccount(user);
            return Accepted(result);
        }

        private async Task<GoogleUser?> GetUserOrDefault(bool siteOnly = false)
        {
            if (!Request.Headers.TryGetValue("GoogleToken", out StringValues value)
                && !Request.Headers.TryGetValue("Authorization", out value))
                return null;
            if (siteOnly && GoogletokenService.IsDelegated(value.ToString()))
                return null;
            return await tokenService.GetUserWithToken(value);
        }
    }
