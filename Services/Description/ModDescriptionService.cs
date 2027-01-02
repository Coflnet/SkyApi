using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Description;
using Coflnet.Sky.Api.Services.Tasks.Setups;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Items.Client.Api;
using fNbt.Tags;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SkyApi.Services.Description;
using StackExchange.Redis;
using static Coflnet.Sky.Core.Services.ExoticColorService;

namespace Coflnet.Sky.Api.Services;

/// <summary>
/// Service for generating mod-enhanced item descriptions for Skyblock items,
/// including auction data, bazaar prices, enchantments, modifiers, and crafting costs.
/// </summary>
public partial class ModDescriptionService : IDisposable
{
    /// <summary>Matches a pet's level in its display name, e.g. "Lvl 100".</summary>
    [GeneratedRegex(@"Lvl (\d+)")]
    private static partial Regex PetLevel { get; }

    /// <summary>Strips color codes and the SELL/BUY/Essence markers from a bazaar essence chest name.</summary>
    [GeneratedRegex("§[0-9a-fklmnor]|SELL |BUY | Essence")]
    private static partial Regex EssenceNameCleanup { get; }

    /// <summary>Strips color codes and the SELL/BUY/Shard markers from a bazaar shard chest name.</summary>
    [GeneratedRegex("§[0-9a-fklmnor]|SELL |BUY | Shard")]
    private static partial Regex ShardNameCleanup { get; }

    /// <summary>Matches a field name in the custom format, e.g. "{MEDIAN}".</summary>
    [GeneratedRegex("{([a-zA-Z_]+)}")]
    private static partial Regex FormatPlaceholder { get; }

    /// <summary>Matches the label and all color codes of a rendered field. The yellow finder names of FinderEstimates are part of the value.</summary>
    [GeneratedRegex(@"^(§[7a])?[^:§\n]*: |§.")]
    private static partial Regex LabelAndColors { get; }

    /// <summary>
    /// Activity source used for modification pipeline spans.
    /// </summary>
    public const string ActivitySourceName = "Coflnet.Sky.Api.ModDescription";
    private static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    /// <summary>
    /// Gets a value indicating whether the service is running in development mode.
    /// </summary>
    public static bool IsDevMode { get; internal set; } = System.Net.Dns.GetHostName().Contains("ekwav");
    private readonly ICraftsApi craftsApi;
    private readonly ISniperClient sniperClient;
    private readonly AhListChecker ahListChecker;
    /// <summary>
    /// The settings service used to retrieve user configuration for mod descriptions.
    /// </summary>
    public readonly SettingsService settingsService;
    private readonly IdConverter idConverter;
    private readonly IServiceScopeFactory scopeFactory;
    private readonly BazaarApi bazaarApi;
    private readonly PlayerName.PlayerNameService playerNameService;
    /// <summary>
    /// The logger instance for this service.
    /// </summary>
    public ILogger<ModDescriptionService> logger;
    private readonly IConfiguration config;
    private readonly IStateUpdateService stateService;
    private readonly ItemSkinHandler itemSkinHandler;
    private readonly IKatApi katApi;
    private readonly List<(Regex ChestName, ICustomModifier Modifier)> customModifiers = [];
    private readonly DeserializedCache deserializedCache = new();
    private readonly PropertyMapper mapper = new();
    private readonly Core.Services.HypixelItemService itemService;
    private readonly FlipTracker.Client.Api.ITrackerApi trackerApi;
    private readonly IItemsApi itemsApi;
    private readonly Core.Services.ExoticColorService exoticColorService;
    private readonly Mod.GoalService? goalService;
    private readonly IInstanceSettingsClient? instanceSettings;
    private static readonly TimeSpan InstanceSettingsTtl = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NoSettingsTtl = TimeSpan.FromSeconds(15);
    // backoff so an outage of the instance settings service doesn't make every request wait for the lookup
    private static readonly TimeSpan InstanceFailureTtl = TimeSpan.FromSeconds(5);
    private readonly TimeSpan settingsTimeout;
    private static readonly Prometheus.Counter SettingsLookupFailures = Prometheus.Metrics.CreateCounter(
        "sky_api_description_settings_lookup_failures_total", "Settings lookups that faulted after a retry or timed out, the update is published without user id",
        new Prometheus.CounterConfiguration { LabelNames = new[] { "stage" } });
    private const int SettingsFailureLogInterval = 100;
    private long settingsFailureLogCounter;
    private readonly TimeSpan accountInfoTimeout;
    private readonly TimeSpan sniperTimeout;
    private static volatile ImmutableHashSet<string> automaticBazaarShardTags = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the deserialized cache containing bazaar items, item prices, and crafts.
    /// </summary>
    public DeserializedCache DeserializedCache => deserializedCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="ModDescriptionService"/> class.
    /// </summary>
    /// <param name="craftsApi"></param>
    /// <param name="settingsService"></param>
    /// <param name="idConverter"></param>
    /// <param name="scopeFactory"></param>
    /// <param name="bazaarApi"></param>
    /// <param name="playerNameService"></param>
    /// <param name="logger"></param>
    /// <param name="config"></param>
    /// <param name="stateService"></param>
    /// <param name="sniperClient"></param>
    /// <param name="itemSkinHandler"></param>
    /// <param name="ahListChecker"></param>
    /// <param name="katApi"></param>
    /// <param name="itemService"></param>
    /// <param name="trackerApi"></param>
    /// <param name="itemsApi"></param>
    /// <param name="exoticColorService"></param>
    /// <param name="eventsRedis">Shared events Redis used to match lowball recommendations to purchases.</param>
    public ModDescriptionService(ICraftsApi craftsApi,
                                 SettingsService settingsService,
                                 IdConverter idConverter,
                                 IServiceScopeFactory scopeFactory,
                                 BazaarApi bazaarApi,
                                 PlayerName.PlayerNameService playerNameService,
                                 ILogger<ModDescriptionService> logger,
                                 IConfiguration config,
                                 IStateUpdateService stateService,
                                 ISniperClient sniperClient,
                                 ItemSkinHandler itemSkinHandler,
                                 AhListChecker ahListChecker,
                                 IKatApi katApi,
                                 Core.Services.HypixelItemService itemService,
                                 FlipTracker.Client.Api.ITrackerApi trackerApi,
                                 IItemsApi itemsApi,
                                 Core.Services.ExoticColorService exoticColorService,
                                 Mod.GoalService? goalService = null,
                                 IInstanceSettingsClient? instanceSettings = null,
                                 [FromKeyedServices("bazaar")] IConnectionMultiplexer eventsRedis = null)
    {
        this.craftsApi = craftsApi;
        this.settingsService = settingsService;
        this.idConverter = idConverter;
        this.scopeFactory = scopeFactory;
        this.bazaarApi = bazaarApi;
        this.playerNameService = playerNameService;
        this.logger = logger;
        this.config = config;
        this.stateService = stateService;
        this.sniperClient = sniperClient;
        RegisterModifiers(eventsRedis);
        this.itemSkinHandler = itemSkinHandler;
        this.ahListChecker = ahListChecker;
        this.katApi = katApi;
        this.itemService = itemService;
        this.trackerApi = trackerApi;
        this.itemsApi = itemsApi;
        this.exoticColorService = exoticColorService;
        this.goalService = goalService;
        this.instanceSettings = instanceSettings;
        settingsTimeout = GetTimeout(config, "DESCRIPTION_SETTINGS_TIMEOUT_MS", 750);
        accountInfoTimeout = GetTimeout(config, "DESCRIPTION_ACCOUNT_TIMEOUT_MS", 250);
        sniperTimeout = GetTimeout(config, "DESCRIPTION_SNIPER_TIMEOUT_MS", 1000);
        PublishUserIdTimeout = GetTimeout(config, "DESCRIPTION_PUBLISH_USER_TIMEOUT_MS", 5000);
        MaxPendingPublishBytes = long.TryParse(config?["DESCRIPTION_PUBLISH_MAX_PENDING_BYTES"], out var maxBytes) && maxBytes > 0
            ? maxBytes : DefaultMaxPendingPublishBytes;
    }

    private static TimeSpan GetTimeout(IConfiguration config, string key, int defaultMilliseconds) =>
        TimeSpan.FromMilliseconds(int.TryParse(config?[key], out var value) ? Math.Max(1, value) : defaultMilliseconds);

    /// <summary>AI values are requested for the lore fields and modifiers that price with them.</summary>
    internal static bool NeedsAiValues(DescriptionSetting settings, IEnumerable<ICustomModifier> modifiers)
    {
        return UsesField(settings, DescriptionField.AiEstimate)
            || UsesField(settings, DescriptionField.EstimatedAhFee)
            || modifiers.Any(m => m is ListPriceRecommend or TradeInfoDisplay);
    }

    /// <summary>If the field is part of the layout or a placeholder in the custom format.</summary>
    internal static bool UsesField(DescriptionSetting settings, DescriptionField field)
    {
        return settings.Fields.Any(line => line.Contains(field))
            || settings.CustomFormat is { Length: <= 300 } format && format.Contains($"{{{field}}}", StringComparison.OrdinalIgnoreCase);
    }

    private void Register(Regex chestName, ICustomModifier modifier) => customModifiers.Add((chestName, modifier));

    private void RegisterModifiers(IConnectionMultiplexer eventsRedis)
    {
        Register(ChestNamePatterns.TradeWindow, new TradeInfoDisplay(eventsRedis));
        Register(ChestNamePatterns.CreateBin, new ListPriceRecommend());
        Register(ChestNamePatterns.CreateAuction, new AuctionNoteText());
        Register(ChestNamePatterns.ManageAuctions, new AuctionValueSummary());
        Register(ChestNamePatterns.AuctionBrowser, new FlipOnNextPage());
        Register(ChestNamePatterns.AuctionListingTimes, new StartedAgoToEndsIn());
        Register(ChestNamePatterns.CommunityOrBitsShop, new BitsCoinValue());
        Register(ChestNamePatterns.BingoShop, new BingoShopDisplay());
        Register(ChestNamePatterns.CommunityShop, new SkyblockGemsValue());
        Register(ChestNamePatterns.PreviousFireSales, new GenericCurrencyDisplay("SkyBlock Gems", "Gem"));
        Register(ChestNamePatterns.GemBundles, new GenericCurrencyDisplay("Gems", "Gem"));
        Register(ChestNamePatterns.SkyMart, new GenericCurrencyDisplay("Copper", "Copper"));
        Register(ChestNamePatterns.PlayerAuctions, new PlayerPageFlipHighlight());
        Register(ChestNamePatterns.AuctionHighlight, new AuctionHouseHighlighting());
        Register(ChestNamePatterns.PetRound, new DarkAuctionPetAdjust());
        Register(ChestNamePatterns.BazaarOrders, new BazaarOrderAdjust(bazaarApi));
        Register(ChestNamePatterns.BazaarPrefix, new BazaarInfo());
        Register(ChestNamePatterns.ArrowAnywhere, new BazaarPriceUpdater());
        Register(ChestNamePatterns.InstantBuyArrow, new InstantBuyMaxAmount());
        Register(ChestNamePatterns.TheForge, new ForgeExtenssion());
        Register(ChestNamePatterns.FishFamily, new FishFamilyCalculator());
        Register(ChestNamePatterns.Crafting, new InventoryInfo());
        Register(ChestNamePatterns.DungeonChest, new DungeonChestInfo());
        Register(ChestNamePatterns.PaidChest, new KuudraChestInfo());
        Register(ChestNamePatterns.OrderOptions, new BazaarFlipSuggest());
        Register(ChestNamePatterns.BoosterCookie, new BoosterCookieValueInfo());
        // all matching modifiers run (GetMatchingModifiers returns every match in registration order),
        // so the catch-all goal guide sits last and works on top of the screen specific ones.
        Register(ChestNamePatterns.AnyChest, new GoalGuideModifier());
    }

    /// <summary>
    /// Gets the custom modifiers whose chest-name pattern matches the given chest name,
    /// in registration order. Falls back to "Crafting" when the chest name is unknown, matching
    /// the empty inventory/crafting table state.
    /// </summary>
    /// <param name="chestName">The chest name to match, or null.</param>
    /// <returns>The matching (chest name pattern, modifier) pairs, in registration order.</returns>
    internal (Regex ChestName, ICustomModifier Modifier)[] GetMatchingModifiers(string chestName) =>
        customModifiers.Where(m => m.ChestName.IsMatch(chestName ?? "Crafting")).ToArray();

    private readonly MemoryCache settingsCache = new(new MemoryCacheOptions { SizeLimit = 1000 });
    // signed-out entries live apart so they can't evict signed-in entries (which hold subscriptions)
    private readonly MemoryCache instanceCache = new(new MemoryCacheOptions { SizeLimit = 5000 });
    private readonly ConcurrentDictionary<string, Lazy<Task<SettingsCacheEntry>>> settingsLoads = new();
    private int disposed;
    internal static TimeSpan NoSettingsTtlForTests => NoSettingsTtl;
    internal static TimeSpan InstanceSettingsTtlForTests => InstanceSettingsTtl;
    internal static TimeSpan InstanceFailureTtlForTests => InstanceFailureTtl;
    internal int SignedInCacheCountForTests => settingsCache.Count;
    internal int InstanceCacheCountForTests => instanceCache.Count;

    // the (conId, "userId") binding is what SkyModCommands writes on login/logout
    internal Func<string, Task<SelfUpdatingValue<string>>> UserBindingFactory { get; set; } =
        conId => SelfUpdatingValue<string>.Create(conId, "userId", () => null);

