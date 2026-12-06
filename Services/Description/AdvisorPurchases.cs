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
/// <param name="Purchases">Purchases still to order, already reduced by what the player ordered</param>
/// <param name="Cookie">Booster cookie state, <see cref="CookieState.Unknown"/> when it could not be read in time</param>
public record AdvisorOpen(IReadOnlyList<StepPurchase> Purchases, CookieState Cookie)
{
    /// <summary>Nothing to show.</summary>
    public static readonly AdvisorOpen None = new(Array.Empty<StepPurchase>(), CookieState.Unknown);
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

    /// <summary>Remembers that the player is ordering <paramref name="amount"/> of the tag (0 when unknown), so it is not offered again until the snapshot catches up.</summary>
    void NoteOrdered(string userId, string mcName, string tag, long amount);

    /// <summary>Verifies the remembered orders against the open buy orders of the player's order overview: they are summed per item, records without an open order are dropped as cancelled.</summary>
    void NoteOpenBuyOrders(string userId, string mcName, IEnumerable<(string tag, bool isBuy, long amount)> orders);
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
/// </summary>
public class AdvisorPurchases : IAdvisorPurchases
{
    internal static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan NoSnapshotDuration = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ErrorDuration = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan CookieTimeout = TimeSpan.FromMilliseconds(150);
    /// <summary>How long a placed order hides its purchase when the snapshot does not show progress.</summary>
    internal static readonly TimeSpan OrderedFor = TimeSpan.FromMinutes(30);
    /// <summary>How long a record from a confirm screen lives when no overview or snapshot progress confirmed it.</summary>
    internal static readonly TimeSpan UnverifiedFor = TimeSpan.FromMinutes(10);
    /// <summary>Records younger than this are not treated as cancelled by an overview that does not list them yet.</summary>
    internal static readonly TimeSpan CancelGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SameOrderWindow = TimeSpan.FromSeconds(3);
    private const int MaxNamesPerUser = 5;
    private const int MaxRecordsPerUser = 50;
    private const int MaxEntries = 20_000;
    private const string DoneStatus = "done";
    private const long EverythingOrdered = long.MaxValue;

