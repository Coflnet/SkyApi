using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Microsoft.IdentityModel.Tokens;
using ErrorResponse = Coflnet.Sky.Core.ErrorResponse;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Client;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Controller;

/// <summary>The current verified account's advisor, including settings for kinds hidden by default.</summary>
public record AdvisorView(string PlayerId, string PlayerName, RecommendationPlan Plan, List<RecommendationKindInfo> Kinds, RecommendationPreferences Preferences);

/// <summary>Supply disabled and optionally a snooze duration or the next Derpy term.</summary>
public record AdvisorPreferenceUpdate([property: Newtonsoft.Json.JsonRequired] bool Disabled, int? SnoozeMinutes, string Until);

/// <summary>
/// Personal profit advice for the user's most recently used verified Minecraft account. Requires Premium, the upgrade
/// kinds require Premium+. Same split as <c>GuideAccess</c> of <c>/cofl optimize</c> in SkyModCommands, change both together.
/// </summary>
[ApiController]
[Route("api/advisor")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType(typeof(ErrorResponse), 401)]
[ProducesResponseType(typeof(ErrorResponse), 403)]
[ProducesResponseType(typeof(ErrorResponse), 404)]
[ProducesResponseType(typeof(ErrorResponse), 409)]
[ProducesResponseType(typeof(ErrorResponse), 503)]
public class AdvisorController(TokenService sessions, PremiumTierService premium, IVerifiedAccountResolver accounts,
    IRecommendationApi api, ILogger<AdvisorController> logger) : ControllerBase
{
    /// <summary>A partial plan can have pending providers. Read again for their results.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(AdvisorView), 200)]
    public Task<ActionResult<AdvisorView>> Get() => ForPlayer<AdvisorView>(null, null, async (id, name, ct) =>
    {
        var plan = api.RecommendationPlayerPlayerIdGetAsync(id, 0, ct);
        var kinds = api.RecommendationKindsGetAsync(0, ct);
        var preferences = api.RecommendationPlayerPlayerIdPreferencesGetAsync(id, 0, ct);
        await Task.WhenAll(plan, kinds, preferences);
        var current = await plan;
        if (current == null || await kinds == null || await preferences == null)
            return null;
        // A failed provider can include an internal exception message. The browser only needs its state.
        foreach (var status in current.ProviderStatus ?? [])
            status.Error = null;
        return new AdvisorView(id, name, current, await kinds, await preferences);
    });

    private static bool IsUpgrade(string kind) => kind?.ToLowerInvariant() is "upgrade_stat" or "upgrade_modifier" or "task_unlock";

    private static void RemoveUpgrades(object result)
    {
        if (result is AdvisorView view)
        {
            RemoveUpgrades(view.Plan);
            view.Kinds.RemoveAll(k => IsUpgrade(k.Kind));
        }
        var preferences = result as RecommendationPreferences ?? (result as AdvisorView)?.Preferences;
        preferences?.Entries?.RemoveAll(e => IsUpgrade(e.Kind));
    }

    private static void RemoveUpgrades(RecommendationPlan plan)
    {
        plan.Checklist?.RemoveAll(i => IsUpgrade(i.Kind));
        plan.Investments?.RemoveAll(i => IsUpgrade(i.Kind));
        plan.Scans?.RemoveAll(i => IsUpgrade(i.Kind));
        plan.Suppressed?.RemoveAll(i => IsUpgrade(i.Kind));
        plan.ProviderStatus?.RemoveAll(s => s.Kinds is { Count: > 0 } && s.Kinds.All(IsUpgrade));
    }

    /// <summary>Update one kind or item for the player shown in the plan.</summary>
    [HttpPut("preferences/{kind}")]
    [ProducesResponseType(typeof(RecommendationPreferences), 200)]
    public Task<ActionResult<RecommendationPreferences>> SetPreference(
        [RegularExpression("^[a-z0-9_]+$")] string kind, [FromQuery, Required] string playerId,
        [FromBody, Required] AdvisorPreferenceUpdate update, [FromQuery, RegularExpression(@"^[a-z0-9_]+:[^\r\n]+$"), MaxLength(128)] string itemId = null)
    {
        var change = new RecommendationPreferenceUpdate(update.Disabled, update.SnoozeMinutes, update.Until);
        return ForPlayer(playerId, kind, (id, _, ct) => itemId == null
            ? api.RecommendationPlayerPlayerIdPreferencesKindPutAsync(id, kind, change, 0, ct)
            : api.RecommendationPlayerPlayerIdPreferencesKindItemIdPutAsync(id, kind, itemId, change, 0, ct));
    }

    /// <summary>Restore defaults for one item or a kind and all its items.</summary>
    [HttpDelete("preferences/{kind}")]
    [ProducesResponseType(typeof(RecommendationPreferences), 200)]
    public Task<ActionResult<RecommendationPreferences>> ClearPreference(
        [RegularExpression("^[a-z0-9_]+$")] string kind, [FromQuery, Required] string playerId, [FromQuery, RegularExpression(@"^[a-z0-9_]+:[^\r\n]+$"), MaxLength(128)] string itemId = null)
        => ForPlayer(playerId, kind, (id, _, ct) => itemId == null
            ? api.RecommendationPlayerPlayerIdPreferencesKindDeleteAsync(id, kind, 0, ct)
            : api.RecommendationPlayerPlayerIdPreferencesKindItemIdDeleteAsync(id, kind, itemId, 0, ct));

    /// <summary>Restore all advisor defaults.</summary>
    [HttpDelete("preferences")]
    [ProducesResponseType(typeof(RecommendationPreferences), 200)]
    public Task<ActionResult<RecommendationPreferences>> ClearPreferences([FromQuery, Required] string playerId)
        => ForPlayer(playerId, null, (id, _, ct) => api.RecommendationPlayerPlayerIdPreferencesDeleteAsync(id, 0, ct));

    private async Task<ActionResult<T>> ForPlayer<T>(string expectedId, string kind, Func<string, string, CancellationToken, Task<T>> call) where T : class
    {
        var ct = HttpContext.RequestAborted;
        try
        {
            // The general Google login path also accepts credentials issued for other apps.
            // Private plans and writes require the signed site session and a successful sign-in.
            var token = Request.Headers["GoogleToken"];
            if (token.Count == 0)
                token = Request.Headers.Authorization;
            else if (Request.Headers.ContainsKey("Authorization"))
                return Unauthorized();
            if (User.Identity?.IsAuthenticated != true || token.Count != 1)
                return Unauthorized();
            sessions.GetEmailFromToken(token[0]);
            var user = await premium.GetUserOrDefault(this);
            if (user == null)
                return Unauthorized(new ErrorResponse { Slug = "login_required", Message = "Log in to see your advisor." });
            var uuid = Guid.Parse(await accounts.GetVerifiedUuid(user));
            if (uuid == Guid.Empty)
                return NoAccount();
            var id = uuid.ToString("N");
            var tier = await premium.GetAdvisorTier(user, id);
            if (tier < AccountTier.PREMIUM)
                return StatusCode(403, new ErrorResponse { Slug = "premium_required", Message = "The advisor requires Premium." });
            var plus = tier >= AccountTier.PREMIUM_PLUS;
            if (!plus && IsUpgrade(kind))
                return StatusCode(403, new ErrorResponse { Slug = "premium_plus_required", Message = "Upgrade advice requires Premium+." });
            // The caller can veto a stale edit. Only the server chooses the account.
            if (expectedId != null && !string.Equals(id, expectedId, StringComparison.OrdinalIgnoreCase))
                return Conflict(new ErrorResponse { Slug = "account_changed", Message = "Your Minecraft account changed. Refresh the advisor." });
            var name = expectedId == null ? await accounts.GetName(id) : null;
            if (expectedId == null && string.IsNullOrWhiteSpace(name))
                return Unavailable();
            var result = await call(id, name, ct);
            if (!plus)
                RemoveUpgrades(result);
            return result == null ? Unavailable() : Ok(result);
        }
        catch (SecurityTokenException)
        {
            return Unauthorized(new ErrorResponse { Slug = "invalid_token", Message = "Log in again to see your advisor." });
        }
        catch (CoflnetException e) when (e.Slug == "invalid_token")
        {
            return Unauthorized(new ErrorResponse { Slug = e.Slug, Message = "Log in again to see your advisor." });
        }
        catch (CoflnetException e) when (e.Slug == "no_verified_account")
        {
            return NoAccount();
        }
        catch (ApiException e) when (e.ErrorCode is 400 or 404 or 409)
        {
            return e.ErrorCode switch
            {
                404 => NotFound(new ErrorResponse { Slug = "no_player_data", Message = "Open SkyBlock with the Cofl mod and try again." }),
                409 => Conflict(new ErrorResponse { Slug = "no_derpy_term", Message = "No Derpy term is scheduled." }),
                _ => BadRequest(new ErrorResponse { Slug = "invalid_preference", Message = "Check your advisor preference and try again." })
            };
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Advisor request failed ({ErrorType})", e.GetType().Name);
            return Unavailable();
        }
    }

    private NotFoundObjectResult NoAccount() => NotFound(new ErrorResponse
        { Slug = "no_verified_account", Message = "Verify your Minecraft account with the Cofl mod first." });

    private ObjectResult Unavailable() => StatusCode(503, new ErrorResponse
        { Slug = "advisor_unavailable", Message = "The advisor is temporarily unavailable. Try again shortly." });
}
