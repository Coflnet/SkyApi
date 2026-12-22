using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Details of running auctions from the in-memory replica, which knows an auction before the indexer commits it to MariaDB.
/// Hands out masked copies because the replica objects are shared and may identify opted out players.
/// </summary>
public class ActiveAuctionDetails
{
    /// <summary>The opt-out list is refreshed hourly, after this many missed refreshes it is too old to mask with</summary>
    internal static readonly TimeSpan MaxOptOutAge = TimeSpan.FromHours(6);

    private readonly ActiveAuctionReplica replica;
    private readonly TimeProvider time;
    private long optOutLoadedTicks;

    /// <summary>
    /// Creates a new instance of <see cref="ActiveAuctionDetails"/>
    /// </summary>
    public ActiveAuctionDetails(ActiveAuctionReplica replica, TimeProvider time)
    {
        this.replica = replica;
        this.time = time;
    }

    /// <summary>
    /// To be called after every successful load of <see cref="PlayerOptOut"/>.
    /// Nothing is served before the first one or once the last one is older than <see cref="MaxOptOutAge"/>
    /// </summary>
    public void OptOutLoaded() => Volatile.Write(ref optOutLoadedTicks, time.GetUtcNow().UtcTicks);

    /// <summary>
    /// Returns a copy that is safe to modify and to hand out, null if the auction isn't known as running
    /// </summary>
    /// <param name="uid">The shortened id</param>
    /// <param name="uuid">The full auction uuid, null if only the shortened id is known</param>
    public SaveAuction Find(long uid, string uuid)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (!IsOptOutFresh(now) || !replica.IsReady || !replica.Set.TryGet(uid, out var active))
            return null;
        if (active.End <= now || (uuid != null && !IsSameUuid(active.Uuid, uuid)))
            return null;
        var copy = Copy(active);
        PlayerOptOut.Mask(copy);
        return copy;
    }

    private bool IsOptOutFresh(DateTime now)
        => now.Ticks - Volatile.Read(ref optOutLoadedTicks) <= MaxOptOutAge.Ticks;

    private static bool IsSameUuid(string left, string right)
        => Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b) && a == b;

    private static SaveAuction Copy(SaveAuction source)
    {
        var flatNbt = source.FlatenedNBT;
        return new SaveAuction(source)
        {
            Bids = source.Bids?.Select(Copy).ToList(),
            Enchantments = source.Enchantments?.Select(e => new Enchantment(e.Type, e.Level, e.ItemType)).ToList(),
            FlatenedNBT = flatNbt == null ? null : new Dictionary<string, string>(flatNbt)
        };
    }

    private static SaveBids Copy(SaveBids bid) => new()
    {
        AuctionId = bid.AuctionId,
        Bidder = bid.Bidder,
        BidderId = bid.BidderId,
        ProfileId = bid.ProfileId,
        Amount = bid.Amount,
        Timestamp = bid.Timestamp
    };
}
