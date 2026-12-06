using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.PlayerState.Client.Api;
using Coflnet.Sky.PlayerState.Client.Model;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>Open purchases of the advisor task plus the cookie state the order command depends on.</summary>
/// <param name="Purchases">Purchases still to buy, as the snapshot states them (SkyUserState subtracts the open buy orders)</param>
/// <param name="Cookie">Booster cookie state, <see cref="CookieState.Unknown"/> when it could not be read in time</param>
public record AdvisorOpen(IReadOnlyList<StepPurchase> Purchases, CookieState Cookie)
{
    /// <summary>Nothing to show.</summary>
    public static readonly AdvisorOpen None = new(Array.Empty<StepPurchase>(), CookieState.Unknown);
}

/// <summary>An open advisor purchase as the bazaar panel and the guide show it.</summary>
/// <param name="Tag">Item tag</param>
/// <param name="Name">Display name</param>
/// <param name="Amount">Still to buy beyond the player's open buy orders, null when the plan does not know it</param>
/// <param name="OnOrder">Items still unfilled on the player's open buy orders of the item</param>
public sealed record AdvisorItem(string Tag, string Name, int? Amount, int OnOrder)
{
    /// <summary>Reads a purchase of the snapshot.</summary>
    public static AdvisorItem From(StepPurchase purchase) => new(purchase.Tag, purchase.Name, purchase.Amount, OnOrderOf(purchase) ?? 0);

    /// <summary>Unfilled items on the player's open buy orders, null while the client does not carry them.</summary>
    // TODO PlayerState client 0.28.0 (StepPurchase.OnOrder): replace the body with `=> purchase.OnOrder;`
    internal static int? OnOrderOf(StepPurchase purchase) => null;

    /// <summary>Everything is ordered and the order is still filling: only buying the rest instantly is left.</summary>
    public bool IsWaiting => Amount <= 0 && OnOrder > 0;

    /// <summary>Nothing to order and nothing waiting.</summary>
    public bool NothingToDo => Amount <= 0 && OnOrder <= 0;

    /// <summary>What buying now covers: the amount still to order, while waiting the unfilled rest of the order; 0 when unknown.</summary>
    public int BuyAmount => IsWaiting ? OnOrder : Math.Max(Amount ?? 0, 0);

    /// <summary>Name to search for on the bazaar.</summary>
    public string Search => BazaarUtils.GetSearchValue(Tag, Name);
}

/// <summary>Open purchases of the prem+ advisor's focused task, read from the stored focus snapshot.</summary>
public interface IAdvisorPurchases
{
    /// <summary>Loads (single flight, short-lived cache) the open purchases on the market. Empty on any failure.</summary>
    /// <remarks>Only returns purchases when <paramref name="mcName"/> is a verified Minecraft account of <paramref name="userId"/>:
    /// the plan exposes the state of the named player.</remarks>
    Task<AdvisorOpen> GetOpen(string userId, string mcName, string market);

    /// <summary>Open purchases already loaded by <see cref="GetOpen"/>, no network. Empty when not loaded or expired.</summary>
    AdvisorOpen GetCachedOpen(string userId, string mcName, string market);

    /// <summary>
    /// The player is confirming a purchase: for the next <see cref="AdvisorPurchases.FreshFor"/> every <see cref="GetOpen"/>
    /// of the name reads a fresh snapshot instead of the cached one, so the screens after the purchase show the new amount.
    /// </summary>
    void ReadFresh(string userId, string mcName);
}

/// <summary>Who may see the advisor in descriptions: prem+ with a running subscription.</summary>
public static class AdvisorAccess
{
    /// <summary>True for an active prem+ (or higher) subscription.</summary>
    public static bool IsPremPlus(AccountInfo account)
        => account != null && account.Tier >= AccountTier.PREMIUM_PLUS && account.ExpiresAt > DateTime.UtcNow;

    /// <summary>Result of the task or null when it did not finish within the time.</summary>
    public static async Task<T> WithTimeout<T>(Task<T> task, TimeSpan timeout) where T : class
        => task != null && await Task.WhenAny(task, Task.Delay(timeout)) == task ? await task : null;
}

/// <summary>
/// Reads the stored advisor focus (one cheap redis read in SkyUserState, never evaluates the plan) with a hard
/// timeout and a short cache so a chest description never waits on it. Loads are single flight per user and name,
/// so the bazaar panel and the guide share one request; unverified and missing results are cached longer than errors.
/// The purchase amounts are shown as the snapshot states them: SkyUserState tracks the player's bazaar orders from chat.
/// </summary>
public class AdvisorPurchases : IAdvisorPurchases
{
    /// <summary>Short, so a freshly placed order shows up quickly.</summary>
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan NoSnapshotDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan CookieTimeout = TimeSpan.FromMilliseconds(150);
    /// <summary>How long the names an account looked up are remembered for the name cap.</summary>
    private static readonly TimeSpan NamesFor = TimeSpan.FromMinutes(30);
    /// <summary>How long after a confirm screen the snapshot cache is bypassed.</summary>
    internal static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(10);
    private const int MaxNamesPerUser = 5;
    private const int MaxEntries = 20_000;
    private const string DoneStatus = "done";

