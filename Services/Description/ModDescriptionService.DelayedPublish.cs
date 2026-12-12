using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Inventory updates whose user id was not known on the (fast) lore response path wait for the lookup
/// off the response path, with a longer budget, before they are produced.
/// Pending publishes are not drained on shutdown, an update still waiting for its user id is lost then.
/// </summary>
public partial class ModDescriptionService
{
    private const long DefaultMaxPendingPublishBytes = 64L * 1024 * 1024;
    private const int PublishFailureLogInterval = 100;
    private const int MaxPendingPublishCount = 1000;
    private const int EstimatedItemOverheadBytes = 256;
    private const int EstimatedEntryOverheadBytes = 48;
    private const int MaxEstimateDepth = 8;
    private static readonly Prometheus.Counter PublishWithoutUser = Prometheus.Metrics.CreateCounter(
        "sky_api_inventory_publish_without_user_total", "Inventory updates published without user id",
        new Prometheus.CounterConfiguration { LabelNames = new[] { "reason" } });

    private int pendingPublishes;
    private long pendingPublishBytes;
    private long publishFailureLogCounter;

    /// <summary>Budget for resolving the user id of a delayed publish, independent of the response timeouts.</summary>
    internal TimeSpan PublishUserIdTimeout { get; set; }

    /// <summary>Estimated bytes of delayed updates held at once; beyond it updates are published right away without user id.</summary>
    internal long MaxPendingPublishBytes { get; set; }

    internal int PendingPublishesForTests => Volatile.Read(ref pendingPublishes);
    internal long PendingPublishBytesForTests => Interlocked.Read(ref pendingPublishBytes);
    internal static Prometheus.Counter PublishWithoutUserForTests => PublishWithoutUser;

    /// <summary>Outcome of a delayed user id lookup, <see cref="FailureReason"/> is set when there is no user.</summary>
    private readonly record struct LateUserId(string? UserId, string? FailureReason);

    private enum UserIdState { Known, NotLoggedIn, Pending }

    /// <summary>What is known about the user of a publish: the id, a definitive "anonymous" or a lookup still to await.</summary>
    private sealed record UserIdResolution(UserIdState State, Func<Task<LateUserId>>? Late = null)
    {
        public static readonly UserIdResolution Known = new(UserIdState.Known);
        public static readonly UserIdResolution NotLoggedIn = new(UserIdState.NotLoggedIn);

        public static UserIdResolution For(string? userId, Func<Task<LateUserId>>? late)
        {
            if (!string.IsNullOrEmpty(userId))
                return Known;
            return late == null ? NotLoggedIn : new(UserIdState.Pending, late);
        }
    }

    private sealed record PublishTarget(string PlayerId, string? UserId, DateTime? ReceivedAt = null, UserIdResolution? Resolution = null);

    /// <summary>Settings of a request plus how its user is (or will be) known.</summary>
    private sealed record SettingsResolution(DescriptionSetting Settings, Task<AccountInfo> AccountInfo, string? BoundUserId,
        Func<Task<LateUserId>>? LateUserId);

    private void ProduceOrDefer(InventoryData inventoryData, List<Item> items, PublishTarget target)
    {
        var state = target.Resolution?.State ?? UserIdState.Known;
        if (state == UserIdState.Known)
        {
            ProduceNow(inventoryData, items, target, target.UserId);
            return;
        }
        if (state == UserIdState.NotLoggedIn)
        {
            PublishWithoutUser.WithLabels("not_logged_in").Inc();
            ProduceNow(inventoryData, items, target, null);
            return;
        }
        var message = BuildInventoryUpdate(inventoryData.ChestName, null, items, inventoryData.Position, inventoryData.HeldSlot, target.ReceivedAt, inventoryData.ProfileTab);
        var bytes = EstimateBytes(inventoryData.ChestName, items);
        if (!TryReserve(bytes))
        {
            PublishWithoutUser.WithLabels("over_cap").Inc();
            ProduceNow(inventoryData, items, target, null);
            return;
        }
        _ = ProduceWhenUserResolved(target.PlayerId, message, bytes, target.Resolution!.Late!);
    }

    private void ProduceNow(InventoryData inventoryData, List<Item> items, PublishTarget target, string? userId) =>
        ProduceInventory(inventoryData.ChestName, target.PlayerId, userId, items, inventoryData.Position, inventoryData.HeldSlot, target.ReceivedAt, inventoryData.ProfileTab);

    private bool TryReserve(long bytes)
    {
        if (Interlocked.Increment(ref pendingPublishes) > MaxPendingPublishCount)
        {
            Interlocked.Decrement(ref pendingPublishes);
            return false;
        }
        if (Interlocked.Add(ref pendingPublishBytes, bytes) > MaxPendingPublishBytes)
        {
            Interlocked.Add(ref pendingPublishBytes, -bytes);
            Interlocked.Decrement(ref pendingPublishes);
            return false;
        }
        return true;
    }

