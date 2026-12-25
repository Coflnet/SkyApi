using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using fNbt.Tags;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Newtonsoft.Json;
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

public class RunningAuctionDetailsTests
{
    private const string AuctionUuid = "0123456789ab4def0123456789abcdef";
    private const string Bidder = "22222222222242228222222222222222";
    private static readonly string OptedOut = PlayerOptOut.LegacyPlayerUuids[0];
    private static readonly long Uid = AuctionService.Instance.GetId(AuctionUuid);

    private ActiveAuctionReplica replica;
    private ActiveAuctionDetails details;
    private FakeTimeProvider clock;

    [SetUp]
    public void Setup()
    {
        replica = new ActiveAuctionReplica(new ConfigurationBuilder().Build(), new ActiveAuctionSet(), null, null, NullLogger<ActiveAuctionReplica>.Instance);
        clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        details = new ActiveAuctionDetails(replica, clock);
        replica.Set.Upsert(Running(OptedOut), "NEW_AUCTION");
    }

    [TestCase(AuctionUuid)]
    [TestCase("01234567-89ab-4def-0123-456789abcdef")]
    [TestCase("0123456789ab4def0", Description = "short uid")]
    public async Task ReplicaAnswersLikeTheDatabaseUntilTheAuctionIsStored(string requested)
    {
        replica.Set.MarkReady();
        details.OptOutLoaded();
        replica.Set.Upsert(Running(Bidder, bid: 100), "NEW_BID");
        using var db = CreateContext();
        using var descriptions = CreateDescriptions();
        var controller = CreateController(db, null, descriptions);
        var fromReplica = await controller.getAuctionDetails(requested, details);
        db.Auctions.Add(Running(Bidder, bid: 100));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var fromDatabase = await controller.getAuctionDetails(requested);

        Assert.That(fromReplica.Value?.HighestBidAmount, Is.EqualTo(100));
        Assert.That(JsonConvert.SerializeObject(fromReplica.Value), Is.EqualTo(JsonConvert.SerializeObject(fromDatabase.Value)));
    }

    [Test]
    public void OptedOutPlayersAreMaskedInACopy()
    {
        replica.Set.MarkReady();
        details.OptOutLoaded();
        replica.Set.TryGet(Uid, out var shared);
        var before = JsonConvert.SerializeObject(shared);

        var result = details.Find(Uid, AuctionUuid);

        Assert.That(PlayerOptOut.IsAnonymousUuid(result.AuctioneerId), Is.True);
        Assert.That(PlayerOptOut.IsAnonymousUuid(result.Bids[0].Bidder), Is.True);
        Assert.That(JsonConvert.SerializeObject(result), Does.Not.Contain(OptedOut));
        Assert.That(JsonConvert.SerializeObject(shared), Is.EqualTo(before));
    }

    [Test]
    public void FindsNothingUnlessReadyRunningAndRecentlyLoaded()
    {
        details.OptOutLoaded();
        Assert.That(details.Find(Uid, AuctionUuid), Is.Null, "replica not ready");
        replica.Set.MarkReady();
        Assert.That(details.Find(Uid, AuctionUuid), Is.Not.Null);
        Assert.That(details.Find(Uid, AuctionUuid[..^1] + "0"), Is.Null, "other auction with the same uid");
        Assert.That(new ActiveAuctionDetails(replica, clock).Find(Uid, AuctionUuid), Is.Null, "opt-outs never loaded");

        clock.Advance(ActiveAuctionDetails.MaxOptOutAge + TimeSpan.FromSeconds(1));
        Assert.That(details.Find(Uid, AuctionUuid), Is.Null, "opt-outs too old");

        clock.Advance(TimeSpan.FromDays(3));
        details.OptOutLoaded();
        Assert.That(details.Find(Uid, AuctionUuid), Is.Null, "ended");
    }

    private static SaveAuction Running(string player, long bid = 90)
    {
        var start = DateTime.UtcNow.Date;
        return new SaveAuction
        {
            Uuid = AuctionUuid, UId = Uid, Tag = "ASPECT_OF_THE_END", ItemName = "Aspect of the End", Count = 1,
            StartingBid = 10, HighestBidAmount = bid, AuctioneerId = player, ProfileId = player, Start = start, End = start.AddDays(3), ItemCreatedAt = start,
            Tier = Tier.RARE, Category = Category.WEAPON, Reforge = ItemReferences.Reforge.Sharp,
            NbtData = new NbtData(new NbtCompound("") { new NbtString("id", "ASPECT_OF_THE_END"), new NbtInt("hot_potato_count", 10) }),
            Enchantments = [new Enchantment(Enchantment.EnchantmentType.sharpness, 6)],
            Bids = [new SaveBids { Bidder = player, ProfileId = player, Amount = bid, Timestamp = start }]
        };
    }
}