    private sealed class SettingsCacheEntry(SelfUpdatingValue<DescriptionSetting> settings, Task<SelfUpdatingValue<AccountInfo>> accountInfo,
        IDisposable userBinding = null) : IDisposable
    {
        private int disposed;
        public SelfUpdatingValue<DescriptionSetting> Settings { get; } = settings;
        public Task<SelfUpdatingValue<AccountInfo>> AccountInfo { get; } = accountInfo;
        /// <summary>The user id of the binding the entry was loaded for, null for signed-out entries.</summary>
        public string? UserId { get; init; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            userBinding?.Dispose();
            Settings.Dispose();
            _ = AccountInfo.ContinueWith(static task => task.Result.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Updates the bazaar price for an item
    /// </summary>
    /// <param name="itemTag">The item tag</param>
    /// <param name="buyPrice">The new buy price</param>
    /// <param name="sellPrice">The new sell price</param>
    public void UpdateBazaarPrice(string itemTag, double? sellPrice, double? buyPrice)
    {
        if (string.IsNullOrEmpty(itemTag)) return;

        if (deserializedCache.BazaarItems.TryGetValue(itemTag, out var existing))
        {
            bool changed = false;
            var newPrice = new ItemPrice
            {
                BuyPrice = existing.BuyPrice,
                SellPrice = existing.SellPrice
            };

            if (buyPrice.HasValue && Math.Abs(existing.BuyPrice - buyPrice.Value) > 0.01)
            {
                logger.LogInformation("Updating bazaar buy price for {itemTag}: {old} -> {new}", itemTag, existing.BuyPrice, buyPrice.Value);
                newPrice.BuyPrice = buyPrice.Value;
                changed = true;
            }

            if (sellPrice.HasValue && Math.Abs(existing.SellPrice - sellPrice.Value) > 0.01)
            {
                logger.LogInformation("Updating bazaar sell price for {itemTag}: {old} -> {new}", itemTag, existing.SellPrice, sellPrice.Value);
                newPrice.SellPrice = sellPrice.Value;
                changed = true;
            }

            if (changed)
            {
                deserializedCache.BazaarItems = deserializedCache.BazaarItems.SetItem(itemTag, newPrice);
            }
        }
        else
        {
            var newPrice = new ItemPrice
            {
                BuyPrice = buyPrice ?? 0,
                SellPrice = sellPrice ?? 0
            };
            deserializedCache.BazaarItems = deserializedCache.BazaarItems.SetItem(itemTag, newPrice);
        }
    }

    /// <summary>
    /// Produces a list of <see cref="Item"/> objects from inventory data, enriched with auction highlights and descriptions.
    /// </summary>
    /// <param name="inventoryData">The raw inventory data containing the NBT and chest name.</param>
    /// <param name="playerId">The UUID of the player viewing the inventory.</param>
    /// <param name="userId">The Coflnet user ID associated with the player.</param>
    /// <param name="auctionRepresent">Already parsed descriptions whose canonical item IDs should be forwarded.</param>
    /// <returns>A list of processed <see cref="Item"/> objects with descriptions applied.</returns>
    public List<Item> ProduceInventory(InventoryData inventoryData, string playerId, string userId, List<(SaveAuction auction, string[] desc)> auctionRepresent = null)
        => PublishInventory(inventoryData, InventoryToItems(inventoryData, auctionRepresent), new PublishTarget(playerId, userId));

    private List<Item> PublishInventory(InventoryData inventoryData, List<Item> items, PublishTarget target)
    {
        var playerId = target.PlayerId;
        try
        {
            ahListChecker.CheckItems(items, playerId);
            // anonymous player only ineresting if ah contains seller
            if (playerId == null && !items.Any(i => i?.Description?.Contains("Seller") ?? false))
                return items;
            ProduceOrDefer(inventoryData, items, target);
            return items;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            logger.LogError(e, "failed to parse inventory");
            foreach (var item in items)
            {
                try
                {
                    MessagePack.MessagePackSerializer.Serialize(item);
                }
                catch (Exception)
                {
                    Console.WriteLine(JsonConvert.SerializeObject(item, Formatting.Indented));
                }
            }
            throw;
        }

    }

    /// <summary>
    /// Produce an inventory update for the given player
    /// </summary>
    /// <param name="chestName"></param>
    /// <param name="playerId"></param>
    /// <param name="userId"></param>
    /// <param name="items"></param>
    /// <param name="position"></param>
    /// <param name="heldSlot">index into <paramref name="items"/> of the held item, null when unknown</param>
    /// <param name="receivedAt">when the upload arrived, keeps updates ordered; defaults to now</param>
    /// <param name="profileTab">Optional profile line captured with a Bazaar orders or storage view.</param>
    public void ProduceInventory(string chestName, string playerId, string userId, List<Item> items, BlockPos position = null, int? heldSlot = null, DateTime? receivedAt = null, string? profileTab = null)
    {
        stateService.Produce(playerId, BuildInventoryUpdate(chestName, userId, items, position, heldSlot, receivedAt, profileTab));
        logger.LogInformation("produced state update " + playerId + " " + chestName);
    }

    private static bool CarriesProfileTab(string? title)
        => title is "Your Bazaar Orders" or "Co-op Bazaar Orders" or "Chest" or "Large Chest" or "Chest Storage" or "Medium Shelves"
            || (title != null && (title.StartsWith("Ender Chest", StringComparison.Ordinal) || title.Contains("Backpack (Slot")
                || title.Contains("Chest+") || title.Contains("Huntaxe") || title.StartsWith("Hunting Toolkit", StringComparison.Ordinal)));

    private static UpdateMessage BuildInventoryUpdate(string chestName, string? userId, List<Item> items, BlockPos position, int? heldSlot, DateTime? receivedAt, string? profileTab)
    {
        var uploadTime = receivedAt ?? DateTime.UtcNow;
        return new()
        {
            Kind = UpdateMessage.UpdateKind.INVENTORY,
            Tab = CarriesProfileTab(chestName) && profileTab is { Length: <= 96 }
                && profileTab.StartsWith("Profile: ", StringComparison.Ordinal) ? [profileTab] : null,
            Chest = new ChestView
            {
                Name = chestName,
                Items = items,
                Position = position,
                OpenedAt = uploadTime,
                HeldSlot = heldSlot
            },
            UserId = userId,
            ReceivedAt = uploadTime
        };
    }

    internal List<Item> InventoryToItems(InventoryData modDescription, List<(SaveAuction auction, string[] desc)> auctionRepresent = null)
    {
        NbtList items = null;
        if (auctionRepresent == null)
            (auctionRepresent, items) = ParseInventory(modDescription, keepItemTags: true);
        items ??= ReadItemTags(modDescription.FullInventoryNbt, new NbtReadBudget());
        return InventoryItems(items, auctionRepresent);
    }

    private List<Item> InventoryItems(NbtList items, List<(SaveAuction auction, string[] desc)> auctionRepresent)
    {
        var failures = new NbtItemFailures();
        var petInfo = new ParsedPetInfoAllowance();
        var result = new List<Item>(items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            Item item = null;
            try
            {
                var compound = (NbtCompound)items[index];
                if (compound.Count != 0)
                {
                    // GetRemainingAttributes removes the ID from the compound.
                    var nbtTag = NBT.ItemID(compound);
                    var parsedTag = auctionRepresent[index].auction?.Tag;
                    var tag = parsedTag?.StartsWith("SHARD_") == true || (nbtTag == null && parsedTag?.StartsWith("ENCHANTMENT_LOOTING_NEW_") == true)
                        ? parsedTag : nbtTag;
                    item = InventoryItemFromNbt(compound, tag, petInfo);
                    itemSkinHandler.StoreIfNeeded(tag, compound, nbtTag);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                failures.Add(e, index, items[index]);
            }
            result.Add(item ?? new Item());
        }
        failures.Log(logger, "item", items.Count);
        return result;
    }

    private Item InventoryItemFromNbt(NbtCompound compound, string tag, ParsedPetInfoAllowance petInfo)
    {
        List<string> lore = null;
        var item = new Item()
        { // order of parsing is important
            Enchantments = NBT.GetEnchants(compound),
            Tag = tag,
            ItemName = NBT.GetName(compound),
            Description = string.Join('\n', lore = NBT.GetLore(compound).ToList()),
            Color = NBT.GetColor(compound),
            Count = (byte)NBT.Count(compound),
            ExtraAttributes = GetRemainingAttributes(compound, petInfo)
        };
        if (!item.ExtraAttributes?.TryGetValue("tier", out _) ?? false)
        {
            foreach (var line in Enumerable.Reverse(lore))
            {
                if (NBT.TryFindTierInString(line, out Tier tier))
                    item.ExtraAttributes["tier"] = tier;
            }
        }
        return item;
    }

    /// <summary>
    /// Total petInfo characters parsed per <see cref="InventoryToItems"/> call. Parsed json stays in the items for the whole
    /// request (about 60 bytes per value). The largest real petInfo is 352 characters, so a full 90 slot view uses about 32,000.
    /// </summary>
    internal const int MaxParsedPetInfoCharsPerCall = 131_072;

    /// <summary>Remaining parsed petInfo characters of one <see cref="InventoryToItems"/> call.</summary>
    internal sealed class ParsedPetInfoAllowance
    {
        private int remaining = MaxParsedPetInfoCharsPerCall;

        /// <summary>True and charges the length if it still fits, false otherwise.</summary>
        public bool TryCharge(int length)
        {
            if (length > remaining)
                return false;
            remaining -= length;
            return true;
        }
    }

    private const int MaxChestNameTagLength = 200;
    private const int MaxLoggedChestNbtLength = 50_000;

    private static Dictionary<string, object> GetRemainingAttributes(NbtCompound compound, ParsedPetInfoAllowance petInfo)
    {
        var extraAttributes = NbtData.AsDictonary(NBT.GetReducedExtra(compound));
        // parsed json is kept for the whole request as one token per value, long ones stay raw
        if (extraAttributes != null && extraAttributes.TryGetValue("petInfo", out var pet) && pet is string { Length: <= NBT.MaxParsedPetInfoLength } petString && petInfo.TryCharge(petString.Length))
        {
            var info = JsonConvert.DeserializeObject<Dictionary<string, object>>(petString);
            if (info.TryGetValue("extraData", out var extra) && extra is Newtonsoft.Json.Linq.JObject jobj)
            {
                info["extraData"] = jobj.ToObject<Dictionary<string, object>>();
            }
            extraAttributes["petInfo"] = info;
        }

        return extraAttributes;
    }

#nullable enable
    /// <summary>
    /// Get modifications for given inventory
    /// </summary>
    /// <param name="inventory"></param>
    /// <param name="mcName"></param>
    /// <param name="sessionId"></param>
    /// <returns></returns>
    public async Task<IEnumerable<IEnumerable<DescModification>>> GetModifications(InventoryDataWithSettings inventory, string mcName, string sessionId)
    {
        if (!IsValidLoreLayout(inventory.Settings?.Fields))
            throw new CoflnetException("invalid_lore_layout", $"Lore layouts support up to {MaxLoreFields} lines and {MaxLoreFields} fields in total, with an array of fields for each line");
        using var activity = ActivitySource.StartActivity("description.modifications", ActivityKind.Internal);
        activity?.SetTag("description.chest_name", inventory.ChestName?.Truncate(MaxChestNameTagLength));
        if (mcName == "23jxhnny")
        {
            logger.LogInformation("23jxhnny content: " + JsonConvert.SerializeObject(inventory));
        }
        var (auctionRepresent, itemTags) = ParseInventory(inventory, keepItemTags: inventory.ChestName != "Game Menu");
        activity?.SetTag("description.item_count", auctionRepresent.Count);
        var hasSkyblockMenu = auctionRepresent.Any(a => a.auction?.Tag == "SKYBLOCK_MENU");
        if (inventory.ChestName == "Game Menu" || !hasSkyblockMenu)
        {
            logger.LogInformation("Skipping game menu " + hasSkyblockMenu);
            // Return an enumerable with the same number of empty modification-lists as auctions
            return Enumerable.Range(0, auctionRepresent.Count).Select(_ => new List<DescModification>());
        }

        var result = new List<List<DescModification>>();
        try
        {
            // compute descriptions and return everything computed on error
            await ComputeDescriptions(inventory, mcName, sessionId, auctionRepresent, itemTags, result);
            if (inventory.Settings?.HighlightInfo is { SlotId: >= 0 } highlight &&
                highlight.SlotId < auctionRepresent.Count && highlight.SlotId < result.Count &&
                inventory.ChestName != null && highlight.Chestname == inventory.ChestName &&
                (highlight.Position == null || highlight.Position.Equals(inventory.Position)))
            {
                // Empty slots can share a modification list. Only change the selected slot.
                result[highlight.SlotId] = [.. result[highlight.SlotId], new(DescModification.ModType.HIGHLIGHT, 0, highlight.HexColor)];
            }
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            logger.LogError(e, "failed to compute descriptions");
        }
        ApplyCustomSettings(inventory, result);
        return result;
    }

    private const int MaxLoreFields = 64;

    private static bool IsValidLoreLayout(List<List<DescriptionField>>? fields) =>
        fields == null || (fields.Count <= MaxLoreFields &&
            fields.Sum(line => line?.Count ?? MaxLoreFields + 1L) <= MaxLoreFields);

    private static DescriptionSetting TrimLoreLayout(DescriptionSetting settings)
    {
        var fields = settings.Fields;
        if (IsValidLoreLayout(fields))
            return settings;

        var remaining = MaxLoreFields;
        var trimmed = new List<List<DescriptionField>>();
        foreach (var line in fields.Take(MaxLoreFields))
        {
            var kept = line?.Take(remaining).ToList() ?? [];
            remaining -= kept.Count;
            trimmed.Add(kept);
        }
        // SkyApi never saves these settings. Replace the list so concurrent readers see a complete layout.
        settings.Fields = trimmed;
        return settings;
    }

    private static void ApplyCustomSettings(InventoryDataWithSettings inventory, List<List<DescModification>> result)
    {
        if (inventory.Settings?.DisableHighlighting ?? false)
        {
            foreach (var item in result)
            {
                item.RemoveAll(m => m.Type == DescModification.ModType.HIGHLIGHT);
            }
        }
        // A replacement is one Minecraft formatting character, so the generated text cannot grow.
        if (inventory.Settings?.ReplaceAquaWith is { Length: 1 }
        || inventory.Settings?.ReplaceGoldWith is { Length: 1 }
        || inventory.Settings?.ReplaceWhiteWith is { Length: 1 }
        || inventory.Settings?.ReplaceYellowWith is { Length: 1 }
        || inventory.Settings?.ReplaceGrayWith is { Length: 1 })
        {
            var startTime = DateTime.Now;
            foreach (var item in result)
            {
                foreach (var mod in item)
                {
                    if (inventory.Settings?.ReplaceAquaWith is { Length: 1 })
                        mod.Value = mod.Value.Replace(McColorCodes.AQUA, "§" + inventory.Settings.ReplaceAquaWith);
                    if (inventory.Settings?.ReplaceGoldWith is { Length: 1 })
                        mod.Value = mod.Value.Replace(McColorCodes.GOLD, "§" + inventory.Settings.ReplaceGoldWith);
                    if (inventory.Settings?.ReplaceWhiteWith is { Length: 1 })
                        mod.Value = mod.Value.Replace(McColorCodes.WHITE, "§" + inventory.Settings.ReplaceWhiteWith);
                    if (inventory.Settings?.ReplaceYellowWith is { Length: 1 })
                        mod.Value = mod.Value.Replace(McColorCodes.YELLOW, "§" + inventory.Settings.ReplaceYellowWith);
                    if (inventory.Settings?.ReplaceGrayWith is { Length: 1 })
                        mod.Value = mod.Value.Replace(McColorCodes.GRAY, "§" + inventory.Settings.ReplaceGrayWith);
                }
            }
            Console.WriteLine($"Applied custom color settings in {(DateTime.Now - startTime).TotalMilliseconds}ms");
        }
    }

    /// <summary>
    /// Container holding pre-computed data for a mod description request,
    /// including auction representations, results, inventory, and player name.
    /// </summary>
    public class PreRequestContainer
    {
        /// <summary>
        /// The auction representations derived from the inventory NBT.
        /// </summary>
        public List<(SaveAuction auction, string[] desc)>? auctionRepresent;
        internal NbtList? ItemTags;
        /// <summary>
        /// The resulting description modifications per auction.
        /// </summary>
        public List<List<DescModification>>? result;
        /// <summary>
        /// The inventory data with user settings.
        /// </summary>
        public InventoryDataWithSettings? inventory;
        /// <summary>
        /// Tasks for loading additional data keyed by identifier.
        /// </summary>
        public Dictionary<string, Task<string>> ToLoad = new();
        /// <summary>
        /// The Minecraft username of the player.
        /// </summary>
        public string? mcName;
        /// <summary>
        /// Task resolving the Coflnet user id of the requesting player (null if unknown). Set once the settings lookup started.
        /// </summary>
        public Task<string?>? userId => userIdSource.Task;
        /// <summary>Task resolving the subscription of the requesting user (empty info if unknown), set together with <see cref="userId"/>.</summary>
        public Task<AccountInfo?>? accountInfo => accountInfoSource.Task;
        /// <summary>When the request arrived, used for the published update so it can't be reordered by lookup latency.</summary>
        internal readonly DateTime ReceivedAt = DateTime.UtcNow;
        internal readonly TaskCompletionSource<string?> userIdSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<AccountInfo?> accountInfoSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task ComputeDescriptions(InventoryDataWithSettings inventory, string mcName, string sessionId, List<(SaveAuction auction, string[] desc)> auctionRepresent, NbtList? itemTags, List<List<DescModification>> result)
    {
        var matchingModifiers = GetMatchingModifiers(inventory.ChestName);
        var preRequest = new PreRequestContainer()
        {
            auctionRepresent = auctionRepresent,
            ItemTags = itemTags,
            result = result,
            inventory = inventory,
            mcName = mcName,
        };
        foreach (var item in matchingModifiers)
        {
            try
            {
                item.Modifier.Modify(preRequest);
            }
            catch (Exception e)
            {
                logger.LogError(e, "failed to use custom pre modifier " + item.ChestName);
            }
        }
        preRequest.ItemTags = null;
        CheckUpToDateCache();

        var (userSettings, userInfoTask, boundUserId, lateUserId) = await GetSettingForConid(mcName, sessionId, inventory.Settings);
        if (inventory.Settings?.Fields == null)
        {
            inventory.Settings = TrimLoreLayout(userSettings ?? DescriptionSetting.Default);
        }
        var pricesTask = inventory.Settings.Disabled ? null
            : GetPrices(auctionRepresent.Select(a => a.auction), NeedsAiValues(inventory.Settings, matchingModifiers.Select(m => m.Modifier)));
        var userInfo = await userInfoTask;
        // the response content (userIdSource, DataContainer.userId) intentionally keeps userInfo.UserId, only the publish uses the bound user
        preRequest.userIdSource.TrySetResult(userInfo.UserId);
        preRequest.accountInfoSource.TrySetResult(userInfo);

        List<Item> items = new();
        if (itemTags != null)
        {
            using var publishActivity = ActivitySource.StartActivity("inventory.publish", ActivityKind.Internal);
            try
            {
                // the binding knows the user even when the (slow, optional) account info lookup timed out
                var publishUserId = boundUserId ?? userInfo.UserId;
                var target = new PublishTarget(mcName, publishUserId, preRequest.ReceivedAt, UserIdResolution.For(publishUserId, lateUserId));
                items = PublishInventory(inventory, InventoryItems(itemTags, auctionRepresent), target);
                itemTags = null;
                // goals keep the HEAD gate, they must not start running for requests whose account info lookup timed out
                if (!string.IsNullOrEmpty(userInfo.UserId) && goalService != null)
                    await goalService.OnInventory(userInfo.UserId, mcName, items, inventory.ForceGoalRefresh, inventory.Settings,
                        auctionRepresent.Select(a => a.auction?.Tag).ToList());
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                logger.LogError(e, "failed to publish inventory");
            }
        }

        if (pricesTask == null)
        {
            result.AddRange(Enumerable.Repeat(new List<DescModification>(), auctionRepresent.Count));
            if (inventory.Version >= 2 && (inventory.ChestName?.EndsWith("Menu") ?? false))
                result.Add([new LoreBuilder().AddText($"{McColorCodes.GRAY}SkyCofl Lore disabled",
                    "Disabled all descriptions from SkyCofl, click to reenable", "/cofl set loredisabled false").BuildLine()]);
            return;
        }

        var span = Activity.Current;
        var none = new List<DescModification>();
        var pricesPaidTask = GetPriceData(inventory, mcName, auctionRepresent);
        var bazaarPrices = deserializedCache.BazaarItems ?? ImmutableDictionary<string, ItemPrice>.Empty;

        var salesData = await pricesPaidTask;
        var pricePaid = salesData.Where(p => p.Where(s => !s.requestingUserIsSeller && s.highest > 0 && s.end < DateTime.UtcNow).Any()).ToDictionary(p => p.Key, p =>
        {
            var sell = p.OrderByDescending(a => a.end).Where(s => !s.requestingUserIsSeller && s.highest > 0 && s.end < DateTime.UtcNow).FirstOrDefault();
            return (sell?.highest ?? -p.OrderByDescending(a => a.end).First().highest, sell?.end ?? default, sell?.Tag);
        });
        List<FlipTracker.Client.Model.Flip> flips = [];
        if (UsesField(inventory.Settings, DescriptionField.FinderEstimates))
        {
            try
            {
                // request finder estimates
                flips = await trackerApi.GetFlipsOfAuctionBatchAsync(salesData.Select(s => s.OrderByDescending(x => x.end).First().AuctionUid).ToList());
            }
            catch (Exception e)
            {
                logger.LogError(e, "failed to get flips for auction");
                flips = new();
            }
        }
        var res = await pricesTask;
        var allCrafts = deserializedCache.Crafts;
        var enabledFields = inventory.Settings.Fields;

        var container = new DataContainer
        {
            inventory = inventory,
            auctionRepresent = auctionRepresent,
            bazaarPrices = bazaarPrices,
            mods = result,
            pricesPaid = pricePaid,
            NpcSellPrices = deserializedCache.NpcSellPrices,
            itemListings = salesData,
            katUpgradeCost = deserializedCache.Kat,
            itemTagToName = deserializedCache.ItemTagToName,
            PriceEst = res,
            modService = this,
            itemPrices = deserializedCache.ItemPrices,
            Items = items,
            allCrafts = allCrafts,
            accountInfo = userInfo,
            flips = flips?.ToLookup(f => f.AuctionId),
            Loaded = preRequest.ToLoad,
            mcName = mcName,
            receivedAt = preRequest.ReceivedAt,
            userId = userInfo.UserId
        };

        using var renderActivity = ActivitySource.StartActivity("description.render", ActivityKind.Internal);
        for (int i = 0; i < auctionRepresent.Count; i++)
        {
            var desc = auctionRepresent[i].desc;
            var auction = auctionRepresent[i].auction;
            var price = res?[i];
            if (desc == null || price == null)
            {
                span.Log(() => JsonConvert.SerializeObject(desc) + JsonConvert.SerializeObject(auction));
                result.Add(new());
                continue;
            }
            if (auction == null || desc.Length == 0)
            {
                span.Log("no desc");
                result.Add(none);
                continue;
            }
            List<DescModification> mods = GetModifications(enabledFields, auction, i, container);
            // same limit as /cofl set, an imported /cofl lore layout can hold a longer one
            if (inventory.Settings.CustomFormat is { Length: <= 300 } format && auction.Tag != null)
                AddCustomFormat(format, auction, i, container, mods);
            if (auction.Tag == "SKYBLOCK_MENU")
            {
                try
                {
                    AddSummaryToMenu(inventory, auctionRepresent, res, bazaarPrices, mods, pricePaid);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "failed to add summary");
                }
            }

            span.Log(() => string.Join('\n', mods.Select(m => $"{m.Line} {m.Value}")) + JsonConvert.SerializeObject(auction) + JsonConvert.SerializeObject(price));
            result.Add(mods);
        }
        foreach (var task in preRequest.ToLoad.Values)
        {
            await task;
        }
        // one list per item slot, everything after is added by the modifiers below
        var slotListCount = container.mods.Count;
        foreach (var item in matchingModifiers)
        {
            try
            {
                ApplyModifier(container, item.Modifier, slotListCount);
            }
            catch (Exception e)
            {
                logger.LogError(e, "failed to apply custom modifier " + item.ChestName);
            }
        }
    }

    /// <summary>
    /// Runs one custom modifier: skips it when the player disabled it (leaving only the re-enable
    /// placeholder), wraps and stamps what it added and lets modifiers that must not hide the panel of
    /// the screen join their list with it.
    /// </summary>
    /// <param name="container">The data of the open screen, its mods hold one list per item slot first</param>
    /// <param name="modifier">The modifier to run</param>
    /// <param name="slotListCount">Number of item slot lists at the start of mods</param>
    internal static void ApplyModifier(DataContainer container, ICustomModifier modifier, int slotListCount)
    {
        var disableName = modifier.DisableInfoName;
        if (disableName != null && modifier.IsInfoDisabled(container))
        {
            // player turned this info display off: skip it and leave only an invisible
            // empty-space handle so it can be re-enabled without cluttering the tooltip.
            var placeholderFrom = container.mods.Count;
            InfoDisplayDisable.AddReenablePlaceholder(container, disableName);
            if (modifier.AbsorbsPreviousPanel)
                InfoDisplayJoin.Apply(container.mods, slotListCount, placeholderFrom, appendAfterPanel: true);
            return;
        }
        var addedFromIndex = container.mods.Count;
        modifier.Apply(container);
        // one place keeps every panel line short enough for the screen, before the disable handle is added
        InfoDisplayWrap.Apply(container.mods, addedFromIndex);
        // one place stamps the standardized disable button onto the display it just added.
        InfoDisplayDisable.StampDisableButton(container, addedFromIndex, disableName);
        if (modifier.AbsorbsPreviousPanel)
            InfoDisplayJoin.Apply(container.mods, slotListCount, addedFromIndex);
    }

    private void CheckUpToDateCache()
    {
        if (deserializedCache.LastUpdate < DateTime.UtcNow.AddMinutes(-2) && !deserializedCache.IsUpdating)
        {
            deserializedCache.IsUpdating = true;
            TryGet(async () =>
            {
                var allCrafts = await craftsApi.GetAllAsync();
                // The feed can include stale copies of the same item; keep its latest prices.
                deserializedCache.Crafts = allCrafts.Where(c => c.CraftCost > 0)
                    .GroupBy(c => c.ItemId)
                    .ToDictionary(g => g.Key, g => g.MaxBy(c => c.LastUpdated));
            });
            TryGet(async () =>
            {
                var kat = await katApi.GetUpgradeDataAsync();
                deserializedCache.Kat = kat.ToDictionary(k => (k.ItemTag, Enum.Parse<Tier>(k?.BaseRarity?.ToString() ?? "LEGENDARY")));
            });
            TryGet(async () =>
            {
                for (int i = 0; i < 5; i++)
                {
                    var bazaarPrices = new Dictionary<string, ItemPrice>();
                    foreach (var item in await bazaarApi.GetAllPricesAsync())
                    {
                        bazaarPrices[item.ProductId] = item;
                    }
                    UpdateBazaarShardTags(bazaarPrices.Keys);
                    deserializedCache.BazaarItems = bazaarPrices.ToImmutableDictionary();
                    // bazaar api updates every 20 seconds
                    await Task.Delay(20_000);
                }
            });
            TryGet(async () =>
            {
                await itemService.GetItemsAsync();
                deserializedCache.ItemPrices = await sniperClient.GetCleanPrices();
                deserializedCache.LastUpdate = DateTime.UtcNow;
                deserializedCache.IsUpdating = false;
            });
            TryGet(async () =>
            {
                var items = await itemsApi.ItemsNpcSellGetAsync();
                deserializedCache.NpcSellPrices = items;
            });
            TryGet(async () =>
            {
                await Task.Delay(20_000);
                deserializedCache.IsUpdating = false;
            });
            TryGet(async () =>
            {
                var items = await itemsApi.ItemNamesGetAsync();
                deserializedCache.ItemTagToName = items.ToDictionary(i => i.Tag, i => i.Name);
            });
        }

        void TryGet(Func<Task> action)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await action();
                    logger.LogInformation($"Refreshed deserialized cache");
                }
                catch (Exception e)
                {
                    logger.LogError(e, "failed to update deserialized cache");
                }
            });
        }
    }
#nullable disable

