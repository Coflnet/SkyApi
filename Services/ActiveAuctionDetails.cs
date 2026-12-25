using System;
using System.Threading;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using MessagePack;
using Prometheus;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Details of running auctions from the in-memory replica, which knows an auction before the indexer commits it to MariaDB
/// </summary>
public class ActiveAuctionDetails(ActiveAuctionReplica replica, TimeProvider time)
{
    /// <summary>The opt-out list is refreshed hourly, beyond this age it is too old to mask with</summary>
    internal static readonly TimeSpan MaxOptOutAge = TimeSpan.FromHours(6);
    internal static readonly Counter Served = Metrics.CreateCounter("sky_api_auction_details_from_replica", "Auction details not in MariaDB yet that were answered from memory");
    private long optOutLoadedTicks;

    /// <summary>To be called after every load of <see cref="PlayerOptOut"/>, nothing is served without a recent one</summary>
    public void OptOutLoaded() => Volatile.Write(ref optOutLoadedTicks, time.GetUtcNow().UtcTicks);

    /// <summary>Returns a masked copy, null if the auction isn't known as running</summary>
    /// <param name="uid">The shortened id</param>
    /// <param name="uuid">The full uuid without dashes, null if only the shortened id is known</param>
    public SaveAuction Find(long uid, string uuid)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (now.Ticks - Volatile.Read(ref optOutLoadedTicks) > MaxOptOutAge.Ticks || !replica.IsReady)
            return null;
        if (!replica.Set.TryGet(uid, out var active) || active.End <= now)
            return null;
        if (uuid != null && !uuid.Equals(active.Uuid?.Replace("-", ""), StringComparison.OrdinalIgnoreCase))
            return null;
        // the replica object is shared and must not be masked itself
        var copy = MessagePackSerializer.Deserialize<SaveAuction>(MessagePackSerializer.Serialize(active));
        PlayerOptOut.Mask(copy);
        Served.Inc();
        return copy;
    }
}
