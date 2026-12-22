using System;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Api.Helper;

/// <summary>
/// Decides which point in time the bazaar snapshot endpoint asks SkyBazaar for and how long the answer may be cached.
/// Hypixel publishes a new bazaar state every 20 seconds and it is queryable here about 4 seconds later.
/// SkyBazaar caches each requested time for 10 seconds, so a "now" request must not be rounded to a 20 second
/// bucket: the first request of a bucket would pin the previous state for up to 10 seconds.
/// </summary>
public static class BazaarSnapshotTime
{
    /// <summary>Requested times this close to (or after) the server clock mean "the newest snapshot", absorbing client clock skew.</summary>
    public static readonly TimeSpan LiveWindow = TimeSpan.FromSeconds(30);

    /// <summary>A live answer may only be shared for a moment so a new snapshot shows up within about a second.</summary>
    public const string LiveCacheControl = "public,max-age=1";

    private static readonly TimeSpan LiveResolution = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HistoricBucket = TimeSpan.FromSeconds(20);

    /// <summary>Whether <paramref name="requested"/> asks for the current order book rather than a past one.</summary>
    public static bool IsLive(DateTime requested, DateTime utcNow)
    {
        if (requested == default)
            return true;
        return requested.ToUniversalTime() >= utcNow - LiveWindow;
    }

    /// <summary>Per second so SkyBazaar's 10 second response cache can hide a new snapshot for at most a second.</summary>
    public static DateTime LiveQueryTime(DateTime utcNow) => utcNow.RoundDown(LiveResolution);

    /// <summary>Past snapshots never change, a 20 second bucket lets nearby requests share one cache entry.</summary>
    public static DateTime HistoricQueryTime(DateTime requested) => requested.AddSeconds(10).RoundDown(HistoricBucket);
}