    private void AddSummaryToMenu(
        InventoryDataWithSettings inventory,
        List<(SaveAuction auction, string[] desc)> auctionRepresent,
        List<Sniper.Client.Model.PriceEstimate> res,
        ImmutableDictionary<string, ItemPrice> bazaarPrices,
        List<DescModification> mods,
        Dictionary<string, (long, DateTime, string)> pricesPaid)
    {
        var take = 45;
        if (auctionRepresent.Count % 9 == 1)
            take++; // adjust for 1.21 offhand slot
        if (auctionRepresent.Count > take)
        {
            // container of some sort, only display whats in the container by taking the top
            take = auctionRepresent.Count - 36;
            mods.Add(new($"Chest Value Summary:"));
        }
        else
            mods.Add(new($"Inventory Value Summary:"));

        var collection = auctionRepresent?.Zip(res).Select((e) => (e.First.auction, price: e.Second))
                .Take(take).Where(t => !(t.auction?.FlatenedNBT?.ContainsKey("donated_museum") ?? false)).ToList();
        if (inventory.Settings.Fields.Any(line => line.Contains(DescriptionField.MEDIAN)))
        {
            mods.Add(new($"Med summary: {McColorCodes.AQUA}{FormatPriceShort(collection.Sum(r => r.price?.Median ?? 0))}"));
        }
        if (inventory.Settings.Fields.Any(line => line.Contains(DescriptionField.LBIN)))
        {
            mods.Add(new($"Lbin summary: {McColorCodes.YELLOW}{FormatPriceShort(collection?.Sum(r => r.price?.Lbin?.Price ?? 0) ?? -1)}"));
        }
        if (inventory.Settings.Fields.Any(line => line.Contains(DescriptionField.PRICE_PAID)))
        {
            var uuidRelevant = collection.Select(a => a.auction).Where(a => a != null)
                    .Select(t => t.FlatenedNBT?.GetValueOrDefault("uid")).Where(t => t != default).ToHashSet();
            var relevantPrices = pricesPaid?.Where(p => uuidRelevant.Contains(p.Key))?.Sum(p => p.Value.Item1) ?? 0;
            mods.Add(new($"Price Paid summary: {McColorCodes.YELLOW}{FormatPriceShort(relevantPrices)}"));
        }
        if (inventory.Settings.Fields.Any(line => line.Contains(DescriptionField.BazaarSell)))
        {
            var bazaarSellValue = collection.Select(a => a.auction).Where(a => a != null)
                    .Where(t => bazaarPrices?.ContainsKey(GetBazaarTag(t)) ?? false)
                    .Sum(t => bazaarPrices[GetBazaarTag(t)].SellPrice * (t.Count > 1 ? t.Count : 1));
            mods.Add(new($"Bazaar sell: {McColorCodes.GOLD}{FormatPriceShort(bazaarSellValue)}"));
        }
    }

