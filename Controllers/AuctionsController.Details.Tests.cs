using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using NUnit.Framework;
using static Coflnet.Sky.Api.Controller.AuctionsControllerArchiveTests;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class AuctionDetailsTests
{
    [TestCase(0L, 62_000_000L, new long[] { 62_000_000, 1_000_000 })]
    [TestCase(40L, 90L, new long[] { 90 })]
    [TestCase(40L, 90L, new long[] { 10, 90, 50 })]
    [TestCase(100L, 100L, new long[] { 90 })]
    [TestCase(80L, 80L, new long[] { })]
    [TestCase(0L, 0L, new long[] { })]
    public async Task ReturnsHighestKnownBid(long storedAmount, long expected, long[] bidAmounts)
    {
        using var db = CreateContext();
        var uuid = Guid.NewGuid().ToString("N");
        db.Auctions.Add(new SaveAuction
        {
            Uuid = uuid, UId = AuctionService.Instance.GetId(uuid), ItemName = "Jade Belt", Tag = "JADE_BELT",
            StartingBid = 62_000_000, HighestBidAmount = storedAmount,
            Bids = bidAmounts.Select(amount => new SaveBids { Amount = amount }).ToList()
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var descriptions = CreateDescriptions();

        var result = await CreateController(db, null, descriptions).getAuctionDetails(uuid);

        Assert.That(result.Value?.HighestBidAmount, Is.EqualTo(expected));
        Assert.That(db.ChangeTracker.HasChanges(), Is.False);
    }
}