    private readonly IRecommendationApi api;
    private readonly IVerifiedMcNames verified;
    private readonly IBoosterCookieService cookies;
    private readonly TimeProvider time;
    private readonly ILogger<AdvisorPurchases> logger;
    private readonly MemoryCache cache;
    private readonly MemoryCache names;
    /// <summary>Until when the snapshot of a user and name is read fresh, by <see cref="FlightKey"/>.</summary>
    private readonly MemoryCache freshUntil;
    private readonly object flightLock = new();
    private readonly object namesLock = new();

    private sealed record Loaded(IReadOnlyList<StepPurchase> Open, CookieState Cookie, TimeSpan Ttl);
    private sealed class Flight
    {
        public Task<Loaded> Task;
        public DateTimeOffset Expires = DateTimeOffset.MaxValue;
    }

    /// <summary>Creates the service.</summary>
    public AdvisorPurchases(IRecommendationApi api, IVerifiedMcNames verified, IBoosterCookieService cookies, TimeProvider time, ILogger<AdvisorPurchases> logger)
        : this(api, verified, cookies, time, logger, MaxEntries)
    {
    }

    /// <summary>Creates the service with smaller caches (tests).</summary>
    internal AdvisorPurchases(IRecommendationApi api, IVerifiedMcNames verified, IBoosterCookieService cookies, TimeProvider time, ILogger<AdvisorPurchases> logger, int maxEntries)
    {
        cache = new(new MemoryCacheOptions { SizeLimit = maxEntries });
        names = new(new MemoryCacheOptions { SizeLimit = maxEntries });
        freshUntil = new(new MemoryCacheOptions { SizeLimit = maxEntries });
        this.api = api;
        this.verified = verified;
        this.cookies = cookies;
        this.time = time;
        this.logger = logger;
    }

    /// <inheritdoc/>
    public async Task<AdvisorOpen> GetOpen(string userId, string mcName, string market)
    {
        if (!IsValid(userId, mcName) || !Admit(userId, mcName))
            return AdvisorOpen.None;
        var loaded = await GetFlight(userId, mcName).Task;
        return View(loaded, market);
    }

    /// <inheritdoc/>
    public AdvisorOpen GetCachedOpen(string userId, string mcName, string market)
    {
        if (!IsValid(userId, mcName) || !cache.TryGetValue(FlightKey(userId, mcName), out Flight flight))
            return AdvisorOpen.None;
        if (flight.Task is not { IsCompletedSuccessfully: true } done || flight.Expires <= time.GetUtcNow())
            return AdvisorOpen.None;
        return View(done.Result, market);
    }