    internal static bool NeedsPriceData(DescriptionSetting settings) =>
        UsesField(settings, DescriptionField.PRICE_PAID)
        || UsesField(settings, DescriptionField.FinderEstimates)
        || UsesField(settings, DescriptionField.SpentOnAhFees);

    private async Task<ILookup<string, ListingSum>> GetPriceData(InventoryDataWithSettings inventory, string mcName, List<(SaveAuction auction, string[] desc)> auctionRepresent)
    {
        if (!NeedsPriceData(inventory.Settings))
            return Array.Empty<ListingSum>().ToLookup(a => "");
        var numericIds = auctionRepresent.Where(a => a.auction != null)
                .Select(a => a.auction.FlatenedNBT?.GetValueOrDefault("uid")).Where(v => v != null)
                .Distinct()
                .ToDictionary(uid => GetUidFromString(uid));
        if (numericIds.Count == 0)
            return Array.Empty<ListingSum>().ToLookup(a => "");
        var key = DiHandler.GetService<NBT>().GetKeyId("uid");
        using var scope = scopeFactory.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<HypixelContext>();
        var nameRequest = playerNameService.GetUuid(mcName);
        var query = context.Auctions
                    .Where(a => a.NBTLookup.Where(l => l.KeyId == key && numericIds.Keys.Contains(l.Value)).Any())
                    //.Where(a => a.HighestBidAmount > 0)
                    .AsSplitQuery().AsNoTracking()
                    .Select(a => new
                    {
                        a.HighestBidAmount,
                        a.StartingBid,
                        a.End,
                        a.AuctioneerId,
                        a.Start,
                        uid = a.NBTLookup.Where(l => l.KeyId == key).Select(l => l.Value).FirstOrDefault(),
                        auctionUid = a.UId,
                        a.Tag
                    })
                    .ToListAsync();
        try
        {
            var lastSells = await query;
            var uuid = await nameRequest;
            return lastSells.ToLookup(g => numericIds[g.uid], a =>
            {
                return new ListingSum()
                {
                    end = a.End,
                    highest = a.HighestBidAmount,
                    StartingBid = a.StartingBid,
                    start = a.Start,
                    requestingUserIsSeller = a.AuctioneerId == uuid,
                    AuctionUid = a.auctionUid,
                    Tag = a.Tag
                };
            });

        }
        catch (Exception e)
        {
            logger.LogError(e, "failed to get price data for {mcName} {sender}", mcName, inventory.SenderContactId);
            return Array.Empty<ListingSum>().ToLookup(a => "");
        }
    }

    /// <summary>
    /// Converts a string-based unique identifier to a 64-bit long by extracting the last 12 characters.
    /// </summary>
    /// <param name="u">The string identifier, must be at least 12 characters long.</param>
    /// <returns>A 64-bit integer representation of the UID.</returns>
    /// <exception cref="CoflnetException">Thrown when the input string is shorter than 12 characters.</exception>
    public static long GetUidFromString(string u)
    {
        if (u.Length < 12)
            throw new CoflnetException("invalid_uuid", "One or more passed uuids are invalid (too short)");
        return NBT.UidToLong(u.Substring(u.Length - 12));
    }

    private async Task<SettingsResolution> GetSettingForConid(string playeruuid, string sessionId, DescriptionSetting requestSettings)
    {
        var fallback = requestSettings ?? DescriptionSetting.Default;
        if (string.IsNullOrEmpty(sessionId) && !IsDevMode)
            return new(fallback, Task.FromResult(new AccountInfo()), null, null);
        if (IsDevMode)
            return new(DescriptionSetting.Default, Task.FromResult(new AccountInfo { UserId = "1" }), null, null);

        using var activity = ActivitySource.StartActivity("settings.resolve", ActivityKind.Internal);
        if (playeruuid == null)
            return new(fallback, Task.FromResult(new AccountInfo()), null, null);
        // keyed by the hashed id (name + session) so equal session ids of different players can't collide
        var cacheKey = idConverter.ComputeConnectionId(playeruuid, sessionId).Item2;
        if (settingsCache.TryGetValue<SettingsCacheEntry>(cacheKey, out var cached)
            || instanceCache.TryGetValue(cacheKey, out cached))
        {
            activity?.SetTag("cache.hit", true);
            return new(cached.Settings.Value ?? fallback, GetAccountInfo(cached), cached.UserId, null);
        }

        activity?.SetTag("cache.hit", false);
        var entry = await LoadSettingsOnce(cacheKey, activity);
        if (entry == null)
            return new(fallback, Task.FromResult(new AccountInfo()), null, () => ResolveUserIdLater(cacheKey));
        return new(entry.Settings.Value ?? fallback, GetAccountInfo(entry), entry.UserId, null);
    }

    /// <summary>
    /// One attempt within the response budget, no retry on the response path (it would add latency and amplify an outage).
    /// A null result means no entry (failed, timed out, or the load produced none); the publish then resolves the user later.
    /// </summary>
    private async Task<SettingsCacheEntry?> LoadSettingsOnce(string cacheKey, Activity? activity)
    {
        var result = await TryLoadSettings(cacheKey, activity);
        if (result.Outcome != SettingsLoadOutcome.Loaded)
            OnSettingsLookupFailed(result.Outcome);
        return result.Entry;
    }

    private enum SettingsLoadOutcome { Loaded, TimedOut, Faulted }

    private async Task<(SettingsCacheEntry? Entry, SettingsLoadOutcome Outcome)> TryLoadSettings(string cacheKey, Activity? activity, TimeSpan? timeout = null)
    {
        var lazy = settingsLoads.GetOrAdd(cacheKey, _ => new Lazy<Task<SettingsCacheEntry>>(
            () => LoadSettings(cacheKey), LazyThreadSafetyMode.ExecutionAndPublication));
        var load = lazy.Value;
        _ = RemoveSettingsLoadWhenComplete(cacheKey, lazy, load);
        try
        {
            return (await load.WaitAsync(timeout ?? settingsTimeout), SettingsLoadOutcome.Loaded);
        }
        catch (TimeoutException)
        {
            activity?.SetTag("settings.fallback", "timeout");
            return (null, SettingsLoadOutcome.TimedOut);
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            activity?.SetTag("settings.fallback", "error");
            logger.LogDebug(e, "Settings lookup failed");
            // a faulted load must not be joined again by the retry
            RemoveSettingsLoad(cacheKey, lazy);
            return (null, SettingsLoadOutcome.Faulted);
        }
    }

    private void OnSettingsLookupFailed(SettingsLoadOutcome outcome)
    {
        var stage = outcome == SettingsLoadOutcome.TimedOut ? "settings_timeout" : "settings_error";
        SettingsLookupFailures.WithLabels(stage).Inc();
        var count = Interlocked.Increment(ref settingsFailureLogCounter);
        if (count % SettingsFailureLogInterval == 1)
            logger.LogWarning("Settings lookup failed ({Stage}), publishing without user id ({Count} failures so far)", stage, count);
    }

    private void RemoveSettingsLoad(string cacheKey, Lazy<Task<SettingsCacheEntry>> lazy) =>
        ((ICollection<KeyValuePair<string, Lazy<Task<SettingsCacheEntry>>>>)settingsLoads).Remove(new(cacheKey, lazy));

    private async Task<SettingsCacheEntry> LoadSettings(string conId)
    {
        // one call for signed-in loads (the common case): the binding fetches and subscribes in parallel
        var binding = await UserBindingFactory(conId);
        var userId = binding.Value;
        if (string.IsNullOrEmpty(userId))
        {
            binding.Dispose();
            return await LoadInstanceOrEmptySettings(conId);
        }

        try
        {
            return await LoadAccountSettings(conId, userId, binding);
        }
        catch
        {
            binding.Dispose();
            throw;
        }
    }

    private async Task<SettingsCacheEntry> LoadAccountSettings(string conId, string userId, SelfUpdatingValue<string> binding)
    {
        var accountInfo = SelfUpdatingValue<AccountInfo>.Create(userId, "accountInfo", () => new());
        SelfUpdatingValue<DescriptionSetting> description;
        try
        {
            description = await SelfUpdatingValue<DescriptionSetting>.Create(userId, "description", () => DescriptionSetting.Default);
        }
        catch
        {
            _ = accountInfo.ContinueWith(static task => task.Result.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            throw;
        }

        var entry = new SettingsCacheEntry(description, accountInfo, binding) { UserId = userId };
        // AfterChange runs once Value is set; subscribe before caching so no change is missed
        binding.AfterChange += newUserId => EvictWhenUserChanged(conId, entry, userId, newUserId);
        if (!TryCacheEntry(conId, entry, new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(30) }))
            return null;
        // a change published during the load or before the subscription was attached
        EvictWhenUserChanged(conId, entry, userId, binding.Value);
        _ = RemoveSettingsEntryOnAccountFailure(conId, entry);
        return entry;
    }

    // a logout or another login must not keep serving the old account's settings
    private void EvictWhenUserChanged(string conId, SettingsCacheEntry entry, string cachedUserId, string newUserId)
    {
        if (Volatile.Read(ref disposed) != 0 || newUserId == cachedUserId)
            return;
        if (settingsCache.TryGetValue<SettingsCacheEntry>(conId, out var current) && ReferenceEquals(current, entry))
            settingsCache.Remove(conId); // eviction callback disposes the entry and its subscriptions
    }

