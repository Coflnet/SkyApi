using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Auctions.Client.Api;
using Coflnet.Sky.Core;
using Moq;
using NUnit.Framework;
using ClientExportFlags = Coflnet.Sky.Auctions.Client.Model.ExportFlags;
using ClientExportRequest = Coflnet.Sky.Auctions.Client.Model.ExportRequest;
using ClientExportStatus = Coflnet.Sky.Auctions.Client.Model.ExportStatus;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
/// <summary>The exports page: a login is enough, only the user's own jobs, nothing private, finished ones for 7 days.</summary>
public class ArchiveExportsTests
{
    private static readonly DateTime Now = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);
    private Mock<IExportApi> exportApi;

    [SetUp]
    public void Setup()
    {
        exportApi = new Mock<IExportApi>();
    }

    private static ClientExportRequest Job(ClientExportStatus status, double requestedDaysAgo, double? completedDaysAgo = null) => new()
    {
        JobId = Guid.NewGuid(),
        ByEmail = "user@example.com",
        DiscordWebhookUrl = "https://discord.com/api/webhooks/1/secret",
        S3Key = "exports/2026-02-27/key.csv",
        ItemTag = "HYPERION",
        Status = status,
        RequestedAt = Now.AddDays(-requestedDaysAgo),
        CompletedAt = completedDaysAgo == null ? null : Now.AddDays(-completedDaysAgo.Value),
        SignedUrl = status == ClientExportStatus.Done ? "https://bucket/signed" : null,
        SignedUrlExpiresAt = completedDaysAgo == null ? null : Now.AddDays(7 - completedDaysAgo.Value),
        Error = "boom",
        Filters = new Dictionary<string, string> { ["EndAfter"] = "1", ["endBefore"] = "2", ["Rarity"] = "EPIC" },
        Flags = ClientExportFlags.UniqueItems,
        Columns = new List<string> { "full" },
    };

    [Test]
    public async Task Lists_running_jobs_and_finished_ones_for_seven_days_newest_first()
    {
        var running = Job(ClientExportStatus.InProgress, 30);
        var fresh = Job(ClientExportStatus.Done, 1, 0.5);
        var old = Job(ClientExportStatus.Done, 9, 8);
        var failed = Job(ClientExportStatus.Failed, 2, 2);
        var deleted = Job(ClientExportStatus.Deleted, 1, 1);
        exportApi.Setup(e => e.ExportJobsEmailGetAsync("user@example.com", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ClientExportRequest> { old, failed, fresh, running, deleted });

        var list = await Controller("free").GetArchiveExports();

        Assert.That(list.Select(e => e.JobId), Is.EqualTo(new[] { fresh.JobId, failed.JobId, running.JobId }));
        var done = list[0];
        Assert.That(done.DownloadUrl, Is.EqualTo("https://bucket/signed"));
        Assert.That(done.ExpiresAt, Is.EqualTo(Now.AddDays(6.5)));
        Assert.That(done.Error, Is.Null);
        Assert.That(done.Filters.Keys, Is.EqualTo(new[] { "Rarity" }));
        Assert.That(done.FullAuctions && done.OnlyLastSale, Is.True);
        Assert.That(list[1].Error, Is.EqualTo("boom"));
        Assert.That(list[1].DownloadUrl, Is.Null);
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(list);
        Assert.That(json, Does.Not.Contain("secret").And.Not.Contain("user@example.com").And.Not.Contain("exports/2026"));
    }

    [Test]
    public void Needs_a_login()
    {
        var error = Assert.ThrowsAsync<CoflnetException>(() => Controller(null).GetArchiveExports());
        Assert.That(error.Slug, Is.EqualTo("not_logged_in"));
        Assert.ThrowsAsync<CoflnetException>(() => Controller(null).AbortArchiveExport(Guid.NewGuid()));
        exportApi.VerifyNoOtherCalls();
    }

    [Test]
    public async Task Abort_is_sent_for_the_signed_in_user()
    {
        var id = Guid.NewGuid();
        await Controller("free").AbortArchiveExport(id);
        exportApi.Verify(e => e.ExportJobsEmailJobIdAbortPostAsync("user@example.com", id, It.IsAny<int>(), It.IsAny<CancellationToken>()));
    }

    [Test]
    public void Abort_rejections_of_the_export_service_keep_their_slug()
    {
        var id = Guid.NewGuid();
        var body = "{\"slug\":\"not_abortable\",\"message\":\"The export already finished\",\"trace\":null}";
        exportApi.Setup(e => e.ExportJobsEmailJobIdAbortPostAsync("user@example.com", id, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Coflnet.Sky.Auctions.Client.Client.ApiException(400, "Error calling ExportJobsEmailJobIdAbortPost: " + body, body));

        var error = Assert.ThrowsAsync<CoflnetException>(() => Controller("free").AbortArchiveExport(id));
        Assert.That(error.Slug, Is.EqualTo("not_abortable"));
        Assert.That(error.Message, Is.EqualTo("The export already finished"));
    }

    [TestCase(500, "{\"slug\":\"internal_error\",\"message\":\"x\"}")]
    [TestCase(400, "not json")]
    [TestCase(404, "{\"title\":\"Not Found\"}")]
    public void Other_export_service_errors_are_not_turned_into_user_errors(int status, string body)
    {
        exportApi.Setup(e => e.ExportJobsEmailGetAsync("user@example.com", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Coflnet.Sky.Auctions.Client.Client.ApiException(status, "Error calling ExportJobsEmailGet: " + body, body));

        Assert.ThrowsAsync<Coflnet.Sky.Auctions.Client.Client.ApiException>(() => Controller("free").GetArchiveExports());
    }

    private AuctionsController Controller(string tier)
    {
        var controller = ArchiveAccessTests.CreateController(tier, new DateTimeOffset(Now));
        ArchiveAccessTests.SetField(controller, "exportApi", exportApi.Object);
        return controller;
    }
}