    private void Release(long bytes)
    {
        Interlocked.Add(ref pendingPublishBytes, -bytes);
        Interlocked.Decrement(ref pendingPublishes);
    }

    private static long EstimateBytes(string? chestName, List<Item> items)
    {
        long total = (chestName?.Length ?? 0) * 2L;
        foreach (var item in items)
            total += EstimateItemBytes(item);
        return total;
    }

    private static long EstimateItemBytes(Item? item)
    {
        if (item == null)
            return EstimatedItemOverheadBytes;
        return EstimatedItemOverheadBytes + EstimateValueBytes(item.ItemName, 0) + EstimateValueBytes(item.Description, 0)
            + EstimateValueBytes(item.ExtraAttributes, 0) + EstimatedEntryOverheadBytes * (item.Enchantments?.Count ?? 0);
    }

    /// <summary>Heap estimate of an attribute value: strings count UTF-16, arrays their elements, collections their entries.</summary>
    internal static long EstimateValueBytes(object? value, int depth)
    {
        if (depth > MaxEstimateDepth)
            return EstimatedEntryOverheadBytes;
        return value switch
        {
            null => 0,
            string text => 2L * text.Length + EstimatedEntryOverheadBytes,
            byte[] bytes => bytes.LongLength + EstimatedEntryOverheadBytes,
            int[] ints => 4L * ints.LongLength + EstimatedEntryOverheadBytes,
            long[] longs => 8L * longs.LongLength + EstimatedEntryOverheadBytes,
            System.Collections.IDictionary dictionary => EstimateDictionaryBytes(dictionary, depth),
            System.Collections.IEnumerable list => EstimateListBytes(list, depth),
            _ => EstimatedEntryOverheadBytes
        };
    }

    private static long EstimateDictionaryBytes(System.Collections.IDictionary dictionary, int depth)
    {
        long total = EstimatedEntryOverheadBytes;
        foreach (System.Collections.DictionaryEntry entry in dictionary)
            total += EstimatedEntryOverheadBytes + EstimateValueBytes(entry.Key, depth + 1) + EstimateValueBytes(entry.Value, depth + 1);
        return total;
    }

    private static long EstimateListBytes(System.Collections.IEnumerable list, int depth)
    {
        long total = EstimatedEntryOverheadBytes;
        foreach (var element in list)
            total += EstimatedEntryOverheadBytes + EstimateValueBytes(element, depth + 1);
        return total;
    }

    private async Task ProduceWhenUserResolved(string playerId, UpdateMessage message, long bytes, Func<Task<LateUserId>> lateUserId)
    {
        try
        {
            await Task.Yield(); // nothing of the delayed publish runs inline on the response path
            var resolved = await ResolveLate(lateUserId);
            if (resolved.UserId == null)
                OnPublishWithoutUser(resolved.FailureReason ?? "error");
            message.UserId = resolved.UserId;
            stateService.Produce(playerId, message);
            logger.LogInformation("produced delayed state update " + playerId + " " + message.Chest?.Name);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogError(e, "failed to publish delayed inventory");
        }
        finally
        {
            Release(bytes);
        }
    }

    private async Task<LateUserId> ResolveLate(Func<Task<LateUserId>> lateUserId)
    {
        try
        {
            return await lateUserId();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogDebug(e, "Delayed user id lookup failed");
            return new LateUserId(null, "error");
        }
    }

    private void OnPublishWithoutUser(string reason)
    {
        PublishWithoutUser.WithLabels(reason).Inc();
        var count = Interlocked.Increment(ref publishFailureLogCounter);
        if (count % PublishFailureLogInterval == 1)
            logger.LogWarning("Inventory published without user id after waiting {Budget}ms ({Reason}, {Count} so far)",
                PublishUserIdTimeout.TotalMilliseconds, reason, count);
    }

    /// <summary>
    /// Reuses the entry the response path or an earlier request cached, otherwise joins the lookup that is
    /// still in flight (the response path only stopped waiting for it) instead of starting another.
    /// A lookup that faulted on the response path gets exactly one attempt here.
    /// </summary>
    private async Task<LateUserId> ResolveUserIdLater(string cacheKey)
    {
        if (TryGetCachedEntry(cacheKey, out var cached))
            return ToLateUserId(cached);
        var result = await TryLoadSettings(cacheKey, null, PublishUserIdTimeout);
        return result.Outcome == SettingsLoadOutcome.TimedOut ? new LateUserId(null, "timeout") : ToLateUserId(result.Entry);
    }

    private bool TryGetCachedEntry(string cacheKey, out SettingsCacheEntry? entry) =>
        settingsCache.TryGetValue(cacheKey, out entry) || instanceCache.TryGetValue(cacheKey, out entry);

    private static LateUserId ToLateUserId(SettingsCacheEntry? entry)
    {
        if (entry == null)
            return new LateUserId(null, "error");
        return string.IsNullOrEmpty(entry.UserId) ? new LateUserId(null, "not_logged_in") : new LateUserId(entry.UserId, null);
    }
}