    /// <summary>
    /// Signed-out users: use the settings stored per mod instance. Found, not found and failed results
    /// are cached shortly (no live updates for them, and a login has to replace them quickly).
    /// </summary>
    private async Task<SettingsCacheEntry> LoadInstanceOrEmptySettings(string conId)
    {
        var result = await GetInstanceDescription(conId);
        // a null value is the negative entry, the callers fall back to the request/default settings
        var entry = new SettingsCacheEntry(SelfUpdatingValue<DescriptionSetting>.CreateNoUpdate(result.Setting),
            Task.FromResult(SelfUpdatingValue<AccountInfo>.CreateNoUpdate(new AccountInfo())));
        if (Volatile.Read(ref disposed) != 0)
            return entry;
        instanceCache.Set(conId, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = GetInstanceTtl(result.Status) });
        return entry;
    }

    // a failure is cached only briefly (defaults meanwhile), the state is unknown so it is asked again soon
    private static TimeSpan GetInstanceTtl(InstanceSettingsStatus status) => status switch
    {
        InstanceSettingsStatus.Found => InstanceSettingsTtl,
        InstanceSettingsStatus.Failed => InstanceFailureTtl,
        _ => NoSettingsTtl
    };

    private async Task<InstanceSettingsResult> GetInstanceDescription(string conId)
    {
        if (instanceSettings == null)
            return InstanceSettingsResult.None;
        try
        {
            return await instanceSettings.GetDescription(conId, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Instance settings lookup failed; using defaults");
            return InstanceSettingsResult.Failed;
        }
    }

    private bool TryCacheEntry(string key, SettingsCacheEntry entry, MemoryCacheEntryOptions options)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            entry.Dispose();
            return false;
        }

        try
        {
            settingsCache.Set(key, entry, options.RegisterPostEvictionCallback(static (_, value, _, _) => (value as IDisposable)?.Dispose()));
        }
        catch (ObjectDisposedException)
        {
            entry.Dispose();
            return false;
        }
        return true;
    }

    private async Task RemoveSettingsEntryOnAccountFailure(string sessionId, SettingsCacheEntry entry)
    {
        try
        {
            await entry.AccountInfo;
        }
        catch
        {
            if (Volatile.Read(ref disposed) == 0 &&
                settingsCache.TryGetValue<SettingsCacheEntry>(sessionId, out var current) && ReferenceEquals(current, entry))
                settingsCache.Remove(sessionId);
        }
    }

    private async Task<AccountInfo> GetAccountInfo(SettingsCacheEntry entry)
    {
        using var activity = ActivitySource.StartActivity("account_info.resolve", ActivityKind.Internal);
        try
        {
            return (await entry.AccountInfo.WaitAsync(accountInfoTimeout)).Value ?? new AccountInfo();
        }
        catch (TimeoutException)
        {
            activity?.SetTag("account_info.fallback", "timeout");
            return new AccountInfo();
        }
        catch (Exception e)
        {
            activity?.SetStatus(ActivityStatusCode.Error, e.Message);
            activity?.SetTag("account_info.fallback", "error");
            logger.LogWarning(e, "Account info lookup failed; continuing without account data");
            return new AccountInfo();
        }
    }

    private async Task RemoveSettingsLoadWhenComplete(string sessionId, Lazy<Task<SettingsCacheEntry>> lazy, Task load)
    {
        try
        {
            await load;
        }
        catch
        {
            // The request path logs the error; this observes failures after a timeout fallback.
        }
        finally
        {
            RemoveSettingsLoad(sessionId, lazy);
        }
    }

    private List<DescModification> GetModifications(List<List<DescriptionField>> enabledFields,
                                                    SaveAuction auction,
                                                    int index,
                                                    DataContainer data)
    {
        var mods = new List<DescModification>();
        if (auction?.Tag == null)
        { //add nothing for now
            return new();
        }

        var builder = new StringBuilder(40);
        foreach (var line in enabledFields)
        {
            foreach (var item in line)
            {
                // separate fields on the same line, dropped again if the field adds nothing
                var start = builder.Length;
                if (start > 0 && builder[start - 1] != ' ')
                    builder.Append(' ');
                var contentStart = builder.Length;
                try
                {
                    AddFieldToBuilder(auction, index, data, builder, item);
                }
                catch (Exception e)
                {
                    logger.LogError(e, "failed to add description element {item} on {auction}", item, JsonConvert.SerializeObject(auction));
                }
                if (builder.Length == contentStart)
                    builder.Length = start;
                if (item == DescriptionField.DefaultLore)
                {
                    // change all mods so far into insert of the first line
                    var i = 0;
                    foreach (var mod in mods)
                    {
                        mod.Type = DescModification.ModType.INSERT;
                        mod.Line = i++ + 1;
                    }
                }
            }
            if (builder.Length > 0)
                mods.Add(new DescModification(builder.ToString()));
            builder.Clear();
        }

        // soulbound items can't be listed, the game marks them with "* Soulbound *" or "* Co-op Soulbound *"
        if (data.auctionRepresent[index].desc.Any(l => l.Contains("Soulbound"))
            && enabledFields.Any(line => line.Any(f => f is DescriptionField.LBIN or DescriptionField.MEDIAN or DescriptionField.VOLUME
                or DescriptionField.InstaSellPrice or DescriptionField.LastSoldFor or DescriptionField.TimeToSell or DescriptionField.AiEstimate)))
            mods.Add(new DescModification($"{McColorCodes.RED}Can't be put on the auction house"));

        return mods;
    }

    /// <summary>
    /// Appends the lines of the custom format, lines whose placeholders are all empty are left out
    /// </summary>
    private void AddCustomFormat(string format, SaveAuction auction, int index, DataContainer data, List<DescModification> mods)
    {
        foreach (var line in format.Split("\\n"))
        {
            bool hasField = false, hasValue = false;
            var text = FormatPlaceholder.Replace(line, match =>
            {
                if (!Enum.TryParse<DescriptionField>(match.Groups[1].Value, true, out var field))
                    return match.Value; // keep typos visible
                hasField = true;
                var rendered = GetModifications([[field]], auction, index, data).FirstOrDefault()?.Value ?? "";
                var value = LabelAndColors.Replace(rendered, "").Trim();
                hasValue |= value != "";
                return value;
            });
            if ((hasValue || !hasField) && !string.IsNullOrWhiteSpace(text))
                mods.Add(new DescModification(text));
        }
    }

    private void AddFieldToBuilder(SaveAuction auction, int index, DataContainer data, StringBuilder builder, DescriptionField item)
    {
        var price = data.PriceEst[index];
        switch (item)
        {
            case DescriptionField.LBIN:
                AddLbin(auction, price, builder);
                break;
            case DescriptionField.LBIN_KEY:
                builder.Append($"Lbin-Key: {price.LbinKey} ");
                break;
            case DescriptionField.MEDIAN:
                AddMedian(auction, price, builder);
                break;
            case DescriptionField.MEDIAN_KEY:
                builder.Append($"Med-Key: {price.MedianKey}");
                break;
            case DescriptionField.ITEM_KEY:
                builder.Append($"Item-Key: {price.ItemKey}");
                break;
            case DescriptionField.VOLUME:
                AddVolume(auction, price, builder, data);
                break;
            case DescriptionField.TAG:
                builder.Append($"{auction.Tag} ");
                break;
            case DescriptionField.BazaarBuy:
                AddBazaarBuy(auction, data.bazaarPrices, builder);
                break;
            case DescriptionField.BazaarSell:
                AddBazaarSell(auction, data.bazaarPrices, builder);
                break;
            case DescriptionField.EnchantCost:
                AddEnchantCost(auction, builder, data);
                break;
            case DescriptionField.PRICE_PAID:
                AddPricePaid(auction, data.pricesPaid, builder);
                break;
            case DescriptionField.CRAFT_COST:
                AddCraftcost(auction, data, builder);
                break;
            case DescriptionField.GemValue:
                AddGemValue(auction, builder, data);
                break;
            case DescriptionField.SpentOnAhFees:
                AddSpentOnAhFees(auction, builder, data);
                break;
            case DescriptionField.EstimatedAhFee:
                AddEstimatedAhFee(price, builder);
                break;
            case DescriptionField.KatUpgradeCost:
                AddKatUpgradeCost(auction, builder, data);
                break;
            case DescriptionField.ModifierCost:
                AddModifierCost(auction, builder, data);
                break;
            case DescriptionField.ModifierCostList:
                AddModifierCostList(auction, builder, data);
                break;
            case DescriptionField.FullCraftCost:
                AddFullCraftCost(auction, builder, data);
                break;
            case DescriptionField.InstaSellPrice:
                AddInstasellEstimate(price, builder, data);
                break;
            case DescriptionField.FinderEstimates:
                AddFinderEstimates(auction, data, builder);
                break;
            case DescriptionField.LastSoldFor:
                AddLastSoldFor(auction, price, builder);
                break;
            case DescriptionField.Volatility:
                AddVolatility(auction, price, builder);
                break;
            case DescriptionField.TimeToSell:
                AddTimeToSell(auction, price, builder);
                break;
            case DescriptionField.NpcSellPrice:
                AddNpcSellPrice(auction, data, builder);
                break;
            case DescriptionField.ColorCode:
                AddColorCode(auction, builder);
                break;
            case DescriptionField.AiEstimate:
                AddAiEstimate(auction, builder, price);
                break;
            case DescriptionField.NONE:
                break; // ignore
            case DescriptionField.DefaultLore:
                break; // handled by the caller, which turns the mods so far into inserts
            default:
                if (Random.Shared.Next() % 100 == 0)
                    logger.LogError("Invalid description type " + item);
                break;
        }
    }

    private void AddAiEstimate(SaveAuction auction, StringBuilder builder, Sniper.Client.Model.PriceEstimate estimate)
    {
        if (estimate.SelfLearningEstimatedValue <= 0)
        {
            builder.Append($"{McColorCodes.GRAY}AI Estimate: {McColorCodes.ITALIC}none");
            return;
        }
        builder.Append($"{McColorCodes.GRAY}AI Estimate: {McColorCodes.YELLOW}{FormatNumber(estimate.SelfLearningEstimatedValue)} ");
    }

    private void AddColorCode(SaveAuction auction, StringBuilder builder)
    {
        var color = auction.FlatenedNBT?.GetValueOrDefault("color");
        if (color == null)
            return;
        var hex = Core.Services.ExoticColorService.FormatHex(color);
        if (auction.FlatenedNBT.ContainsKey("dye_item"))
        {
            builder.Append(McColorCodes.GRAY);
            builder.Append(hex);
            builder.Append(" (DYED) ");
            return;
        }
        var type = exoticColorService.GetExoticColorType(auction.Tag, hex, auction.ItemCreatedAt.ToUnix());
        builder.Append(GetChatColorCodeForColor(type));
        builder.Append(hex);
        builder.Append($" ({type}) ");
    }

    private string GetChatColorCodeForColor(ExoticColorType type) => type switch
    {
        ExoticColorType.CRYSTAL => McColorCodes.AQUA,
        ExoticColorType.FAIRY => McColorCodes.LIGHT_PURPLE,
        ExoticColorType.OG_FAIRY => McColorCodes.DARK_PURPLE,
        ExoticColorType.EXOTIC => McColorCodes.GOLD,
        ExoticColorType.ORIGINAL => McColorCodes.DARK_GRAY,
        ExoticColorType.UNDYED => McColorCodes.GRAY,
        ExoticColorType.SPOOK => McColorCodes.RED,
        ExoticColorType.GLITCHED => McColorCodes.BLUE,
        _ => McColorCodes.WHITE
    };


    private void AddNpcSellPrice(SaveAuction auction, DataContainer data, StringBuilder builder)
    {
        if (data.NpcSellPrices.TryGetValue(auction.Tag, out var price))
            builder.Append($"{McColorCodes.GRAY}Npc Sell Price: {McColorCodes.YELLOW}{FormatPriceShort(price * auction.Count)} ");
    }

    private void AddTimeToSell(SaveAuction auction, Sniper.Client.Model.PriceEstimate price, StringBuilder builder)
    {
        if (price.Median <= 0)
            return; // probably not auctionable
        string fieldName = "Avg. SellTime";
        if (price.Volume == 0)
        {
            builder.Append($"{McColorCodes.GRAY}{fieldName}: {McColorCodes.YELLOW}Unknown ");
            return;
        }
        var time = TimeSpan.FromHours(24 / price.Volume);
        if (price.AvgSellTime != 0)
            time = TimeSpan.FromMinutes(price.AvgSellTime);
        if (time.TotalMinutes < 0)
            builder.Append($"{McColorCodes.GRAY}{fieldName}: {McColorCodes.YELLOW}about two weeks ");
        else if (time.TotalHours < 1)
            builder.Append($"{McColorCodes.GRAY}{fieldName}: {McColorCodes.YELLOW}{(int)time.TotalMinutes} minutes ");
        else if (time.TotalDays < 1)
            builder.Append($"{McColorCodes.GRAY}{fieldName}: {McColorCodes.YELLOW}{(int)time.TotalHours} hours ");
        else
            builder.Append($"{McColorCodes.GRAY}{fieldName}: {McColorCodes.YELLOW}{(int)(time.TotalDays + 0.5)} days ");
    }

    private void AddVolatility(SaveAuction auction, Sniper.Client.Model.PriceEstimate data, StringBuilder builder)
    {
        if (data.Median <= 0)
            return; // probably not auctionable
        var warning = data.Volatility switch
        {
            >= 30 => (McColorCodes.DARK_RED, "very high"),
            >= 20 => (McColorCodes.RED, "high"),
            >= 10 => (McColorCodes.YELLOW, "medium"),
            _ => (McColorCodes.GREEN, "low")
        };
        var formatted = data.Volatility > 119 ? "over 120" : data.Volatility.ToString();
        builder.Append($"{McColorCodes.GRAY}Volatility: {warning.Item1}{warning.Item2}{McColorCodes.GRAY}({formatted}) ");
    }

    private void AddLastSoldFor(SaveAuction auction, Sniper.Client.Model.PriceEstimate data, StringBuilder builder)
    {
        if (data.Median <= 0)
            return; // probably not sellable
        if (data.LastSale.Price == 0)
        {
            builder.Append($"{McColorCodes.GRAY}Last Sold For: {McColorCodes.YELLOW}Unknown ");
            return;
        }
        builder.Append($"{McColorCodes.GRAY}Last Sold For: {McColorCodes.YELLOW}{FormatPriceShort(data.LastSale.Price)} ");
    }

    private void AddFinderEstimates(SaveAuction auction, DataContainer data, StringBuilder builder)
    {
        if (auction.FlatenedNBT == null || !auction.FlatenedNBT.TryGetValue("uid", out var uid))
            return;

        if (!data.itemListings.Contains(uid))
            return;
        var listing = data.itemListings[uid].OrderByDescending(l => l.end).FirstOrDefault();
        if (listing == null)
            return;

        var flips = data.flips?[listing.AuctionUid];
        if (flips == null)
            return;
        var count = 0;
        foreach (var flip in flips.GroupBy(f => f.FinderType).SelectMany(g => g.OrderByDescending(f => f.TargetPrice).Take(1).Concat(g.OrderBy(f => f.TargetPrice).Take(1))))
        {
            if (count++ >= 4)
                builder.Append('\n');
            builder.Append($"{McColorCodes.YELLOW}{flip.FinderType}: {McColorCodes.GRAY}{FormatPriceShort(flip.TargetPrice)} ");
        }
    }

    private void AddFullCraftCost(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        (double? obtainPrice, double summary, double? craft) = FullCraftCost(auction, data);

        if (obtainPrice == null || obtainPrice == 0)
        {
            builder.Append($"{McColorCodes.GRAY}No Craft Cost found");
            return;
        }
        if (obtainPrice.Value >= 10_000_000_000)
        {
            builder.Append($"{McColorCodes.GRAY}Craft ingredients unavailable");
            return;
        }
        if (craft == null)
        {
            builder.Append($"{McColorCodes.GRAY}Obtain cost: {McColorCodes.WHITE}{FormatPriceShort(summary)}{McColorCodes.GRAY}(not craftable)");
            return;
        }

        // Indicate which pricing mode is being used
        bool useBuyOrderPrices = data.inventory?.Settings?.BuyOrderPrices ?? false;
        string pricingModeText = useBuyOrderPrices ? "{BUY_ORDER}" : "";
        builder.Append($"{McColorCodes.GRAY}Full Craft Cost: {McColorCodes.YELLOW}{FormatPriceShort(summary)} {pricingModeText}");
    }

    /// <summary>
    /// Returns full craft cost of an item
    /// </summary>
    /// <param name="auction"></param>
    /// <param name="data"></param>
    /// <returns></returns>
    public (double? obtainPrice, double summary, double? craftPrice) FullCraftCost(SaveAuction auction, DataContainer data)
    {
        // Use buy order pricing if the user setting is enabled
        bool useBuyOrderPrices = data.inventory?.Settings?.BuyOrderPrices ?? false;
        (double? obtainPrice, double? craftPric) = BaseItemPrice(auction, data, useBuyOrderPrices);
        double summary = obtainPrice.Value + ModifierCostSum(auction, data) + EnchantCost(auction, data.bazaarPrices, useBuyOrderPrices);

        var auctionIndex = data.auctionRepresent?.FindIndex(entry => ReferenceEquals(entry.auction, auction)) ?? -1;
        if (auctionIndex >= 0 && auctionIndex < (data.PriceEst?.Count ?? 0))
        {
            var estimate = data.PriceEst[auctionIndex];
            if (estimate?.Median > 0 && estimate.MedianKey == estimate.ItemKey)
            {
                obtainPrice = Math.Min(obtainPrice.Value, estimate.Median);
                summary = Math.Min(summary, estimate.Median);
            }
        }

        var value = (obtainPrice, summary, craftPric);
        return value;
    }

    private static (double lowest, double? craftPrice) BaseItemPrice(SaveAuction auction, DataContainer data)
    {
        return BaseItemPrice(auction, data, useBuyOrderPrices: false);
    }

    private static (double lowest, double? craftPrice) BaseItemPrice(SaveAuction auction, DataContainer data, bool useBuyOrderPrices)
    {
        var craft = data.allCrafts.GetValueOrDefault(auction.Tag);
        var craftPrice = useBuyOrderPrices ? craft?.BuyOrderCraftCost : craft?.CraftCost;
        var clean = CleanItemprice(auction, data, useBuyOrderPrices);
        return (Math.Min(craftPrice ?? clean, clean == 0 ? 20_000_000_000 : clean), craftPrice);
    }

    private static long CleanItemprice(SaveAuction auction, DataContainer data)
    {
        return CleanItemprice(auction, data, useBuyOrderPrices: false);
    }

    private static long CleanItemprice(SaveAuction auction, DataContainer data, bool useBuyOrderPrices)
    {
        if (NBT.IsPet(auction.Tag))
        {
            var name = auction.ItemName;
            if (name == null || !name.Contains("Lvl"))
                name = data.auctionRepresent.Where(a => a.auction == auction).Select(a => a.desc).FirstOrDefault()?.FirstOrDefault(d => d.Contains("Lvl"));
            var levelMatch = name != null ? PetLevel.Match(name) : Match.Empty;
            if (levelMatch.Success)
            {
                var level = int.Parse(levelMatch.Groups[1].Value);
                var mapped = level switch
                {
                    >= 100 => 100,
                    >= 92 => 90,
                    _ => 0
                };
                var tier = auction.Tier;
                // tier boost raises the displayed rarity, the nbt keeps the real one
                if (auction.FlatenedNBT?.GetValueOrDefault("heldItem") == "PET_ITEM_TIER_BOOST"
                    && Enum.TryParse<Tier>(auction.FlatenedNBT.GetValueOrDefault("tier"), true, out var realTier))
                    tier = realTier;
                var key = $"{auction.Tag}_{tier}_{mapped}";
                if (data.itemPrices.TryGetValue(key, out var price))
                    return price;
            }
        }
        return data.itemPrices.GetValueOrDefault(auction.Tag);
    }

    private void AddModifierCostList(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        if (data.inventory.ChestName?.StartsWith("Wardrobe") ?? false)
        {
            builder.Append($"{McColorCodes.GRAY}No modifier cost in wardrobe, breaks SkyHani");
            return;
        }
        IEnumerable<List<(string id, int amount, double coins)>> cost = GetModifiersOnItem(auction, data);
        var all = cost.Zip(auction.FlatenedNBT);
        foreach (var item in all.Where(i => i.First.Count > 0))
        {
            builder.Append($"\n{McColorCodes.GRAY}{item.Second.Key}: {McColorCodes.YELLOW}{item.Second.Value} {McColorCodes.GRAY}\n"
                + $"=> {McColorCodes.YELLOW}{string.Join(", ", item.First.Select(i => $"{i.amount}x {i.id}{(i.coins > 0 ? $" +{FormatPriceShort(i.coins)} coins" : "")}"))}");
        }
    }

    private void AddModifierCost(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        double valueSum = ModifierCostSum(auction, data);
        builder.Append($"{McColorCodes.GRAY}Modifier Cost: {McColorCodes.YELLOW}{FormatPriceShort(valueSum)}");

    }

    private double ModifierCostSum(SaveAuction auction, DataContainer data)
    {
        IEnumerable<List<(string id, int amount, double coins)>> cost = GetModifiersOnItem(auction, data);

        var valueSum = cost.SelectMany(c => c).Select(d =>
        {
            return data.GetItemprice(d.id) * d.amount + d.coins;
        });
        return valueSum.Sum();
    }

    /// <summary>
    /// Breaks down the value of an auction item into its crafting component costs.
    /// </summary>
    /// <param name="auction">The auction whose item value should be broken down.</param>
    /// <returns>An enumerable of <see cref="CraftPrice"/> representing each crafting component and its cost.</returns>
    public IEnumerable<CraftPrice> GetItemValueBreakdown(SaveAuction auction)
    {
        var data = new DataContainer
        {
            auctionRepresent = new List<(SaveAuction auction, string[] desc)> { (auction, new string[0]) },
            bazaarPrices = deserializedCache.BazaarItems,
            itemPrices = deserializedCache.ItemPrices,
            allCrafts = deserializedCache.Crafts,
            modService = this
        };
        yield return new CraftPrice()
        {
            ItemTag = auction.Tag,
            Count = 1,
            Price = (long)BaseItemPrice(auction, data).lowest,
            FormattedReson = "Base Item price"
        };
        foreach (var item in GetEnchantBreakdown(auction, deserializedCache.BazaarItems))
        {
            yield return new CraftPrice()
            {
                ItemTag = "ENCHANTMENT_" + item.e.Type.ToString().ToUpper() + "_" + item.e.Level,
                Count = 1,
                Price = item.Item2,
                Attribute = "enchant_" + item.e.Type.ToString(),
                FormattedReson = $"Enchant {item.e.Type} {item.e.Level}"
            };
        }
        var i = 0;
        foreach (var item in GetModifiersOnItem(auction, data))
        {
            var modifier = auction.FlatenedNBT.Skip(i++).FirstOrDefault();
            foreach (var mod in item)
            {
                var itemPrice = 0L;
                if (!string.IsNullOrEmpty(mod.id))
                    itemPrice = data.GetItemprice(mod.id);
                yield return new CraftPrice()
                {
                    ItemTag = mod.id,
                    Count = mod.amount,
                    Price = itemPrice * mod.amount + (long)mod.coins,
                    Attribute = modifier.Key,
                    FormattedReson = $"Modifier {modifier.Key}={ItemDetails.TagToName(modifier.Value)}"
                };
            }
        }
    }

    private static readonly DateTime UnlockIntroduction = new DateTime(2021, 9, 4);
    /// <summary>
    /// Gets the modifiers (gemstones, enchantments, reforge stones, etc.) applied to an auction item
    /// along with their estimated costs.
    /// </summary>
    /// <param name="auction">The auction whose modifiers to analyze.</param>
    /// <param name="data">The data container with current market prices.</param>
    /// <returns>An enumerable of modifier groups, each containing items with id, amount, and coin cost.</returns>
    public IEnumerable<List<(string id, int amount, double coins)>> GetModifiersOnItem(SaveAuction auction, DataContainer data)
    {
        if (auction.ItemCreatedAt < UnlockIntroduction && !auction.FlatenedNBT.ContainsKey("unlocked_slots"))
        { // simulate gemstones for old items
            var allUnlockable = itemService?.GetUnlockableSlots(auction.Tag).ToList();
            if (auction.FlatenedNBT.TryGetValue("gemstone_slots", out var countString) && int.TryParse(countString, out var count))
            {
                allUnlockable = allUnlockable.Take(count).ToList();
                auction.FlatenedNBT.Remove("gemstone_slots");
            }
            if (allUnlockable?.Count > 0)
                auction.FlatenedNBT.Add("unlocked_slots", string.Join(",", allUnlockable.OrderBy(s => s)));
        }
        var cost = auction.FlatenedNBT.Select(mod =>
        {
            if (data.GetItemprice(mod.Value.ToUpper()) > 0) // items in slot, to upper for drill parts
                return new() { (mod.Value.ToUpper(), 1, 0) };
            if (mod.Key == "heldItem")
                return new() { (mod.Value, 1, 0) };
            if (mod.Key == "skin") // try again with pet skin prefix
                return new() { ("PET_SKIN_" + mod.Value, 1, 0) };
            if (mod.Value == "PERFECT" || mod.Value == "FLAWLESS" || mod.Value == "FINE")
                return new() { (mapper.GetItemKeyForGem(mod, auction.FlatenedNBT), 1, 0) };

            var itemIds = new List<(string id, int amount, double coins)>();
            if (mod.Key == "upgrade_level" || mod.Key == "dungeon_item_level" && !auction.FlatenedNBT.TryGetValue("upgrade_level", out _))
            {
                itemIds.Add((null, 0, EstStarCost(auction.Tag, int.Parse(mod.Value))));
            }
            else if (mapper.TryGetIngredients(auction.Tag, mod.Key, mod.Value, null, out var items))
                foreach (var item in items)
                {
                    itemIds.Add((item, 1, 0));
                }
            if (Constants.AttributeKeys.Contains(mod.Key))
            {
                // check for combo
                var attributes = auction.FlatenedNBT.Where(a => Constants.AttributeKeys.Contains(a.Key)).ToList();
                if (attributes.Count > 1 && attributes[0].Key == mod.Key)
                {
                    itemIds.Add(($"{auction.Tag}+{string.Join("_", attributes.Select(a => a.Value))}", 1, 0));
                }
                var itemKey = $"{auction.Tag}+{mod.Key};1";
                var shardKey = $"ATTRIBUTE_SHARD+{mod.Key};1";
                var shardLevel = int.Parse(mod.Value);
                var neededShards = (int)Math.Pow(2, shardLevel) - 1;
                if (int.Parse(mod.Value) > 6)
                {
                    var level7Key = $"ATTRIBUTE_SHARD+{mod.Key};7";
                    if (data.GetItemprice(level7Key) > 0)
                    {
                        neededShards = (int)Math.Pow(2, shardLevel - 6) - 1;
                        itemIds.Add((level7Key, neededShards, 0));
                    }
                }
                if (data.GetItemprice(itemKey) > data.GetItemprice(shardKey))
                    itemIds.Add((itemKey, neededShards, 0));
                else
                    itemIds.Add((shardKey, neededShards, 0));
            }
            if (mod.Key == "unlocked_slots")
            {
                var costs = itemService.GetSlotCostSync(auction.Tag, new(), mod.Value.Split(',').ToList());
                foreach (var cost in costs.Item1)
                {
                    itemIds.Add((cost.ItemId, cost.Amount ?? 1, cost.Coins));
                }
            }
            return itemIds;
        }).ToList();

        if (auction.Reforge != ItemReferences.Reforge.None && auction.Reforge != ItemReferences.Reforge.Unknown)
        {
            var reforgeCost = mapper.GetReforgeCost(auction.Reforge);
            if (reforgeCost.Item1 != null)
                cost.Add(new() { (reforgeCost.Item1, 1, reforgeCost.Item2) });
        }

        long EstStarCost(string item, int tier)
        {
            var items = itemService.GetStarIngredients(item, tier);
            var sum = 0;
            foreach (var ingred in items)
            {
                if (data.bazaarPrices.TryGetValue(ingred.itemId, out var cost))
                    sum += (int)BazaarPriceSelector.Select(cost, data.UseBuyOrderPrices) * ingred.amount;
                else
                    sum += 1_000_000;
            }
            return sum;
        }

        return cost;
    }

    /// <summary>
    /// Gets the current price for an item, checking cached item prices first, then applying the
    /// bazaar price selection rule (<see cref="BazaarPriceSelector"/>). No user setting is available
    /// here (used by e.g. <see cref="NetworthService"/>), so this always uses the default
    /// (<see cref="ItemPrice.BuyPrice"/>, with fallback).
    /// </summary>
    /// <param name="itemKey">The item tag or key to look up.</param>
    /// <returns>The item price in coins, or 0 if not found.</returns>
    public long GetItemprice(string itemKey)
    {
        if (itemKey == null)
            return 0;
        if (deserializedCache.ItemPrices.TryGetValue(itemKey, out var price))
            return price;
        if (deserializedCache.BazaarItems.TryGetValue(itemKey, out var bazaarPrice))
            return (long)BazaarPriceSelector.Select(bazaarPrice, useBuyOrderPrices: false);
        return 0;
    }

    private void AddInstasellEstimate(Sniper.Client.Model.PriceEstimate est, StringBuilder builder, DataContainer data)
    {
        if (est.Median <= 0)
            return; // probably not auctionable
        builder.Append(ListPriceRecommend.GetRecommendText(est, this));
    }

    internal static void AddKatUpgradeCost(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        if (!data.katUpgradeCost.TryGetValue((auction.Tag, auction.Tier), out var cost)
            || !int.TryParse(PetLevel.Match(auction.ItemName ?? "").Groups[1].Value, out var level) || level is < 1 or > 100)
            return;
        var totalCost = cost.Cost * (1 - level * 0.003);
        foreach (var (tag, amount) in new[] { (cost.Material, cost.Amount), (cost.Material2, cost.Amount2),
            (cost.Material3, cost.Amount3), (cost.Material4, cost.Amount4) })
        {
            if (string.IsNullOrEmpty(tag))
                continue;
            data.bazaarPrices.TryGetValue(tag, out var price);
            var unit = BazaarPriceSelector.Select(price, data.UseBuyOrderPrices);
            if (unit <= 0 || amount <= 0)
                return; // Avoid quoting a partial price.
            totalCost += amount * unit;
        }
        builder.Append($"{McColorCodes.GRAY}Kat Upgrade Cost: {McColorCodes.YELLOW}{FormatPriceShort(totalCost)}");
    }

    private void AddSpentOnAhFees(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        if (auction.FlatenedNBT == null || !auction.FlatenedNBT.TryGetValue("uid", out var uid))
        {
            builder.Append($"{McColorCodes.GRAY}Unable to track listing fees");
            return;
        }

        if (!data.itemListings.Contains(uid))
        {
            builder.Append($"{McColorCodes.GRAY}No listing attempts found");
            return;
        }
        var listing = data.itemListings[uid];
        var sum = listing.Where(l => l.requestingUserIsSeller && l.highest == 0).Sum(l => FlipInstance.GetListingFeeRate(l.StartingBid) * l.StartingBid / 100);
        var latest = listing.Where(l => l.requestingUserIsSeller && l.highest == 0).OrderByDescending(l => l.start).Select(l => l.start).FirstOrDefault();
        var formated = latest == default ? "never" : $"{FormatTime(DateTime.UtcNow - latest)} ago";
        builder.Append($"{McColorCodes.GRAY}Spent on listing: {McColorCodes.YELLOW}{FormatPriceShort(sum)}{McColorCodes.GRAY} Last attempt {McColorCodes.BLUE}{formated}");
    }

    private void AddEstimatedAhFee(Sniper.Client.Model.PriceEstimate price, StringBuilder builder)
    {
        var listPrice = ListPriceRecommend.Baseline(price).price;
        if (listPrice <= 0 || price.ItemKey == null)
            return; // no price or only a bazaar price, which comes without a key
        builder.Append($"{McColorCodes.GRAY}Est. listing fee: {McColorCodes.YELLOW}{FormatPriceShort(listPrice * FlipInstance.GetListingFeeRate(listPrice) / 100)}");
    }

    private void AddGemValue(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        var sum = 0L;
        foreach (var prop in auction.FlatenedNBT)
        {
            if (prop.Value != "PERFECT" && prop.Value != "FLAWLESS" && prop.Value != "FINE")
                continue;
            var key = mapper.GetItemKeyForGem(prop, auction.FlatenedNBT);
            if (data.bazaarPrices.TryGetValue(key, out var price))
                sum += (long)BazaarPriceSelector.Select(price, data.UseBuyOrderPrices);
        }
        if (sum == 0)
            return;
        builder.Append($"{McColorCodes.GRAY}Gems: {McColorCodes.YELLOW}{FormatNumber(sum)} ");
    }



    internal void AddEnchantCost(SaveAuction auction, StringBuilder builder, DataContainer data)
    {
        long enchantCost = EnchantCost(auction, data.bazaarPrices, data.UseBuyOrderPrices);
        builder.Append($"{McColorCodes.GRAY}Enchants: {McColorCodes.YELLOW}{FormatNumber(enchantCost)} ");
    }

    private long EnchantCost(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices, bool useBuyOrderPrices)
    {
        var enchants = auction.Enchantments;
        if (enchants == null || enchants.Count <= 0 || bazaarPrices == null)
            return 0;
        IEnumerable<(Enchantment e, long)> enchantValues = GetEnchantBreakdown(auction, bazaarPrices, useBuyOrderPrices);
        var enchantCost = enchantValues.Sum(e => e.Item2);
        if (enchantCost < 0)
            enchantCost = 0;
        return enchantCost;
    }

    /// <summary>
    /// Gets the enchantment cost breakdown for an auction item using sell order prices.
    /// </summary>
    /// <param name="auction">The auction whose enchantments to evaluate.</param>
    /// <param name="bazaarPrices">Current bazaar prices for enchantment materials.</param>
    /// <returns>An enumerable of enchantments paired with their estimated costs.</returns>
    public IEnumerable<(Enchantment e, long)> GetEnchantBreakdown(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices)
    {
        return GetEnchantBreakdown(auction, bazaarPrices, useBuyOrderPrices: false);
    }

    /// <summary>
    /// Gets the enchantment cost breakdown for an auction item, optionally using buy order prices.
    /// </summary>
    /// <param name="auction">The auction whose enchantments to evaluate.</param>
    /// <param name="bazaarPrices">Current bazaar prices for enchantment materials.</param>
    /// <param name="useBuyOrderPrices">If true, uses buy order prices (<see cref="ItemPrice.SellPrice"/>) instead of insta buy prices (<see cref="ItemPrice.BuyPrice"/>).</param>
    /// <returns>An enumerable of enchantments paired with their estimated costs.</returns>
    public IEnumerable<(Enchantment e, long)> GetEnchantBreakdown(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices, bool useBuyOrderPrices)
    {
        var enchants = auction.Enchantments;
        var lookup = GetEnchantPriceLookup(bazaarPrices, useBuyOrderPrices);
        var relevant = mapper.IrrelevantOn(auction.Tag).ToDictionary(a => a.Item1, a => a.level);
        var enchantValues = enchants.Where(e => !relevant.TryGetValue(e.Type, out var l) || l < e.Level)
                    .Select(e => (e, mapper.EnchantValue(e, auction.FlatenedNBT, lookup, auction.Tag)));
        return enchantValues;
    }

    private sealed class EnchantPriceLookups
    {
        public Dictionary<string, double> InstaBuy;
        public Dictionary<string, double> BuyOrder;
    }

    private static readonly ConditionalWeakTable<IDictionary<string, ItemPrice>, EnchantPriceLookups> enchantPriceLookups = new();

    /// <summary>
    /// Builds the price lookup the property mapper needs for enchant values.
    /// Immutable bazaar snapshots are shared by every item of every request, so the lookup is built once per snapshot instead of once per item.
    /// </summary>
    private static Dictionary<string, double> GetEnchantPriceLookup(IDictionary<string, ItemPrice> bazaarPrices, bool useBuyOrderPrices)
    {
        if (bazaarPrices is not ImmutableDictionary<string, ItemPrice>)
            return BuildEnchantPriceLookup(bazaarPrices, useBuyOrderPrices);
        var lookups = enchantPriceLookups.GetValue(bazaarPrices, _ => new EnchantPriceLookups());
        if (useBuyOrderPrices)
            return lookups.BuyOrder ??= BuildEnchantPriceLookup(bazaarPrices, true);
        return lookups.InstaBuy ??= BuildEnchantPriceLookup(bazaarPrices, false);
    }

    private static Dictionary<string, double> BuildEnchantPriceLookup(IDictionary<string, ItemPrice> bazaarPrices, bool useBuyOrderPrices)
    {
        var lookup = new Dictionary<string, double>(bazaarPrices.Count);
        foreach (var (key, price) in bazaarPrices)
            lookup[key] = BazaarPriceSelector.Select(price, useBuyOrderPrices);
        return lookup;
    }

    private void AddCraftcost(SaveAuction auction, DataContainer data, StringBuilder builder)
    {
        var craftPrice = data.allCrafts?.GetValueOrDefault(auction.Tag)?.CraftCost;
        if (data.inventory.Settings.BuyOrderPrices)
            craftPrice = data.allCrafts?.GetValueOrDefault(auction.Tag)?.BuyOrderCraftCost;
        if (craftPrice.HasValue)
        {
            if (craftPrice.Value >= int.MaxValue)
                builder.Append($"clean craft: unavailable ingredients ");
            else
                builder.Append($"{McColorCodes.GRAY}clean craft: {McColorCodes.YELLOW}{FormatNumber((long)craftPrice)} ");
        }
    }

    private void AddPricePaid(SaveAuction auction, Dictionary<string, (long, DateTime, string tag)> pricesPaid, StringBuilder builder)
    {
        if (auction.FlatenedNBT != null && auction.FlatenedNBT.ContainsKey("uid"))
        {
            var uid = auction.FlatenedNBT["uid"];
            if (!pricesPaid.ContainsKey(uid))
                return;

            builder.Append($"{McColorCodes.GRAY}Paid: {McColorCodes.YELLOW}{FormatNumber(pricesPaid[uid].Item1)}");
            if (pricesPaid[uid].Item2 < new DateTime(2029, 1, 1) && pricesPaid[uid].Item2 > new DateTime(2000, 1, 1))
                builder.Append($" {McColorCodes.DARK_GRAY}{FormatTime(DateTime.UtcNow - pricesPaid[uid].Item2)} ago");
            if (pricesPaid[uid].Item3 != null && pricesPaid[uid].Item3 != auction.Tag)
                builder.Append($" {McColorCodes.GRAY}(crafted)");
        }
    }

    /// <summary>
    /// Formats a <see cref="TimeSpan"/> into a human-readable string with days, hours, minutes, or seconds.
    /// </summary>
    /// <param name="timeSpan">The time span to format.</param>
    /// <returns>A formatted string like "1.5d", "2h", "30m", or "45s".</returns>
    public static string FormatTime(TimeSpan timeSpan)
    {
        var prefix = timeSpan.TotalSeconds < 0 ? "-" : "";
        timeSpan = timeSpan.Duration();
        if (timeSpan.TotalDays > 1.05)
            return $"{timeSpan.TotalDays.ToString("0.#")}d";
        if (timeSpan.TotalHours > 1)
            return $"{timeSpan.TotalHours.ToString("0.#")}h";
        if (timeSpan.TotalMinutes > 1)
            return $"{timeSpan.TotalMinutes.ToString("0.#")}m";
        return $"{prefix}{timeSpan.TotalSeconds.ToString("0.#")}s";
    }

    private void AddBazaarBuy(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices, StringBuilder builder)
    {
        AddBazaar(auction, bazaarPrices, builder, "Buy", (ItemPrice p) => p.BuyPrice);
    }

    private void AddBazaarSell(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices, StringBuilder builder)
    {
        AddBazaar(auction, bazaarPrices, builder, "Sell", (ItemPrice p) => p.SellPrice);
    }

    private void AddBazaar(SaveAuction auction, IDictionary<string, ItemPrice> bazaarPrices, StringBuilder builder, string word, Func<ItemPrice, double> priceGet)
    {
        var tag = GetBazaarTag(auction);
        if (bazaarPrices?.TryGetValue(tag, out var bazaarItem) ?? false)
        {
            var price = priceGet(bazaarItem);
            if (auction.Count > 1)
                builder.Append($"{McColorCodes.GRAY}{word}: {McColorCodes.GOLD}{FormatPriceShort(price * auction.Count)} ({FormatPriceShort(price)} each)");
            else
                builder.Append($"{McColorCodes.GRAY}{word}: {McColorCodes.GOLD}{FormatPriceShort(price)} ");
        }
    }

    private void AddVolume(SaveAuction auction, Sniper.Client.Model.PriceEstimate price, StringBuilder builder, DataContainer data)
    {
        if (data.bazaarPrices.TryGetValue(auction.Tag, out var bazaar) && bazaar.DailySellVolume > 0)
        {
            builder.Append($"{McColorCodes.GRAY}Vol: {McColorCodes.YELLOW}{FormatPriceShort(bazaar.DailySellVolume)}{McColorCodes.GRAY}/{McColorCodes.YELLOW}{FormatPriceShort(bazaar.DailyBuyVolume)}");
            return;
        }
        if (price.MedianKey == null)
        {
            return;
        }
        if (price != null && price.Median != 0)
            if (float.IsInfinity(price.Volume))
                logger.LogInformation($"Volume is infinity for {auction.Tag} {price.ItemKey}");
        builder.Append($"{McColorCodes.GRAY}Vol: {McColorCodes.YELLOW}{price.Volume.ToString("0.#")} ");
    }

    private void AddMedian(SaveAuction auction, Sniper.Client.Model.PriceEstimate price, StringBuilder builder)
    {
        if (price == null || price.Median == 0 || price.MedianKey == null)
        {
            return;
        }
        var prefix = price.ItemKey == price.MedianKey?.Replace("&comb", "") ? "" : "~";
        builder.Append($"{McColorCodes.GRAY}Med: {McColorCodes.AQUA}{prefix}{FormatNumber(price.Median)} ");
        if (auction.Count > 1)
        {
            builder.Append($"({FormatNumber((float)price.Median / auction.Count)} each)");
        }
    }

    private void AddLbin(SaveAuction auction, Sniper.Client.Model.PriceEstimate price, StringBuilder builder)
    {
        if ((price?.Lbin) == null || price.Lbin.Price == 0)
        {
            return;
        }
        var estimate = price.Lbin.Price;
        if (price.ItemKey == price.LbinKey)
            builder.Append($"{McColorCodes.GRAY}lbin: {McColorCodes.YELLOW}{FormatNumber(estimate)} ");
        else
        {
            if (auction.Count > 1)
            {
                // https://discord.com/channels/267680588666896385/1291015754564505672/1291382816424067094
                estimate = price.SLbin.Price * auction.Count;
            }
            var suffix = price.LbinKey?.EndsWith("+HV") == true ? "(higher value found)" : "(estimate, no match found)";
            builder.Append($"{McColorCodes.GRAY}lbin: ~{FormatNumber(estimate)} {McColorCodes.DARK_GRAY}{suffix}");
        }
        if (auction.Count <= 1)
        {
            return;
        }
        builder.Append($"({FormatNumber((float)estimate / auction.Count)} each)");
    }

    private static string GetBazaarTag(SaveAuction auction)
    {
        var tag = auction.Tag;
        if (tag == "ENCHANTED_BOOK" && auction.Enchantments.Count == 1)
        {
            var enchant = auction.Enchantments.First();
            tag = "ENCHANTMENT_" + enchant.Type.ToString().ToUpper() + '_' + enchant.Level;
        }
        if (tag == null)
            return string.Empty;
        return tag;
    }

    /// <summary>
    /// Generates mod-enhanced description strings for all items in the given inventory.
    /// </summary>
    /// <param name="inventory">The inventory data with user settings.</param>
    /// <returns>An enumerable of string arrays, each containing the description lines for one item.</returns>
    public async Task<IEnumerable<string[]>> GetDescriptions(InventoryDataWithSettings inventory)
    {
        var auctionRepresent = ConvertToAuctions(inventory);

        var allCraftsTask = craftsApi.GetAllAsync();
        List<Sniper.Client.Model.PriceEstimate> res = await GetPrices(auctionRepresent.Select(a => a.auction));
        var allCrafts = await allCraftsTask;

        var result = new List<string[]>();
        for (int i = 0; i < auctionRepresent.Count; i++)
        {
            var desc = auctionRepresent[i].desc;
            var auction = auctionRepresent[i].auction;
            var price = res[i];
            if (desc == null || price == null)
            {
                result.Add(null);
                continue;
            }
            if (desc.Count() == 0)
            {
                result.Add(new string[] { "{line:0}" });
                continue;
            }
            var craftPrice = allCrafts?.Where(c => auction != null && c.ItemId == auction.Tag && c.CraftCost > 0)?.FirstOrDefault()?.CraftCost;
            var newOne = desc.Select((l, i) =>
            {
                if (l.StartsWith("§7Ends in") || l.StartsWith("§7Seller"))
                    return $"{{line:{i + 1}}}";
                return l;
            }).Prepend("{line:0}");

            if (desc.LastOrDefault()?.EndsWith("Click to open!") ?? false)
                newOne = newOne.Append("this is the menu");
            else if (price.Volume == 0 && !craftPrice.HasValue)
                newOne = newOne.Append("no auction price data");
            else
            {
                if (price.Lbin.Price > 0)
                    newOne = newOne.Append($"lbin: {FormatNumber(price.Lbin.Price)}");
                if (price.Lbin.Price > 0)
                    newOne = newOne.Append($"Med: {FormatNumber(price.Median)} Vol: {price.Volume.ToString("0.#")}");
                if (craftPrice != null)
                    if (craftPrice.Value >= int.MaxValue)
                        newOne = newOne.Append($"craft: unavailable ingredients");
                    else
                        newOne = newOne.Append($"craft: {FormatNumber((long)craftPrice)}");
            }
            result.Add(newOne.ToArray());
        }
        return result;
    }

    /// <summary>
    /// Parses nbt data from inventory to auctions
    /// </summary>
    /// <param name="inventory"></param>
    /// <returns></returns>
    public List<(SaveAuction auction, string[] desc)> ConvertToAuctions(InventoryData inventory)
        => ParseInventory(inventory, keepItemTags: false).Auctions;

    private (List<(SaveAuction auction, string[] desc)> Auctions, NbtList ItemTags) ParseInventory(InventoryData inventory, bool keepItemTags)
    {
        if (inventory.JsonNbt != null && inventory.FullInventoryNbt != null)
        {
            throw new CoflnetException("invalid_inventory", "Please only provide `fullInventoryNbt` (hypixel api item bytes format, aka gzipped base64 encoded nbt) or `jsonNbt` (mineflayer or chattriggers json of full inventory)");
        }
        if (inventory.JsonNbt is object jsonNbt)
        {
            if (jsonNbt is JValue { Value: string jsonValue })
                jsonNbt = jsonValue;
            if (jsonNbt is string json)
                jsonNbt = JsonConvert.DeserializeObject(json);
            var slots = jsonNbt as JArray ?? (jsonNbt as JObject)?["slots"] as JContainer;
            if (slots != null)
                new NbtReadBudget().ChargeItems(slots.Count);
            return (new InventoryParser().Parse(jsonNbt)
                    .Select(a => (a, a?.Context?.GetValueOrDefault("lore")?.Split("\n") ?? new string[0])).ToList(), null);
        }
        var nbtString = inventory.FullInventoryNbt;
        if (inventory.ChestName == "Obsidian Chest")
        {
            Console.WriteLine("Obsidian Chest received: " + nbtString.Truncate(MaxLoggedChestNbtLength));
        }
        return ParseBinaryInventory(nbtString, new NbtReadBudget(), keepItemTags);
    }

    /// <summary>
    /// Parses a base64-encoded NBT string into a list of <see cref="SaveAuction"/> objects with their descriptions.
    /// </summary>
    /// <param name="nbtString">The base64-encoded NBT data containing item entries.</param>
    /// <returns>A list of tuples, each containing an auction and its description lines.</returns>
    public List<(SaveAuction auction, string[] desc)> GetAuctionsFromNbt(string nbtString)
    {
        return GetAuctionsFromNbt(nbtString, new NbtReadBudget());
    }

    /// <summary>
    /// Parses a base64-encoded NBT string and charges it to <paramref name="budget"/>, which can be shared by several calls.
    /// Throws a <see cref="CoflnetException"/> (nbt_too_large, invalid_nbt) when the budget is exceeded or the data is malformed.
    /// </summary>
    public List<(SaveAuction auction, string[] desc)> GetAuctionsFromNbt(string nbtString, NbtReadBudget budget)
        => ParseBinaryInventory(nbtString, budget, keepItemTags: false).Auctions;

    private static NbtList ReadItemTags(string encoded, NbtReadBudget budget)
    {
        var nbt = NBT.File(Convert.FromBase64String(encoded), budget);
        var items = nbt.RootTag.Get<NbtList>("i") ?? throw new CoflnetException("invalid_nbt", "The NBT data is malformed");
        budget.ChargeItems(items.Count);
        return items;
    }

    private (List<(SaveAuction auction, string[] desc)> Auctions, NbtList ItemTags) ParseBinaryInventory(string nbtString, NbtReadBudget budget, bool keepItemTags)
    {
        var tagsBefore = budget.RemainingTags;
        var items = ReadItemTags(nbtString, budget);
        // Flattened entries share the per-payload limit with the decoded tags.
        var derivedAllowed = NbtReadBudget.MaxTagsPerPayload - (tagsBefore - budget.RemainingTags);
        var failures = new NbtItemFailures();
        var auctionRepresent = new List<(SaveAuction auction, string[] desc)>(items.Count);
        long derived = 0;
        for (var index = 0; index < items.Count; index++)
        {
            var parsed = ParseNbtItemOrNull(items[index], index, failures, keepItemTags);
            auctionRepresent.Add(parsed);
            var entries = parsed.auction?.FlatenedNBT?.Count ?? 0;
            derived += entries;
            if (derived > derivedAllowed)
                throw new CoflnetException("nbt_too_large", "The NBT data exceeds the allowed size, tag count or nesting depth");
            budget.ChargeDerivedTags(entries);
        }
        failures.Log(logger, "auction", items.Count);
        return (auctionRepresent, keepItemTags ? items : null);
    }

    private (SaveAuction auction, string[] desc) ParseNbtItemOrNull(NbtTag item, int index, NbtItemFailures failures, bool keepItemTags)
    {
        try
        {
            return ParseNbtItem((NbtCompound)item, keepItemTags);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            failures.Add(e, index, item);
            return (null, new string[0]);
        }
    }

    private (SaveAuction auction, string[] desc) ParseNbtItem(NbtCompound compound, bool keepItemTags)
    {
        if (compound.Count == 0)
            return (null, new string[0]);
        string placeAuctionTag = null;
        if (NBT.ItemID(compound) == null)
        {
            // TODO: maybe parse "§aRabbit Dog§8 - §7[21§7] §aEmployee" and "§9Rabbit Cousin§8 - §7[75§7] §9Assistant"
            var name = NBT.GetName(compound);
            var typeId = compound?.Get<NbtString>("id").StringValue;
            if (typeId == "minecraft:black_stained_glass_pane" || name == null)
            {
                // empty slot in menu
                return (null, []);
            }
            if (typeId == "minecraft:arrow" && (name == "§aGo Back" || name == "Go Back"))
            {
                // this is the go back arrow of the menu, use it as marker
                return (new SaveAuction() { Tag = "GO_BACK", ItemName = "§aGo Back" }, new string[0]);
            }
            if (typeId == "minecraft:enchanted_book")
            {
                // continue for bazaar orders (they don't have an id) we create a virtual one
            }
            else if (name.EndsWith(" Essence"))
            {
                placeAuctionTag = name; // bazaar essence
            }
            else if (name.Contains(" Essence §8x"))
            { // dugeons essence (rward chest)
                var parts = name.Substring(2).Split(" Essence §8x");
                return (new() { Tag = "ESSENCE_" + parts.First().ToUpper(), Count = int.Parse(parts.Last().Replace(",", "")) }, NBT.GetLore(compound).ToArray());
            }
            else if (name == "§aOpen Reward Chest")
            {
                return (new() { Tag = "SKYBLOCK_CLAIM_CHEST" }, NBT.GetLore(compound).ToArray());
            }
            else if (name?.EndsWith("Scaffolding") ?? false)
            {
                return (new SaveAuction() { Tag = "SKYBLOCK_MENU", ItemName = name }, new string[0]);
            }
            else if (name == "§aFlip Order")
            {
                return (null, NBT.GetLore(compound).ToArray());
            }
            else if (name.EndsWith(" Shard"))
            {
                if (TryGetShardTagFromName(name, out var tag))
                    return (new SaveAuction() { Tag = tag, ItemName = name }, NBT.GetLore(compound).ToArray());
            }
            else if (!name?.StartsWith("§8Quiver ") ?? true) // special variats are §8Quiver Flint Arrow
                return (null, string.IsNullOrWhiteSpace(name) ? [] : NBT.GetLore(compound).ToArray()); // skip all items without id
            else
                // quiver arrow when selected a bow
                return (new SaveAuction() { Tag = "SKYBLOCK_MENU", ItemName = "§8Quiver Arrow" }, new string[0]);
        }
        if (NBT.GetName(compound) == null)
            return (null, []); // hidden gui decoration with an id but no name (hide_tooltip)
        var auction = new SaveAuction();
        auction.Context = new Dictionary<string, string>();
        // FillFromTag rewrites ExtraAttributes. Keep the decoded slot intact for PlayerState.
        NBT.FillFromTag(auction, keepItemTags ? (NbtCompound)compound.Clone() : compound, true);
        if (auction.ItemName == "§a§lYour Score Summary")
        {
            // dungeon completion menu
            return (new SaveAuction() { Tag = "SKYBLOCK_MENU", ItemName = "Dungeons" }, new string[0]);
        }
        if (placeAuctionTag != null)
            auction.Tag = "ESSENCE_" + EssenceNameCleanup.Replace(placeAuctionTag, "").ToUpper();

        if (auction.Tag == "ATTRIBUTE_SHARD")
        {
            // this is a new attribute shard, we need to set the tag
            if (TryGetShardTagFromName(auction.ItemName, out var tag))
                auction.Tag = tag;
        }
        if (auction.Tier == Tier.UNKNOWN && (auction.Tag?.StartsWith("PET_") ?? false))
        {
            var tier = auction.FlatenedNBT.Where(kv => kv.Key == "tier").Select(kv => kv.Value).FirstOrDefault();
            if (tier != default && Enum.TryParse<Tier>(tier, true, out var parsedTier))
                auction.Tier = parsedTier;
        }
        var desc = NBT.GetLore(compound);
        return (auction, desc.ToArray());
    }

    /// <summary>
    /// Attempts to resolve a shard item tag from its display name using fuzzy matching.
    /// </summary>
    /// <param name="name">The display name of the shard.</param>
    /// <param name="tag">When this method returns, contains the resolved shard tag if found; otherwise, null.</param>
    /// <returns>true if a matching shard tag was found; otherwise, false.</returns>
    public static bool TryGetShardTagFromName(string name, out string tag)
    {
        if (TryGetExactShardTagFromName(name, out tag))
            return true;
        var clearedname = ShardNameCleanup.Replace(name, "");
        ExpectedFailureLog.Shared.Log(ExpectedFailureLog.ShardName, () => $"unknown shard name {name}, {clearedname}");
        // only a distance below MaxShardNameDistance is accepted, so names that much longer than every key can't match
        if (clearedname.Length > Constants.ShardNames.Keys.Max(k => k.Length) + MaxShardNameDistance - 1)
        {
            ExpectedFailureLog.Shared.Log(ExpectedFailureLog.ShardName, () => $"unknown shard name {name}, not using it");
            tag = null;
            return false;
        }
        var closestDistance = Constants.ShardNames
            .Select(s => (s, Distance: Fastenshtein.Levenshtein.Distance(clearedname.Replace(' ', '_'), s.Key)))
            .OrderBy(x => x.Distance)
            .FirstOrDefault();
        if (closestDistance.Distance < MaxShardNameDistance)
        {
            var matched = "SHARD_" + closestDistance.s.Value.ToUpper();
            tag = matched;
            ExpectedFailureLog.Shared.Log(ExpectedFailureLog.ShardName, () => $"using closest shard name {matched} for {name}");
            return true;
        }
        ExpectedFailureLog.Shared.Log(ExpectedFailureLog.ShardName, () => $"unknown shard name {name}, not using it");
        tag = null;
        return false;
    }

    private const int MaxShardNameDistance = 3;

    /// <summary>
    /// Resolves a shard tag from its display name only when the name is known exactly (shard name mapping or bazaar product), never by fuzzy matching.
    /// </summary>
    /// <param name="name">The display name of the shard.</param>
    /// <param name="tag">When this method returns, contains the resolved shard tag if found; otherwise, null.</param>
    /// <returns>true if the name matched exactly; otherwise, false.</returns>
    public static bool TryGetExactShardTagFromName(string name, out string tag)
    {
        var clearedname = ShardNameCleanup.Replace(name, "");
        if (Constants.ShardNames.TryGetValue(clearedname, out var shardTag))
            tag = "SHARD_" + shardTag.ToUpper();
        else if (automaticBazaarShardTags.Contains("SHARD_" + clearedname.Replace(' ', '_')))
            tag = "SHARD_" + clearedname.Replace(' ', '_').ToUpperInvariant();
        else
        {
            tag = null;
            return false;
        }
        return true;
    }

    internal static void UpdateBazaarShardTags(IEnumerable<string> productIds)
    {
        var mappedTags = Constants.ShardNames.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        automaticBazaarShardTags = productIds
            .Where(id => id?.StartsWith("SHARD_", StringComparison.OrdinalIgnoreCase) == true
                && !mappedTags.Contains(id["SHARD_".Length..]))
            .ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Retrieves price estimates for a collection of auctions from the sniper service.
    /// </summary>
    /// <param name="auctionRepresent">The auctions to get price estimates for.</param>
    /// <param name="includeAi">If true, includes AI-based price estimates.</param>
    /// <returns>A list of <see cref="Sniper.Client.Model.PriceEstimate"/> for the given auctions.</returns>
    public async Task<List<Sniper.Client.Model.PriceEstimate>> GetPrices(IEnumerable<SaveAuction> auctionRepresent, bool includeAi = false)
    {
        var auctions = auctionRepresent.ToList();
        using var activity = ActivitySource.StartActivity("sniper.prices", ActivityKind.Client);
        activity?.SetTag("sniper.auction_count", auctions.Count);
        activity?.SetTag("sniper.include_ai", includeAi);
        using var timeout = new CancellationTokenSource(sniperTimeout);
        try
        {
            return await sniperClient.GetInventoryPrices(auctions, includeAi).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            activity?.SetStatus(ActivityStatusCode.Error, "timeout");
            activity?.SetTag("sniper.fallback", "timeout");
            logger.LogWarning("Sniper lookup for {Count} items timed out after {TimeoutMs}ms", auctions.Count, sniperTimeout.TotalMilliseconds);
            return Enumerable.Repeat<Sniper.Client.Model.PriceEstimate>(null, auctions.Count).ToList();
        }
    }

    /// <summary>
    /// Formats a numeric price into a human-readable string with thousand separators.
    /// </summary>
    /// <param name="price">The price value to format.</param>
    /// <returns>A formatted string with one decimal place for values under 1000, or no decimals otherwise.</returns>
    public string FormatNumber(double price)
    {
        if (price < 1_000)
            return string.Format(CultureInfo.InvariantCulture, "{0:n1}", price);
        return string.Format(CultureInfo.InvariantCulture, "{0:n0}", price);
    }

    /// <summary>
    /// Extracts the "Buy it now" price from a set of item description lines.
    /// </summary>
    /// <param name="desc">The item description lines to search.</param>
    /// <returns>The BIN price in coins, or 0 if not found.</returns>
    public long GetAuctionPrice(IEnumerable<string> desc)
    {
        return desc.Where(x => x.StartsWith(McColorCodes.GRAY + "Buy it now: §"))
                        .Select(x => long.Parse(x["xxBuy it now: §a".Length..].Replace(" coins", "").Replace(",", ""), NumberStyles.AllowThousands, CultureInfo.InvariantCulture)).FirstOrDefault();
    }

    /// <summary>
    /// By RenniePet on Stackoverflow
    /// https://stackoverflow.com/a/30181106
    /// </summary>
    /// <param name="num"></param>
    /// <returns></returns>
    public static string FormatPriceShort(double num)
    {
        if (num == 0) // there was an issue with flips attempting to be devided by 0
            return "0";
        var minusPrefix = num < 0 ? "-" : "";
        num = Math.Abs(num);
        // Ensure number has max 3 significant digits (no rounding up can happen)
        long i = (long)Math.Pow(10, (long)Math.Max(0, Math.Log10(num) - 2));
        num = num / i * i;

        if (num >= 1000000000)
            return Format(1000000000D, "B");
        if (num > 1000000 - 1)
            return Format(1000000D, "M");
        if (num > 999)
            return Format(1000D, "K");

        return Format(1D, "");

        string Format(double devider, string suffix)
        {
            return minusPrefix + (num / devider).ToString("0.##", CultureInfo.InvariantCulture) + suffix;
        }
    }

    /// <summary>
    /// Orderly dispose subscriptions
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        settingsCache.Compact(1);
        settingsCache.Dispose();
        instanceCache.Dispose();
    }
}
