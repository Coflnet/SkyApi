using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Auctions.Client.Api;
using Coflnet.Sky.Auctions.Client.Client;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using ArchiveAuction = Coflnet.Sky.Auctions.Client.Model.SaveAuction;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class AuctionsControllerArchiveTests
{
    private const string AuctionUuid = "0123456789abcdef0123456789abcdef";

    [Test]
    public async Task InvalidAuctionUuidIsRejectedBeforeLookup()
    {
        var controller = CreateController(null, null);

        var result = await controller.getAuctionDetails("not-an-auction-uuid");

        Assert.That(result.Result, Is.TypeOf<BadRequestObjectResult>());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task MissingArchiveEntryReturnsNotFound(bool throws)
    {
        using var context = CreateContext();
        var api = new Mock<IAuctionApi>(MockBehavior.Strict);
        var request = api.Setup(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()));
        if (throws)
            request.ThrowsAsync(new ApiException(404, "Unknown auction"));
        else
            request.ReturnsAsync(new ApiResponse<ArchiveAuction>(HttpStatusCode.NotFound, null, ""));

        var result = await CreateController(context, api.Object).getAuctionDetails(AuctionUuid);

        Assert.That(result.Result, Is.TypeOf<NotFoundObjectResult>());
        api.Verify(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task ArchivedAuctionStillReturnsDetails()
    {
        using var context = CreateContext();
        using var descriptions = CreateDescriptions();
        var api = new Mock<IAuctionApi>(MockBehavior.Strict);
        var json = $$"""
            {"uuid":"{{AuctionUuid}}","tag":"STICK","itemName":"Stick","enchantments":[],
             "highestBidAmount":40,"bids":[{"amount":10},{"amount":90},{"amount":50}]}
            """;
        api.Setup(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResponse<ArchiveAuction>(HttpStatusCode.OK, null, json));

        var result = await CreateController(context, api.Object, descriptions).getAuctionDetails(Guid.Parse(AuctionUuid).ToString("D"));

        Assert.That(result.Value?.Uuid, Is.EqualTo(AuctionUuid));
        Assert.That(result.Value?.ItemName, Is.EqualTo("Stick"));
        Assert.That(result.Value?.HighestBidAmount, Is.EqualTo(90));
        api.Verify(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestCase(0x1a2b3c4d5e6f7890L, 17)]
    [TestCase(0x1a2b3c4d5e6f789L, 16)]
    [TestCase(0x2b3c4d5e6f789aL, 15)]
    [TestCase(0x2b3c4d5e6f789L, 14)]
    [TestCase(0xb3c4d5e6f789L, 13)]
    [TestCase(0x12345678L, 8)]
    public async Task ShortUidFromGetUuidFindsStoredAuction(long internId, int expectedLength)
    {
        var shortUid = new AuctionService().GetUuid(internId);
        Assert.That(shortUid, Has.Length.EqualTo(expectedLength));
        using var context = CreateContext();
        context.Auctions.Add(new SaveAuction { UId = internId, Uuid = AuctionUuid, Tag = "STICK", ItemName = "Stick" });
        await context.SaveChangesAsync();
        using var descriptions = CreateDescriptions();

        var result = await CreateController(context, new Mock<IAuctionApi>(MockBehavior.Strict).Object, descriptions).getAuctionDetails(shortUid);

        Assert.That(result.Value?.Uuid, Is.EqualTo(AuctionUuid));
    }

    [Test]
    public async Task MissingShortUidReturnsNotFoundWithoutAskingArchive()
    {
        var shortUid = new AuctionService().GetUuid(0x1a2b3c4d5e6f7890L);
        using var context = CreateContext();
        var api = new Mock<IAuctionApi>(MockBehavior.Strict);

        var result = await CreateController(context, api.Object).getAuctionDetails(shortUid);

        Assert.That(result.Result, Is.TypeOf<NotFoundObjectResult>());
        api.VerifyNoOtherCalls();
    }

    [TestCase("1a2b3c4d5e6fz7890")]
    [TestCase("1a2b3c4d5e")]
    [TestCase("1a2b3c4d5e6f")]
    [TestCase("12a05f200")]
    [TestCase("1a2b3c4d5e6f7890123")]
    [TestCase("")]
    public async Task MalformedShortUidIsRejected(string value)
    {
        var result = await CreateController(null, null).getAuctionDetails(value);

        Assert.That(result.Result, Is.TypeOf<BadRequestObjectResult>());
    }

    [Test]
    public void ShortUidRoundTripsGetUuidForManyIds()
    {
        var service = new AuctionService();
        var random = new Random(1234);
        var ids = new System.Collections.Generic.List<long>
        {
            0, 1, 255, 4_999_999_999, 5_000_000_000, 5_000_000_001, -1, long.MinValue, long.MaxValue, 1L << 44, (1L << 44) - 1,
            1L << 48, 1L << 60, (1L << 60) + 12345
        };
        for (int bits = 1; bits < 63; bits++)
            ids.Add(random.NextInt64(1L << (bits - 1), 1L << bits));
        for (int i = 0; i < 2000; i++)
            ids.Add(random.NextInt64(long.MinValue, long.MaxValue));
        var checkedIds = 0;
        foreach (var id in ids)
        {
            string shortUid;
            try { shortUid = service.GetUuid(id); }
            catch (ArgumentOutOfRangeException) when (id >= 5_000_000_000 && id < 1L << 44) { continue; } // GetUuid can't print these ids
            Assert.That(AuctionsController.TryParseShortUid(shortUid, out var parsed), Is.True, $"{id} -> {shortUid}");
            Assert.That(parsed, Is.EqualTo(id == 0 ? 1 : id), $"{id} -> {shortUid}");
            checkedIds++;
        }
        Assert.That(checkedIds, Is.GreaterThan(1500));
    }

    [Test]
    public void ShortUidMatchesGetIdForSixteenAndSeventeenChars()
    {
        var service = new AuctionService();
        foreach (var uid in new[] { "1a2b3c4d5e6f7890", "1a2b3c4d5e6f78901", "00000000000040000", "0000000000004000" })
        {
            Assert.That(AuctionsController.TryParseShortUid(uid, out var parsed), Is.True);
            Assert.That(parsed, Is.EqualTo(service.GetId(uid)), uid);
        }
    }

    [Test]
    public void ArchiveServerErrorPropagates()
    {
        using var context = CreateContext();
        var api = new Mock<IAuctionApi>(MockBehavior.Strict);
        var failure = new ApiException(500, "Archive unavailable");
        api.Setup(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        Assert.That(Assert.ThrowsAsync<ApiException>(() => CreateController(context, api.Object).getAuctionDetails(AuctionUuid)), Is.SameAs(failure));
        api.Verify(a => a.ApiAuctionUuidGetWithHttpInfoAsync(AuctionUuid, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    internal static HypixelContext CreateContext() => new(new DbContextOptionsBuilder<HypixelContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    internal static ModDescriptionService CreateDescriptions() => new(null, null, null, null, null, null,
        NullLogger<ModDescriptionService>.Instance, null, null, null, null, null, null, null, null, null, null);

    internal static AuctionsController CreateController(HypixelContext context, IAuctionApi api, ModDescriptionService descriptions = null,
        ActiveAuctionDetails activeDetails = null)
        => new(new AuctionService(), context, NullLogger<AuctionsController>.Instance, null, null, null, null, null, null,
            null, descriptions, api, null, null, null, null, null, null, null, null, TimeProvider.System, activeDetails);
}
