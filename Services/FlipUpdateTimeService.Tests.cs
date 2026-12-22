using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Newtonsoft.Json;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

/// <summary>Tests for <see cref="FlipUpdateTimeService"/> and the endpoint serving it</summary>
[TestFixture]
public class FlipUpdateTimeServiceTests
{
    private static readonly DateTime LastUpdate = new(2026, 12, 12, 12, 57, 20);

    /// <summary>An update less than a minute ago is followed by the next one</summary>
    [Test]
    public void NextAfter_is_one_interval_after_a_recent_update()
    {
        var next = FlipUpdateTimeService.NextAfter(LastUpdate, LastUpdate.AddSeconds(30));

        Assert.That(next, Is.EqualTo(LastUpdate.AddMinutes(1)));
    }

    /// <summary>An old update is projected forward on the one minute grid</summary>
    [Test]
    public void NextAfter_stays_on_the_minute_grid_of_an_old_update()
    {
        var next = FlipUpdateTimeService.NextAfter(LastUpdate, LastUpdate.AddMinutes(23).AddSeconds(5));

        Assert.That(next, Is.EqualTo(LastUpdate.AddMinutes(24)));
    }

    /// <summary>An update due right now is still the next one</summary>
    [Test]
    public void NextAfter_keeps_an_update_that_is_exactly_now()
    {
        var next = FlipUpdateTimeService.NextAfter(LastUpdate, LastUpdate.AddMinutes(3));

        Assert.That(next, Is.EqualTo(LastUpdate.AddMinutes(3)));
    }

    /// <summary>
    /// Regression: the endpoint polled a stale updater replica every 10s inside the request (seen for 23 minutes),
    /// so browsers got a cloudflare 504 after 60s or gave up with "Failed to fetch".
    /// </summary>
    [Test]
    public async Task Answers_from_the_last_known_update_while_the_updater_is_stale()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(LastUpdate.AddMinutes(5).AddSeconds(3), TimeSpan.Zero));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var service = CreateService(time, LastUpdate, out var staleUpdater);
        await service.Refresh();
        var staleRefresh = service.Refresh();

        var next = await service.GetNextUpdate(TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(next, Is.EqualTo(LastUpdate.AddMinutes(6)));
            Assert.That(staleRefresh.IsCompleted, Is.False);
        });
        staleUpdater.SetResult(LastUpdate.AddMinutes(6));
        await staleRefresh;
    }

    /// <summary>Without any known time the request ends after the wait instead of polling</summary>
    [Test]
    public async Task Gives_up_after_the_wait_when_no_update_time_is_known()
    {
        var time = new FakeTimeProvider();
        var service = new FlipUpdateTimeService(() => new TaskCompletionSource<DateTime>().Task, time, NullLogger<FlipUpdateTimeService>.Instance);
        _ = service.Refresh();

        var next = service.GetNextUpdate(TimeSpan.FromSeconds(5), CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(5));

        Assert.That(await next, Is.Null);
    }

    /// <summary>A request during the first load gets the time once it arrives</summary>
    [Test]
    public async Task Answers_as_soon_as_the_first_update_time_arrives()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(LastUpdate.AddSeconds(10), TimeSpan.Zero));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var firstLoad = new TaskCompletionSource<DateTime>();
        var service = new FlipUpdateTimeService(() => firstLoad.Task, time, NullLogger<FlipUpdateTimeService>.Instance);
        var refresh = service.Refresh();

        var next = service.GetNextUpdate(TimeSpan.FromSeconds(5), CancellationToken.None);
        firstLoad.SetResult(LastUpdate);
        await refresh;

        Assert.That(await next, Is.EqualTo(LastUpdate.AddMinutes(1)));
    }

    /// <summary>The endpoint answers right away while the updater refresh still waits</summary>
    [Test]
    public async Task Endpoint_does_not_wait_for_a_stale_updater()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(LastUpdate.AddMinutes(2).AddSeconds(1), TimeSpan.Zero));
        time.SetLocalTimeZone(TimeZoneInfo.Utc);
        var service = CreateService(time, LastUpdate, out _);
        await service.Refresh();
        _ = service.Refresh();
        using var host = FlipControllerCacheTests.CreateHost(out _, builder => builder.ConfigureTestServices(services => services.AddSingleton(service)));
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/flip/update/when");
        // the whitelisted client id skips the redis backed rate limit store
        request.Headers.Add("X-ClientId", "cache-regression-test");
        var watch = Stopwatch.StartNew();

        var response = await client.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(JsonConvert.DeserializeObject<DateTime>(body), Is.EqualTo(LastUpdate.AddMinutes(3)));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        });
    }

    /// <summary>The service the endpoint gets in production resolves with its updater constructor</summary>
    [Test]
    public void Resolves_from_the_application_services()
    {
        using var host = FlipControllerCacheTests.CreateHost(out _);

        Assert.That(host.Services.GetRequiredService<FlipUpdateTimeService>(), Is.Not.Null);
    }

    /// <summary>A 503 is not kept by browser caches for the class wide two minutes</summary>
    [Test]
    public async Task Unknown_update_time_is_not_cacheable()
    {
        var time = new FakeTimeProvider();
        var service = new FlipUpdateTimeService(() => Task.FromException<DateTime>(new Exception("stale")), time, NullLogger<FlipUpdateTimeService>.Instance);
        var controller = new FlipController(null, null, null, null, null, null, null, null, null)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() }
        };

        var pending = controller.GetFlipTime(service);
        time.Advance(TimeSpan.FromSeconds(5));
        var result = await pending;

        Assert.Multiple(() =>
        {
            Assert.That((result.Result as Microsoft.AspNetCore.Mvc.StatusCodeResult)?.StatusCode, Is.EqualTo(503));
            Assert.That(controller.Response.Headers.CacheControl.ToString(), Is.EqualTo("no-store"));
        });
    }

    /// <summary>Stopping the pod does not wait for an updater that stays stale</summary>
    [Test]
    public async Task Stops_while_the_updater_is_stale()
    {
        var refreshing = new TaskCompletionSource();
        var staleUpdater = new TaskCompletionSource<DateTime>();
        var service = new FlipUpdateTimeService(() =>
        {
            refreshing.TrySetResult();
            return staleUpdater.Task;
        }, TimeProvider.System, NullLogger<FlipUpdateTimeService>.Instance);
        await service.StartAsync(CancellationToken.None);
        await refreshing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var watch = Stopwatch.StartNew();

        await service.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);

        Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }

    /// <summary>First refresh returns <paramref name="lastUpdate"/>, later ones wait for <paramref name="staleUpdater"/></summary>
    private static FlipUpdateTimeService CreateService(TimeProvider time, DateTime lastUpdate, out TaskCompletionSource<DateTime> staleUpdater)
    {
        var pending = new TaskCompletionSource<DateTime>();
        staleUpdater = pending;
        var calls = 0;
        return new FlipUpdateTimeService(
            () => Interlocked.Increment(ref calls) == 1 ? Task.FromResult(lastUpdate) : pending.Task,
            time,
            NullLogger<FlipUpdateTimeService>.Instance);
    }
}
