using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Service for checking premium tier membership and unlocking premium features.
/// </summary>
public class PremiumTierService
{
    private GoogletokenService tokenService;
    private UserApi userApi;
    private readonly IConnectApi connectApi;
    private readonly IMemoryCache cache;
    private readonly ILogger<PremiumTierService> logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PremiumTierService"/> class.
    /// </summary>
    /// <param name="tokenService">The Google token service for user authentication.</param>
    /// <param name="userApi">The user API for querying ownership.</param>
    /// <param name="connectApi">Finds the verified Minecraft accounts of a user.</param>
    /// <param name="cache">Keeps the verified accounts of a user for a short time.</param>
    /// <param name="logger">Logs failed account lookups.</param>
    public PremiumTierService(GoogletokenService tokenService, UserApi userApi, IConnectApi connectApi = null,
        IMemoryCache cache = null, ILogger<PremiumTierService> logger = null)
    {
        this.tokenService = tokenService;
        this.userApi = userApi;
        this.connectApi = connectApi;
        this.cache = cache;
        this.logger = logger;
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
        var owns = await OwnsUntil(user.Id.ToString(), products);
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
        var owns = await OwnsUntil(user.Id.ToString(), new List<string>() { name });
        return owns.TryGetValue(name, out var time) && time > DateTime.UtcNow;
    }

    /// <summary>
    /// Access details per product, including premium shared with a verified Minecraft account of the user.
    /// </summary>
    public virtual Task<Dictionary<string, OwnershipAccess>> OwnsDetails(string userId, List<string> slugs)
    {
        return Latest(userId,
            uuid => userApi.UserUserIdOwnsDetailsPostAsync(userId, minecraftUuid: uuid, requestBody: slugs),
            access => access.ExpiresAt);
    }

    private Task<Dictionary<string, DateTime>> OwnsUntil(string userId, List<string> slugs)
    {
        return Latest(userId,
            uuid => userApi.UserUserIdOwnsUntilPostAsync(userId, minecraftUuid: uuid, requestBody: slugs),
            until => until);
    }

    /// <summary>
    /// Asks payments once per verified Minecraft account and keeps the longest lasting result per product.
    /// A lookup with a uuid also contains everything the user has without one.
    /// </summary>
    private async Task<Dictionary<string, T>> Latest<T>(string userId,
        Func<string, Task<Dictionary<string, T>>> lookup, Func<T, DateTime> expires)
    {
        var uuids = await GetVerifiedUuids(userId);
        var results = await Task.WhenAll((uuids.Length > 0 ? uuids : [null]).Select(lookup));
        return results.SelectMany(result => result).GroupBy(entry => entry.Key)
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Value).MaxBy(expires));
    }

    /// <summary>
    /// Uuids of the Minecraft accounts the user verified. They are looked up here and never taken from the request,
    /// otherwise anyone could claim premium shared with someone else.
    /// </summary>
    private async Task<string[]> GetVerifiedUuids(string userId)
    {
        if (connectApi == null)
            return [];
        var key = "verified-uuids:" + userId;
        if (cache != null && cache.TryGetValue(key, out string[] cached))
            return cached;
        string[] uuids = [];
        var keepFor = TimeSpan.FromMinutes(2);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var mcUser = await connectApi.ConnectUserUserIdGetAsync(userId, cancellationToken: timeout.Token)
                .WaitAsync(timeout.Token);
            uuids = mcUser?.Accounts?.Where(a => a.Verified).Select(a => a.AccountUuid?.Trim('"'))
                .Where(uuid => !string.IsNullOrWhiteSpace(uuid)).Distinct().ToArray() ?? [];
        }
        catch (Exception e)
        {
            // premium of the account itself has to keep working without the connect service
            logger?.LogWarning(e, "Could not load verified minecraft accounts of user {UserId}", userId);
            keepFor = TimeSpan.FromSeconds(30);
        }
        cache?.Set(key, uuids, keepFor);
        return uuids;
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
