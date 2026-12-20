#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using MinionProduction = Coflnet.Sky.Core.MinionProduction;
using Coflnet.Sky.Core.Services;
using Coflnet.Sky.Sniper.Client.Api;

namespace Coflnet.Sky.Api.Services;

/// <summary>Neither a fresh read nor a snapshot young enough to serve exists.</summary>
public class MinionMarketUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The prices, item experience and compaction steps the minion calculations run on, read from the bazaar, the sniper and the item
/// service. The snapshot is shared for <see cref="CacheFor"/> by all callers (single flight). When a read fails the last good
/// snapshot keeps being served for up to <see cref="MaxStale"/>, the failure is remembered for <see cref="FailureCache"/> (no read per
/// request against a failing dependency), and waiting for a read in flight is bounded by <see cref="WaitTimeout"/> and the caller's token.
/// </summary>
public class MinionMarketService
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MaxStale = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan FailureCache = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<IEnumerable<MinionService.Minion>> minions;
    private readonly IHttpClientFactory clients;
    private readonly ISniperApi sniper;
    private readonly IHypixelItemStore items;
    private readonly MinionCompactionService compaction;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim loading = new(1, 1);
    private State state = new(null, DateTimeOffset.MinValue, null);
    private readonly TimeSpan waitTimeout;

    /// <summary>Creates a new instance of <see cref="MinionMarketService"/></summary>
    public MinionMarketService(MinionService minions, IHttpClientFactory clients, ISniperApi sniper, IHypixelItemStore items,
        MinionCompactionService compaction, TimeProvider time)
        : this(() => minions.MinionData.Values, clients, sniper, items, compaction, time, null)
    {
    }

    internal MinionMarketService(Func<IEnumerable<MinionService.Minion>> minions, IHttpClientFactory clients, ISniperApi sniper, IHypixelItemStore items,
        MinionCompactionService compaction, TimeProvider time, TimeSpan? waitTimeout)
    {
        this.waitTimeout = waitTimeout ?? WaitTimeout;
        this.minions = minions;
        this.clients = clients;
        this.sniper = sniper;
        this.items = items;
        this.compaction = compaction;
        this.time = time;
    }

    /// <summary>The market and the evaluator built on it. Throws <see cref="MinionMarketUnavailableException"/> when there is nothing to serve.</summary>
    public async Task<(MinionMarket Market, MinionSetupEvaluator Evaluator, DateTime ReadAt)> Get(CancellationToken ct = default)
    {
        if (Fresh() is { } fresh)
            return Served(fresh);
        if (time.GetUtcNow() < Current.FailedUntil)
            return Stale(Current.Failure);
        if (!await loading.WaitAsync(waitTimeout, ct))
            return Stale(null);
        try
        {
            return await Refresh(ct);
        }
        finally
        {
            loading.Release();
        }
    }

    private async Task<(MinionMarket, MinionSetupEvaluator, DateTime)> Refresh(CancellationToken ct)
    {
        if (Fresh() is { } fresh)
            return Served(fresh);
        if (time.GetUtcNow() < Current.FailedUntil)
            return Stale(Current.Failure);
        try
        {
            var market = await Load();
            var loaded = new Snapshot(market, new MinionSetupEvaluator(minions(), market), time.GetUtcNow());
            Volatile.Write(ref state, new State(loaded, DateTimeOffset.MinValue, null));
            return Served(loaded);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Volatile.Write(ref state, Current with { FailedUntil = time.GetUtcNow() + FailureCache, Failure = e });
            return Stale(e);
        }
    }

    /// <summary>The state as one immutable value: snapshot, failure and its end are always read together.</summary>
    private State Current => Volatile.Read(ref state);

    private Snapshot? Fresh() => Current.Snapshot is { } s && time.GetUtcNow() - s.ReadAt < CacheFor ? s : null;

    private static (MinionMarket, MinionSetupEvaluator, DateTime) Served(Snapshot s) => (s.Market, s.Evaluator, s.ReadAt.UtcDateTime);

    /// <summary>The last good snapshot while it is at most <see cref="MaxStale"/> old.</summary>
    private (MinionMarket, MinionSetupEvaluator, DateTime) Stale(Exception? cause)
    {
        if (Current.Snapshot is { } s && time.GetUtcNow() - s.ReadAt <= MaxStale)
            return Served(s);
        throw new MinionMarketUnavailableException("minion prices are unavailable", cause);
    }

    private async Task<MinionMarket> Load()
    {
        using var bazaar = clients.CreateClient("BazaarOrders");
        var sniped = sniper.ApiSniperPricesCleanGetAsync();
        var itemList = items.GetItemsAsync();
        var quotes = await bazaar.GetFromJsonAsync<List<BazaarQuote>>("api/Bazaar/prices/live");
        if (quotes is not { Count: > 0 })
            throw new InvalidOperationException("the Bazaar live price snapshot is empty");
        var prices = new Dictionary<string, MinionItemPrice>();
        foreach (var entry in quotes)
            prices[entry.ProductId] = new MinionItemPrice(entry.BuyPrice, entry.SellPrice);
        // Sniper also carries historical Bazaar values. A missing book is never a live offer.
        foreach (var (tag, value) in await sniped)
            if (tag is "EVERBURNING_FLAME" or "FLINT_SHOVEL" or "ENCHANTED_SHEARS" or "KRAMPUS_HELMET"
                or "SUPER_JACOB_SYSTEM" or "HUNTER_KNIFE" or "BAT_PERSON_HELMET" or "CHARCOAL" or "COAL_BLOCK")
                prices.TryAdd(tag, new MinionItemPrice(value, value));
        var productTags = minions().SelectMany(m => m.Products).Select(p => p.Tag).OfType<string>()
            .Concat(MinionProduction.ExtraOutputs).ToHashSet(StringComparer.Ordinal);
        var catalog = await itemList;
        foreach (var (tag, item) in catalog)
        {
            if (item.NpcSellPrice <= 0)
                continue;
            if (prices.TryGetValue(tag, out var price))
                prices[tag] = price with { NpcSell = item.NpcSellPrice };
            else if (productTags.Contains(tag) || IsCompactionCandidate(tag))
                prices[tag] = new MinionItemPrice(0, 0, item.NpcSellPrice);
        }
        var steps = await compaction.GetAsync(productTags, prices.Keys.Where(IsCompactionCandidate));
        return new MinionMarket(prices, ExperienceOf(catalog), steps);
    }

    // Only include known Super Compactor outputs. A single-ingredient craft alone is insufficient.
    internal static bool IsCompactionCandidate(string tag) => tag.StartsWith("ENCHANTED_", StringComparison.Ordinal)
        || tag is "CONDENSED_WATER_LILY" or "COMPACTED_WILD_ROSE" or "COMPACTED_MOONFLOWER" or "COMPACTED_SUNFLOWER"
            or "CONCENTRATED_STONE" or "VERY_CRUDE_GABAGOOL" or "SOULFLOW" or "ABSOLUTE_ENDER_PEARL"
            or "SUPER_EGG" or "OMEGA_EGG" or "WHIPPED_MAGMA_CREAM" or "BOX_OF_SEEDS" or "POLISHED_PUMPKIN"
            or "MUTANT_NETHER_STALK" or "HEMOGLASS";

    private static Dictionary<string, double> ExperienceOf(Dictionary<string, Item> itemList)
    {
        var experience = new Dictionary<string, double>();
        foreach (var (tag, item) in itemList)
        {
            var perItem = item.Experience?.Values
                .Where(byAction => byAction.ContainsKey("MINION_STORAGE"))
                .Sum(byAction => byAction["MINION_STORAGE"]) ?? 0;
            if (perItem > 0)
                experience[tag] = perItem;
        }
        return experience;
    }

    private record State(Snapshot? Snapshot, DateTimeOffset FailedUntil, Exception? Failure);

    private record Snapshot(MinionMarket Market, MinionSetupEvaluator Evaluator, DateTimeOffset ReadAt);

    private record BazaarQuote(string ProductId, double BuyPrice, double SellPrice);
}
