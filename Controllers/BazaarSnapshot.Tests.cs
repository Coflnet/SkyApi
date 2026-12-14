using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Client;
using Coflnet.Sky.Bazaar.Client.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

/// <summary>
/// The current bazaar snapshot used to lag Hypixel by ~15 seconds: "now" was rounded to a 20 second bucket and
/// SkyBazaar caches every bucket for 10 seconds, so a request just before a new snapshot pinned the old one.
/// The no-timestamp variant was even kept in Cloudflare for 360 seconds.
/// </summary>
[TestFixture]
public class BazaarSnapshotTests
{
    private static readonly DateTime Now = new(2026, 12, 13, 23, 8, 29, 400, DateTimeKind.Utc);

    [Test]
    public async Task Live_requests_within_one_old_bucket_ask_for_distinct_current_times()
    {
        var early = await Request(Now.AddSeconds(-1), Now);
        var later = await Request(Now.AddSeconds(8), Now.AddSeconds(8));

        Assert.Multiple(() =>
        {
            Assert.That(early.QueryTime, Is.EqualTo(new DateTime(2026, 12, 13, 23, 8, 29, DateTimeKind.Utc)));
            Assert.That(later.QueryTime, Is.EqualTo(new DateTime(2026, 12, 13, 23, 8, 37, DateTimeKind.Utc)));
        });
    }

    [Test]
    public async Task Live_snapshot_is_only_cacheable_for_a_second()
    {
        var withTimestamp = await Request(Now, Now);
        var withoutTimestamp = await Request(default, Now);

        Assert.Multiple(() =>
        {
            Assert.That(withTimestamp.CacheControl, Is.EqualTo("public,max-age=1"));
            Assert.That(withoutTimestamp.CacheControl, Is.EqualTo("public,max-age=1"));
            Assert.That(withoutTimestamp.QueryTime, Is.EqualTo(new DateTime(2026, 12, 13, 23, 8, 29, DateTimeKind.Utc)));
        });
    }

    [Test]
    public async Task Client_clock_a_bit_off_still_gets_the_newest_snapshot()
    {
        var behind = await Request(Now.AddSeconds(-25), Now);
        var ahead = await Request(Now.AddMinutes(2), Now);

        Assert.Multiple(() =>
        {
            Assert.That(behind.QueryTime, Is.EqualTo(new DateTime(2026, 12, 13, 23, 8, 29, DateTimeKind.Utc)));
            Assert.That(ahead.QueryTime, Is.EqualTo(new DateTime(2026, 12, 13, 23, 8, 29, DateTimeKind.Utc)));
        });
    }

    [Test]
    public async Task Historic_snapshot_keeps_the_shared_twenty_second_bucket_and_long_cache()
    {
        var requested = new DateTime(2026, 1, 2, 3, 4, 15, DateTimeKind.Utc);

        var result = await Request(requested, Now);

        Assert.Multiple(() =>
        {
            Assert.That(result.QueryTime, Is.EqualTo(new DateTime(2026, 1, 2, 3, 4, 20, DateTimeKind.Utc)));
            Assert.That(result.CacheControl, Is.Null, "the 360 second attribute stays in charge");
        });
    }

    [TestCase(-29, true)]
    [TestCase(-31, false)]
    [TestCase(5, true)]
    public void Live_window_is_thirty_seconds(int offsetSeconds, bool live)
    {
        var now = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        Assert.That(BazaarSnapshotTime.IsLive(now.AddSeconds(offsetSeconds), now), Is.EqualTo(live));
    }

    private static async Task<(DateTime QueryTime, string CacheControl)> Request(DateTime timestamp, DateTime serverNow)
    {
        RequestOptions captured = null;
        var client = new Mock<IAsynchronousClient>();
        client.Setup(c => c.GetAsync<StorageQuickStatus>(It.IsAny<string>(), It.IsAny<RequestOptions>(),
                It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<string, RequestOptions, IReadableConfiguration, CancellationToken>((_, options, _, _) => captured = options)
            .ReturnsAsync(new ApiResponse<StorageQuickStatus>(HttpStatusCode.OK, new StorageQuickStatus()));
        var api = new BazaarApi(Mock.Of<ISynchronousClient>(), client.Object, new Configuration());
        var clock = new FakeTimeProvider(new DateTimeOffset(serverNow));
        var controller = new BazaarController(api, NullLogger<BazaarController>.Instance, clock)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        await controller.GetSnapshot("ENCHANTED_COPPER_BLOCK", timestamp);

        var time = DateTime.Parse(captured.QueryParameters["time"].Single(), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
        var header = controller.Response.Headers.CacheControl.ToString();
        return (time, string.IsNullOrEmpty(header) ? null : header);
    }
}