    private readonly IRecommendationApi api;
    private readonly IVerifiedMcNames verified;
    private readonly IBoosterCookieService cookies;
    private readonly TimeProvider time;
    private readonly ILogger<AdvisorPurchases> logger;
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = MaxEntries });
    private readonly MemoryCache users = new(new MemoryCacheOptions { SizeLimit = MaxEntries });
    private readonly object flightLock = new();
    private readonly object usersLock = new();

    private sealed record Loaded(IReadOnlyList<StepPurchase> Open, CookieState Cookie, TimeSpan Ttl);
    private sealed class Flight
    {
        public Task<Loaded> Task;
        public DateTimeOffset Expires = DateTimeOffset.MaxValue;
    }
    private sealed record OrderedRecord(long Amount, int? Baseline, DateTimeOffset At, bool Verified);
    /// <summary>Orders and names of one user, every read-modify-write holds <see cref="Gate"/>.</summary>
    private sealed class UserOrders
    {
        public readonly object Gate = new();
        public readonly Dictionary<string, OrderedRecord> Records = new();
        public readonly HashSet<string> Names = new();
    }

    /// <summary>Creates the service.</summary>
    public AdvisorPurchases(IRecommendationApi api, IVerifiedMcNames verified, IBoosterCookieService cookies, TimeProvider time, ILogger<AdvisorPurchases> logger)
    {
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
        return View(userId, mcName, loaded, market);
    }

    /// <inheritdoc/>
    public AdvisorOpen GetCachedOpen(string userId, string mcName, string market)
    {
        if (!IsValid(userId, mcName) || !cache.TryGetValue(FlightKey(userId, mcName), out Flight flight))
            return AdvisorOpen.None;
        if (flight.Task is not { IsCompletedSuccessfully: true } done || flight.Expires <= time.GetUtcNow())
            return AdvisorOpen.None;
        return View(userId, mcName, done.Result, market);
    }

    private static bool IsValid(string userId, string mcName) => !string.IsNullOrWhiteSpace(mcName) && !string.IsNullOrEmpty(userId);

    private static string FlightKey(string userId, string mcName) => "open:" + userId + ":" + mcName.ToLowerInvariant();

    private static string OrderedKey(string userId, string mcName, string tag) => "ordered:" + userId + ":" + mcName.ToLowerInvariant() + ":" + tag;

    private Flight GetFlight(string userId, string mcName)
    {
        var key = FlightKey(userId, mcName);
        lock (flightLock)
        {
            if (cache.TryGetValue(key, out Flight existing) && (existing.Task is not { IsCompleted: true } || existing.Expires > time.GetUtcNow()))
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

    /// <summary>Purchases of the focus steps that are not done yet.</summary>
    internal static IReadOnlyList<StepPurchase> OpenPurchases(FocusSnapshot snapshot)
        => snapshot?.Focus?.Steps?
            .Where(s => s.Purchase != null && s.Status != DoneStatus)
            .Select(s => s.Purchase)
            .ToList() ?? new List<StepPurchase>();

    private AdvisorOpen View(string userId, string mcName, Loaded loaded, string market)
    {
        var onMarket = loaded.Open.Where(p => string.Equals(p.Market, market, StringComparison.OrdinalIgnoreCase));
        var user = User(userId);
        return new AdvisorOpen(onMarket.Select(p => Remaining(user, mcName, p)).Where(p => p != null).ToList(), loaded.Cookie);
    }

    private UserOrders User(string userId)
    {
        lock (usersLock)
        {
            if (users.TryGetValue(userId, out UserOrders existing))
                return existing;
            var created = new UserOrders();
            users.Set(userId, created, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = OrderedFor });
            return created;
        }
    }

    /// <summary>One account may only use a few names, so it can not fill the caches.</summary>
    private bool Admit(string userId, string mcName)
    {
        var user = User(userId);
        lock (user.Gate)
            return user.Names.Contains(mcName.ToLowerInvariant()) || (user.Names.Count < MaxNamesPerUser && user.Names.Add(mcName.ToLowerInvariant()));
    }

    private static string RecordKey(string mcName, string tag) => mcName.ToLowerInvariant() + ":" + tag;

    /// <summary>The purchase minus what the player still has outstanding, null when nothing is left to order.</summary>
    private StepPurchase Remaining(UserOrders user, string mcName, StepPurchase purchase)
    {
        if (purchase.Tag == null)
            return purchase;
        lock (user.Gate)
        {
            if (!TryGetOrdered(user, RecordKey(mcName, purchase.Tag), out var ordered))
                return purchase;
            if (purchase.Amount is not { } amount)
                return null;
            var outstanding = ordered.Amount - Progress(ordered, amount);
            if (outstanding <= 0)
            {
                user.Records.Remove(RecordKey(mcName, purchase.Tag));
                return purchase;
            }
            var left = amount - outstanding;
            return left > 0 ? new StepPurchase(purchase.Tag, purchase.Name, (int)left, purchase.Market) : null;
        }
    }

    /// <summary>What the snapshot already received since the order was recorded, those items are not outstanding any more.</summary>
    private static long Progress(OrderedRecord ordered, int current)
        => ordered.Baseline is { } baseline && current < baseline ? baseline - current : 0;

    private bool TryGetOrdered(UserOrders user, string key, out OrderedRecord ordered)
    {
        if (user.Records.TryGetValue(key, out ordered) && ordered.At + (ordered.Verified ? OrderedFor : UnverifiedFor) > time.GetUtcNow())
            return true;
        user.Records.Remove(key);
        ordered = null;
        return false;
    }

    /// <inheritdoc/>
    public void NoteOrdered(string userId, string mcName, string tag, long amount)
    {
        if (!IsValid(userId, mcName) || string.IsNullOrEmpty(tag) || !Admit(userId, mcName))
            return;
        var user = User(userId);
        lock (user.Gate)
        {
            var now = time.GetUtcNow();
            var key = RecordKey(mcName, tag);
            var ordered = amount > 0 ? amount : EverythingOrdered;
            TryGetOrdered(user, key, out var previous);
            if (previous != null && previous.Amount == ordered && now - previous.At < SameOrderWindow)
                return;
            if (previous == null && !HasRoomForRecord(user))
                return;
            var total = previous == null ? ordered : Add(previous.Amount, ordered);
            user.Records[key] = new OrderedRecord(total, previous?.Baseline ?? CachedPurchase(userId, mcName, tag)?.Amount, now, false);
        }
        cache.Remove(FlightKey(userId, mcName));
    }

    private bool HasRoomForRecord(UserOrders user)
    {
        if (user.Records.Count < MaxRecordsPerUser)
            return true;
        foreach (var key in user.Records.Keys.ToList())
            TryGetOrdered(user, key, out _);
        return user.Records.Count < MaxRecordsPerUser;
    }

    private static long Add(long a, long b) => a >= EverythingOrdered - b ? EverythingOrdered : a + b;

    /// <inheritdoc/>
    public void NoteOpenBuyOrders(string userId, string mcName, IEnumerable<(string tag, bool isBuy, long amount)> orders)
    {
        if (!IsValid(userId, mcName) || orders == null)
            return;
        var open = orders.Where(o => o.isBuy && o.tag != null && o.amount > 0)
            .GroupBy(o => o.tag).ToDictionary(g => g.Key, g => g.Sum(o => o.amount));
        var user = User(userId);
        lock (user.Gate)
        {
            var now = time.GetUtcNow();
            DropCancelled(user, mcName, open, now);
            foreach (var (tag, sum) in open)
                RecordOpenOrder(user, userId, mcName, tag, sum, now);
        }
    }

    /// <summary>Records of this name that the overview does not list (and that are not brand new) were cancelled or are done.</summary>
    private void DropCancelled(UserOrders user, string mcName, Dictionary<string, long> open, DateTimeOffset now)
    {
        var prefix = mcName.ToLowerInvariant() + ":";
        foreach (var (key, record) in user.Records.ToList())
            if (key.StartsWith(prefix) && !open.ContainsKey(key[prefix.Length..]) && now - record.At >= CancelGrace)
                user.Records.Remove(key);
    }

    private void RecordOpenOrder(UserOrders user, string userId, string mcName, string tag, long sum, DateTimeOffset now)
    {
        var key = RecordKey(mcName, tag);
        TryGetOrdered(user, key, out var existing);
        var purchase = CachedPurchase(userId, mcName, tag);
        if (existing == null && (purchase == null || !HasRoomForRecord(user)))
            return;
        // the open amount excludes what is filled already, so progress is counted from the current snapshot amount
        user.Records[key] = new OrderedRecord(sum, purchase?.Amount, now, true);
    }

    /// <summary>The loaded purchase of the tag (before subtracting orders).</summary>
    private StepPurchase CachedPurchase(string userId, string mcName, string tag)
    {
        if (!cache.TryGetValue(FlightKey(userId, mcName), out Flight flight) || flight.Task is not { IsCompletedSuccessfully: true } done)
            return null;
        return done.Result.Open.FirstOrDefault(p => p.Tag == tag);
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
