using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class AuctionDetailsTests
{
    [TestCase(0L, 62_000_000L, new long[] { 62_000_000, 1_000_000 })]
    [TestCase(40L, 90L, new long[] { 90 })]
    [TestCase(100L, 100L, new long[] { 90 })]
    [TestCase(80L, 80L, new long[] { })]
    [TestCase(0L, 0L, new long[] { })]
    public async Task ReturnsHighestKnownBid(long storedAmount, long expected, long[] bidAmounts)
    {
        var options = new DbContextOptionsBuilder<HypixelContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new HypixelContext(options);
        var uuid = Guid.NewGuid().ToString("N");
        var auctionService = AuctionService.Instance;
        db.Auctions.Add(new SaveAuction
        {
            Uuid = uuid, UId = auctionService.GetId(uuid), ItemName = "Jade Belt", Tag = "JADE_BELT",
            StartingBid = 62_000_000, HighestBidAmount = storedAmount,
            Bids = bidAmounts.Select(amount => new SaveBids { Amount = amount }).ToList()
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        using var descriptions = new ModDescriptionService(null, null, null, null, null, null, null,
            null, null, null, null, null, null, null, null, null, null);
        var controller = new AuctionsController(auctionService, db, null, null, null, null, null, null, null,
            null, descriptions, null, null, null, null, null, null, null, null, null, TimeProvider.System);

        var result = await controller.getAuctionDetails(uuid);

        Assert.That(result.HighestBidAmount, Is.EqualTo(expected));
        Assert.That(db.ChangeTracker.HasChanges(), Is.False);
    }
}
