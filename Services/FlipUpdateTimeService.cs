using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.MC;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Knows when the hypixel auction api updates next without making a request wait for the updater.
/// The updater answers <c>/api/time</c> with a default value while its replica has no recent pull, and
/// <see cref="NextUpdateRetriever.GetLastUpdate"/> then polls every 10 seconds until one is fresh (observed for 23 minutes).
/// That polling runs in the background here; requests get the next update on the one minute grid of the last known time.
/// </summary>
public class FlipUpdateTimeService : BackgroundService
{
    /// <summary>The hypixel auction api updates once per minute</summary>
    public static readonly TimeSpan UpdateInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(1);
    private readonly Func<Task<DateTime>> loadLastUpdate;
    private readonly TimeProvider time;
    private readonly ILogger<FlipUpdateTimeService> logger;
    private readonly TaskCompletionSource firstLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object sync = new();
    private DateTime? lastUpdate;

    /// <summary>Creates an instance that reads the time from the updater</summary>
    public FlipUpdateTimeService(TimeProvider time, ILogger<FlipUpdateTimeService> logger)
        : this(() => new NextUpdateRetriever().GetLastUpdate(), time, logger)
    {
    }

    /// <summary>Creates an instance with a custom source of the last update time</summary>
    public FlipUpdateTimeService(Func<Task<DateTime>> loadLastUpdate, TimeProvider time, ILogger<FlipUpdateTimeService> logger)
    {
        this.loadLastUpdate = loadLastUpdate;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>
    /// The next api update after now, null if no update time is known after waiting <paramref name="maxWait"/> for the first one
    /// </summary>
    public async Task<DateTime?> GetNextUpdate(TimeSpan maxWait, CancellationToken token)
    {
        if (LastUpdate == null)
            await WaitForFirstLoad(maxWait, token);
        if (LastUpdate is not DateTime last)
            return null;
        return NextAfter(last, time.GetLocalNow().DateTime);
    }

    /// <summary>Loads the last update time once, waits as long as the updater needs to report a fresh one</summary>
    public async Task Refresh()
    {
        try
        {
            Remember(await loadLastUpdate());
        }
        catch (Exception e)
        {
            logger.LogError(e, "loading the last api update time");
        }
    }

    /// <summary>The first update on the one minute grid of <paramref name="lastUpdate"/> that is at least one interval later and not before <paramref name="now"/></summary>
    public static DateTime NextAfter(DateTime lastUpdate, DateTime now)
    {
        var next = lastUpdate + UpdateInterval;
        if (next >= now)
            return next;
        var missedUpdates = Math.Ceiling((now - next) / UpdateInterval);
        return next + missedUpdates * UpdateInterval;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // the updater may stay stale for minutes, shutdown must not wait for it
            await Refresh().WaitAsync(stoppingToken);
            await Task.Delay(RefreshInterval, time, stoppingToken);
        }
    }

    private DateTime? LastUpdate
    {
        get { lock (sync) return lastUpdate; }
    }

    private void Remember(DateTime value)
    {
        lock (sync)
            lastUpdate = value;
        firstLoad.TrySetResult();
    }

    private async Task WaitForFirstLoad(TimeSpan maxWait, CancellationToken token)
    {
        try
        {
            await firstLoad.Task.WaitAsync(maxWait, time, token);
        }
        catch (TimeoutException)
        {
            // still unknown, the caller answers without a time
        }
    }
}
