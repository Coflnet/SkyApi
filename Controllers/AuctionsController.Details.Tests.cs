using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Auctions.Client.Api;
using Coflnet.Sky.Auctions.Client.Client;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using fNbt.Tags;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using static Coflnet.Sky.Api.Controller.AuctionsControllerArchiveTests;
using ArchiveAuction = Coflnet.Sky.Auctions.Client.Model.SaveAuction;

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
    private const string Seller = "11111111111141118111111111111111";
    private const string Bidder = "22222222222242228222222222222222";
    private static readonly string OptedOut = PlayerOptOut.LegacyPlayerUuids[0];
    private static readonly long Uid = AuctionService.Instance.GetId(AuctionUuid);

    private HypixelContext db;
    private ModDescriptionService descriptions;
    private Mock<IAuctionApi> archive;
    private ActiveAuctionReplica replica;
    private ActiveAuctionDetails details;
    private FakeTimeProvider clock;

    [SetUp]
    public void Setup()
    {
        db = CreateContext();
        descriptions = CreateDescriptions();
        archive = new Mock<IAuctionApi>(MockBehavior.Strict);
        replica = new ActiveAuctionReplica(new ConfigurationBuilder().Build(), new ActiveAuctionSet(), null, null,
            NullLogger<ActiveAuctionReplica>.Instance);
        replica.Set.MarkReady();
        clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        details = new ActiveAuctionDetails(replica, clock);
        details.OptOutLoaded();
    }

    [TearDown]
    public void TearDown()
    {
        db.Dispose();
        descriptions.Dispose();
    }

    [TestCase(AuctionUuid)]
    [TestCase("01234567-89ab-4def-0123-456789abcdef")]
    [TestCase("0123456789ab4def0", Description = "short uid")]
    public async Task UncommittedAuctionIsAnsweredFromTheReplica(string requested)
    {
        AddRunning();
        var before = Count("replica");

        var result = await Request(requested);

        Assert.That(result.Value?.Uuid, Is.EqualTo(AuctionUuid));
        Assert.That(result.Value.AuctioneerId, Is.EqualTo(Seller));
        Assert.That(result.Value.HighestBidAmount, Is.EqualTo(90));
        Assert.That(result.Value.Enchantments.Single().Level, Is.EqualTo(6));
        Assert.That(Count("replica"), Is.EqualTo(before + 1));
        archive.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ReplicaAnswerHasTheShapeOfTheDatabaseAnswer()
    {
        AddRunning();
        var fromReplica = await Request(AuctionUuid);
        db.Auctions.Add(Running());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var fromDatabase = await Request(AuctionUuid);

        Assert.That(ToJson(fromReplica), Is.EqualTo(ToJson(fromDatabase)).Using<JToken>(JToken.DeepEquals));
    }

    [Test]
    public async Task SharedAuctionIsNotModified()
    {
        AddRunning(a =>
        {
            a.ItemName = null;
            a.AuctioneerId = OptedOut;
            a.Bids[0].Bidder = OptedOut;
        });
        replica.Set.TryGet(Uid, out var shared);
        var before = JsonConvert.SerializeObject(shared);

        var result = await Request(AuctionUuid);

        Assert.That(result.Value.ItemName, Is.Not.Empty);
        Assert.That(JsonConvert.SerializeObject(shared), Is.EqualTo(before));
        Assert.That(result.Value.Bids, Is.Not.SameAs(shared.Bids));
        Assert.That(result.Value.Bids[0], Is.Not.SameAs(shared.Bids[0]));
        Assert.That(result.Value.FlatenedNBT, Is.Not.SameAs(shared.FlatenedNBT));
    }

    [Test]
    public async Task OptedOutPlayersAreMasked()
    {
        AddRunning(a =>
        {
            a.AuctioneerId = OptedOut;
            a.ProfileId = OptedOut;
            a.Bids[0].Bidder = OptedOut;
            a.Bids[0].ProfileId = OptedOut;
        });

        var result = await Request(AuctionUuid);

        Assert.That(PlayerOptOut.IsAnonymousUuid(result.Value.AuctioneerId), Is.True);
        Assert.That(PlayerOptOut.IsAnonymousUuid(result.Value.Bids[0].Bidder), Is.True);
        Assert.That(result.Value.Bids[1].Bidder, Is.EqualTo(Bidder));
        Assert.That(JsonConvert.SerializeObject(result.Value), Does.Not.Contain(OptedOut));
    }

    [Test]
    public async Task OtherAuctionWithTheSameUidFallsThrough()
    {
        var other = AuctionUuid[..^1] + "0";
        Assert.That(AuctionService.Instance.GetId(other), Is.EqualTo(Uid));
        AddRunning();

        await AssertAnsweredByArchive(other);
    }

    [Test]
    public async Task UnreadyReplicaFallsThrough()
    {
        replica = new ActiveAuctionReplica(new ConfigurationBuilder().Build(), new ActiveAuctionSet(), null, null,
            NullLogger<ActiveAuctionReplica>.Instance);
        details = new ActiveAuctionDetails(replica, clock);
        details.OptOutLoaded();
        AddRunning();

        await AssertAnsweredByArchive(AuctionUuid);
    }

    [Test]
    public async Task ReplicaIsNotUsedBeforeTheOptOutListIsLoaded()
    {
        details = new ActiveAuctionDetails(replica, clock);
        AddRunning();

        await AssertAnsweredByArchive(AuctionUuid);
    }

    [Test]
    public async Task ReplicaIsPausedWhileTheOptOutListIsTooOld()
    {
        AddRunning();
        clock.Advance(ActiveAuctionDetails.MaxOptOutAge);
        Assert.That((await Request(AuctionUuid)).Value?.ItemName, Is.EqualTo("Aspect of the End"));

        clock.Advance(TimeSpan.FromSeconds(1));
        await AssertAnsweredByArchive(AuctionUuid);

        details.OptOutLoaded();
        Assert.That((await Request(AuctionUuid)).Value?.ItemName, Is.EqualTo("Aspect of the End"));
    }

    [Test]
    public async Task MissingReplicaFallsThrough()
    {
        details = null;

        await AssertAnsweredByArchive(AuctionUuid);
    }

    [Test]
    public async Task ExpiredAuctionFallsThrough()
    {
        AddRunning();
        replica.Set.TryGet(Uid, out var stored);
        stored.End = clock.GetUtcNow().UtcDateTime;

        await AssertAnsweredByArchive(AuctionUuid);
    }

    [Test]
    public async Task DatabaseWinsOverTheReplica()
    {
        AddRunning();
        var stored = Running();
        stored.ItemName = "Stored";
        db.Auctions.Add(stored);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var before = Count("mariadb");

        var result = await Request(AuctionUuid);

        Assert.That(result.Value?.ItemName, Is.EqualTo("Stored"));
        Assert.That(Count("mariadb"), Is.EqualTo(before + 1));
    }

    [Test]
    public async Task UnknownAuctionCountsAsMiss()
    {
        archive.Setup(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(404, "Unknown auction"));
        var before = Count("miss");

        var result = await Request(AuctionUuid);

        Assert.That(result.Result, Is.TypeOf<NotFoundObjectResult>());
        Assert.That(Count("miss"), Is.EqualTo(before + 1));
    }

    private async Task AssertAnsweredByArchive(string uuid)
    {
        var json = $$"""{"uuid":"{{uuid}}","tag":"STICK","itemName":"Archived","enchantments":[],"bids":[]}""";
        archive.Setup(a => a.ApiAuctionUuidGetWithHttpInfoAsync(uuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResponse<ArchiveAuction>(HttpStatusCode.OK, null, json));
        var before = Count("archive");

        var result = await Request(uuid);

        Assert.That(result.Value?.ItemName, Is.EqualTo("Archived"));
        Assert.That(Count("archive"), Is.EqualTo(before + 1));
    }

    private Task<ActionResult<Coflnet.Sky.Commands.EnchantColorMapper.ColorSaveAuction>> Request(string id)
        => CreateController(db, archive.Object, descriptions, details).getAuctionDetails(id);

    private static double Count(string source) => AuctionsController.DetailsSource.WithLabels(source).Value;

    private static JToken ToJson(ActionResult<Coflnet.Sky.Commands.EnchantColorMapper.ColorSaveAuction> result)
        => JToken.Parse(JsonConvert.SerializeObject(result.Value));

    private void AddRunning(Action<SaveAuction> change = null)
    {
        var auction = Running();
        change?.Invoke(auction);
        Assert.That(replica.Set.Upsert(auction, "NEW_AUCTION"), Is.True);
    }

    private static SaveAuction Running()
    {
        var start = DateTime.UtcNow.Date;
        return new SaveAuction
        {
            Uuid = AuctionUuid, UId = Uid, Tag = "ASPECT_OF_THE_END", ItemName = "Aspect of the End", Count = 1,
            StartingBid = 10, HighestBidAmount = 90, AuctioneerId = Seller, Start = start, End = start.AddDays(3), ItemCreatedAt = start,
            Tier = Tier.RARE, Category = Category.WEAPON, Reforge = ItemReferences.Reforge.Sharp,
            NbtData = new NbtData(new NbtCompound("") { new NbtString("id", "ASPECT_OF_THE_END"), new NbtInt("hot_potato_count", 10) }),
            Enchantments = [new Enchantment(Enchantment.EnchantmentType.sharpness, 6)],
            Bids =
            [
                new SaveBids { Bidder = Seller, Amount = 20, Timestamp = start },
                new SaveBids { Bidder = Bidder, Amount = 90, Timestamp = start }
            ]
        };
    }
}
