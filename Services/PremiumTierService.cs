using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Service for checking premium tier membership and unlocking premium features.
/// </summary>
public class PremiumTierService
{
    private GoogletokenService tokenService;
    private UserApi userApi;
    private readonly SettingsService settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="PremiumTierService"/> class.
    /// </summary>
    /// <param name="tokenService">The Google token service for user authentication.</param>
    /// <param name="userApi">The user API for querying ownership.</param>
    public PremiumTierService(GoogletokenService tokenService, UserApi userApi)
        : this(tokenService, userApi, null)
    {
    }

    /// <summary>Initializes the service with legacy license assignment lookup.</summary>
    public PremiumTierService(GoogletokenService tokenService, UserApi userApi, SettingsService settings)
    {
        this.tokenService = tokenService;
        this.userApi = userApi;
        this.settings = settings;
    }
    /// <summary>
    /// The name of the header being checked for the token
    /// </summary>
    public readonly string HeaderName = "GoogleToken";

    /// <summary>
    /// Checks whether the requesting user has a premium subscription.
    /// </summary>
    public virtual async Task<bool> HasPremium(ControllerBase controllerInstance)
    {
        return await OwnsProduct(controllerInstance, "premium");
    }
    /// <summary>
    /// Checks whether the requesting user has a premium_plus subscription.
    /// </summary>
    public virtual async Task<bool> HasPremiumPlus(ControllerBase controllerInstance)
    {
        return await OwnsProduct(controllerInstance, "premium_plus");
    }
    /// <summary>
    /// Checks whether the requesting user has a starter premium subscription.
    /// </summary>
    public virtual async Task<bool> HasStarterPremium(ControllerBase controllerInstance)
    {
        var name = "starter_premium";
        return await OwnsProduct(controllerInstance, name);
    }

    /// <summary>Highest active tier from Premium up, including slots and legacy licenses for this verified account. NONE below Premium.</summary>
    public virtual async Task<AccountTier> GetAdvisorTier(GoogleUser user, string minecraftUuid)
    {
        var userId = user.Id.ToString();
        var products = new List<string> { "premium", "test-premium", "premium_plus", "pre_api" };
        var access = await userApi.UserUserIdOwnsUntilPostAsync(userId, minecraftUuid, products);
        var now = DateTime.UtcNow;
        var best = HighestAdvisorTier(access.Where(a => a.Value > now).Select(a => a.Key));
        if (best >= AccountTier.PREMIUM_PLUS || settings == null || string.IsNullOrEmpty(minecraftUuid))
            return best;

        try
        {
            var legacy = await settings.GetCurrentValue<LegacyLicenseSettings>(userId, "licenses", () => new());
            foreach (var license in legacy?.Licenses ?? [])
            {
                var licensed = await GetLicensedTier(userId, minecraftUuid, license, products);
                if (licensed > best)
                    best = licensed;
                if (best >= AccountTier.PREMIUM_PLUS)
                    return best;
            }
        }
        catch (Exception) when (best >= AccountTier.PREMIUM)
        {
            // Premium is already confirmed, only a possible higher license is unknown until the next request
        }
        return best;
    }

    private async Task<AccountTier> GetLicensedTier(string userId, string minecraftUuid, LegacyLicense license, List<string> products)
    {
        if (license?.UseOnAccount != minecraftUuid || license.VirtualId <= 0)
            return AccountTier.NONE;

        var virtualUserId = $"{userId}#{license.VirtualId}";
        var entries = await userApi.UserUserIdOwnsEntriesPostAsync(virtualUserId, requestBody: products);
        var now = DateTime.UtcNow;
        return HighestAdvisorTier(entries.Where(entry => entry.OwnerId == virtualUserId && entry.SlotId == null
            && entry.ExpiresAt > now).Select(entry => entry.ProductSlug));
    }

    private static AccountTier HighestAdvisorTier(IEnumerable<string> products) => products.Select(product => product switch
    {
        "pre_api" => AccountTier.SUPER_PREMIUM,
        "premium_plus" => AccountTier.PREMIUM_PLUS,
        "premium" or "test-premium" => AccountTier.PREMIUM,
        _ => AccountTier.NONE
    }).DefaultIfEmpty(AccountTier.NONE).Max();

    private sealed class LegacyLicenseSettings
    {
        public List<LegacyLicense> Licenses { get; set; }
    }

    private sealed class LegacyLicense
    {
        public int VirtualId { get; set; }
        public string UseOnAccount { get; set; }
    }

    /// <summary>Returns the authenticated user and their highest active chat quota tier.</summary>
    public virtual async Task<(GoogleUser user, string tier)> GetUserAndTier(ControllerBase controllerInstance)
    {
        var user = await GetUserOrDefault(controllerInstance);
        if (user == null)
            return (null, "anonymous");

        return (user, await GetTier(user));
    }

    /// <summary>Highest active chat quota tier of an already authenticated user.</summary>
    public virtual async Task<string> GetTier(GoogleUser user)
    {
        var products = new List<string> { "starter_premium", "premium", "premium_plus" };
        var owns = await userApi.UserUserIdOwnsUntilPostAsync(user.Id.ToString(), requestBody: products);
        var now = DateTime.UtcNow;
        if (owns.TryGetValue("premium_plus", out var premiumPlus) && premiumPlus > now)
            return "premium_plus";
        if (owns.TryGetValue("premium", out var premium) && premium > now)
            return "premium";
        if (owns.TryGetValue("starter_premium", out var starter) && starter > now)
            return "starter_premium";
        return "logged_in";
    }

    private async Task<bool> OwnsProduct(ControllerBase controllerInstance, string name)
    {
        var user = await GetUserOrDefault(controllerInstance);
        if (user == null)
            return false;
        var owns = await userApi.UserUserIdOwnsUntilPostAsync(user.Id.ToString(), requestBody: new List<string>() { name });
        return owns.TryGetValue(name, out var time) && time > DateTime.UtcNow;
    }

    /// <summary>
    /// Unlocks or checks the unlock status of an export feature for the given item.
    /// </summary>
    /// <param name="controllerInstance">The controller making the request.</param>
    /// <param name="itemId">The item identifier to unlock or check.</param>
    /// <returns>true if the export is unlocked or was already unlocked; otherwise false.</returns>
    public async Task<bool> UnlockOrCheckUnlockOfExport(ControllerBase controllerInstance, string itemId)
    {
        GoogleUser googleUser = await GetUserOrDefault(controllerInstance);
        if (googleUser == null)
            return false;
        try
        {
            await userApi.UserUserIdServicePurchaseProductSlugPostAsync(googleUser.Id.ToString(), "export-unlock", itemId, 5);
            return true;
        }
        catch (Exception e)
        {
            if (e.Message.Contains("already"))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Gets the authenticated user from the request headers, or default if not authenticated.
    /// </summary>
    /// <param name="controllerInstance">The controller making the request.</param>
    /// <returns>The authenticated Google user, or null if not found.</returns>
    public virtual async Task<GoogleUser> GetUserOrDefault(ControllerBase controllerInstance)
    {
        if (!controllerInstance.Request.Headers.TryGetValue(HeaderName, out StringValues value)
                        && !controllerInstance.Request.Headers.TryGetValue("Authorization", out value))
            return default;
        
        // Extract token from Bearer format if present
        string token = value.ToString();
        if (token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = token.Substring("Bearer ".Length).Trim();
        }
        
        return await tokenService.GetUserWithToken(token);
    }
}