    /// <inheritdoc/>
    public void ReadFresh(string userId, string mcName)
    {
        if (!IsValid(userId, mcName))
            return;
        var options = new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = FreshFor };
        freshUntil.Set(FlightKey(userId, mcName), time.GetUtcNow() + FreshFor, options);
    }

    private bool MustReadFresh(string key) => freshUntil.TryGetValue(key, out DateTimeOffset until) && until > time.GetUtcNow();

    /// <summary>A running load is always shared (single flight), a finished one only while it is fresh and no confirm asked for a new read.</summary>
    private bool CanReuse(Flight flight, string key)
        => flight.Task is not { IsCompleted: true } || (flight.Expires > time.GetUtcNow() && !MustReadFresh(key));

    private static bool IsValid(string userId, string mcName) => !string.IsNullOrWhiteSpace(mcName) && !string.IsNullOrEmpty(userId);

    private static string FlightKey(string userId, string mcName) => "open:" + userId + ":" + mcName.ToLowerInvariant();

    private Flight GetFlight(string userId, string mcName)
    {
        var key = FlightKey(userId, mcName);
        lock (flightLock)
        {
            if (cache.TryGetValue(key, out Flight existing) && CanReuse(existing, key))
                return existing;
            var flight = new Flight();
            flight.Task = Task.Run(() => Run(flight, userId, mcName));
            cache.Set(key, flight, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = NoSnapshotDuration + Timeout + Timeout });
            return flight;
        }
    }

    private async Task<Loaded> Run(Flight flight, string userId, string mcName)
    {
        var loaded = await Load(userId, mcName);
        flight.Expires = time.GetUtcNow() + loaded.Ttl;
        return loaded;
    }

    private static Loaded Nothing(TimeSpan ttl) => new(Array.Empty<StepPurchase>(), CookieState.Unknown, ttl);

    /// <summary>Stored first (non-advisor players get a 204 from one redis read), the name is only verified for a snapshot.</summary>
    private async Task<Loaded> Load(string userId, string mcName)
    {
        try
        {
            using var cts = new CancellationTokenSource(Timeout);
            var cookie = ReadCookie(mcName);
            var snapshot = await api.RecommendationPlayerPlayerIdFocusStoredGetAsync(mcName, 0, cts.Token).WaitAsync(cts.Token);
            if (snapshot == null)
                return Nothing(NoSnapshotDuration);
            var open = OpenPurchases(snapshot);
            if (open.Count == 0)
                return new Loaded(open, CookieState.Unknown, CacheDuration);
            if (!await verified.IsVerified(userId, mcName).WaitAsync(cts.Token))
                return Nothing(NoSnapshotDuration);
            return new Loaded(open, await cookie, CacheDuration);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "No stored advisor focus for {Name}", mcName);
            return Nothing(ErrorDuration);
        }
    }

    /// <summary>Never throws; a slow or failing cookie lookup only means the search flow is offered.</summary>
    private async Task<CookieState> ReadCookie(string mcName)
    {
        try
        {
            return await cookies.Get(mcName).WaitAsync(CookieTimeout);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Booster cookie of {Name} not available for the advisor", mcName);
            return CookieState.Unknown;
        }
    }

    /// <summary>Purchases of the focus steps that are not done and still need something: an amount of 0 means nothing to order.</summary>
    internal static IReadOnlyList<StepPurchase> OpenPurchases(FocusSnapshot snapshot)
        => snapshot?.Focus?.Steps?
            .Where(s => s.Purchase != null && s.Status != DoneStatus && !AdvisorItem.From(s.Purchase).NothingToDo)
            .Select(s => s.Purchase)
            .ToList() ?? new List<StepPurchase>();

    private static AdvisorOpen View(Loaded loaded, string market)
        => new(loaded.Open.Where(p => string.Equals(p.Market, market, StringComparison.OrdinalIgnoreCase)).ToList(), loaded.Cookie);

    /// <summary>One account may only use a few names, so it can not fill the caches. Not admitted while the name cache is full.</summary>
    private bool Admit(string userId, string mcName)
    {
        var name = mcName.ToLowerInvariant();
        lock (namesLock)
        {
            var seen = NamesOf(userId);
            return seen != null && (seen.Contains(name) || (seen.Count < MaxNamesPerUser && seen.Add(name)));
        }
    }

    /// <summary>The names the user looked up, null when the cache is full and could not keep a new set (the cap would not hold).</summary>
    private HashSet<string> NamesOf(string userId)
    {
        if (names.TryGetValue(userId, out HashSet<string> seen))
            return seen;
        names.Set(userId, new HashSet<string>(), new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = NamesFor });
        return names.TryGetValue(userId, out seen) ? seen : null;
    }
}

/// <summary>Checks that a Minecraft name belongs to a verified account of a user.</summary>
public interface IVerifiedMcNames
{
    /// <summary>True when the name is one of the verified Minecraft accounts of the user.</summary>
    Task<bool> IsVerified(string userId, string mcName);
}

/// <summary>Verifies names through the connect service and the name service, remembering positive answers briefly.</summary>
public class VerifiedMcNames : IVerifiedMcNames
{
    private static readonly TimeSpan Remember = TimeSpan.FromMinutes(5);
    private const int MaxEntries = 20_000;
    private readonly McConnect.Api.IConnectApi connectApi;
    private readonly PlayerName.PlayerNameService names;
    private readonly TimeProvider time;
    private readonly MemoryCache verifiedUntil = new(new MemoryCacheOptions { SizeLimit = MaxEntries });

    /// <summary>Creates the verifier.</summary>
    public VerifiedMcNames(McConnect.Api.IConnectApi connectApi, PlayerName.PlayerNameService names, TimeProvider time)
    {
        this.connectApi = connectApi;
        this.names = names;
        this.time = time;
    }

    /// <inheritdoc/>
    public async Task<bool> IsVerified(string userId, string mcName)
    {
        var key = userId + ":" + mcName.ToLowerInvariant();
        if (verifiedUntil.TryGetValue(key, out DateTimeOffset until) && until > time.GetUtcNow())
            return true;
        var uuid = Normalize(await names.GetUuid(mcName));
        if (uuid == null)
            return false;
        var user = await connectApi.ConnectUserUserIdGetAsync(userId);
        var match = user?.Accounts?.Any(a => a.Verified && Normalize(a.AccountUuid) == uuid) ?? false;
        if (match)
            verifiedUntil.Set(key, time.GetUtcNow() + Remember, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = Remember });
        return match;
    }

    private static string Normalize(string uuid) => uuid?.Trim('"').Replace("-", "").ToLowerInvariant() is { Length: > 0 } n ? n : null;
}
