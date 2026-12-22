using System;
using System.Collections.Generic;
using System.Linq;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Details of running auctions from the in-memory replica, which knows an auction before the indexer commits it to MariaDB.
/// Hands out masked copies because the replica objects are shared and may identify opted out players.
/// </summary>
public class ActiveAuctionDetails
{
    private readonly ActiveAuctionReplica replica;
    private volatile bool optOutLoaded;

    /// <summary>
    /// Creates a new instance of <see cref="ActiveAuctionDetails"/>
    /// </summary>
    public ActiveAuctionDetails(ActiveAuctionReplica replica)
    {
        this.replica = replica;
    }

    /// <summary>Nothing is served before the opt-out list was loaded once, see <see cref="PlayerOptOut"/></summary>
    public void OptOutLoaded() => optOutLoaded = true;

    /// <summary>
    /// Returns a copy that is safe to modify and to hand out, null if the auction isn't known as running
    /// </summary>
    /// <param name="uid">The shortened id</param>
    /// <param name="uuid">The full auction uuid, null if only the shortened id is known</param>
    public SaveAuction Find(long uid, string uuid)
    {
        if (!optOutLoaded || !replica.IsReady || !replica.Set.TryGet(uid, out var active))
            return null;
        if (active.End <= DateTime.UtcNow || (uuid != null && !IsSameUuid(active.Uuid, uuid)))
            return null;
        var copy = Copy(active);
        PlayerOptOut.Mask(copy);
        return copy;
    }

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
