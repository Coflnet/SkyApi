using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Core;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using Coflnet.Sky.Bazaar.Flipper.Client.Model;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Crafts.Client.Model;
using Coflnet.Sky.Api.Services.Mod;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>Represents a bazaar info.</summary>
public class BazaarInfo : ICustomModifier
{
    // Kept as the documented key existing users already have in loreDisableInfoIn (from clicking the
    // old disable "x") instead of the auto-generated type name. ModDescriptionService handles the
    // skip + disable-button stamping centrally from this name.
    /// <summary>Gets the disable info name.</summary>
    public string DisableInfoName => "bazaar";

    private const string PurseLoadKey = "bazaarInfoPurse";
    private const string PendingLoadKey = "pendingBzSearch";
    private const string GoalPanelLoadKey = "goalPanel";
    private const string AdvisorPanelLoadKey = "advisorPanel";

    /// <summary>A craft candidate ranked by profit, carrying the adjusted sell price used for display.</summary>
    internal record CraftCandidate(ProfitableCraft Craft, double SellPrice, long Profit);

    /// <summary>
    /// Selects the top affordable crafts ranked by profit. Filters out crafts the player's purse
    /// cannot cover (when <paramref name="purse"/> is given) before applying the tier skip/take, so
    /// both premium and free tiers still see up to 3 rows out of the entries they can actually afford.
    /// </summary>
    internal static List<CraftCandidate> SelectCrafts(IEnumerable<ProfitableCraft> crafts, ISet<string> bazaarItems, long? purse, int skip)
    {
        return crafts
                .Where(c => c.CraftCost > 0 && bazaarItems.Contains(c.ItemId) && c.Type == "crafting")
                .Select(c => new CraftCandidate(c, c.SellPrice - 1, (long)(c.SellPrice * 0.99 - c.CraftCost - 1)))
                .Where(c => c.Profit > 0)
                .Where(c => purse == null || c.Craft.CraftCost <= purse)
                .OrderByDescending(c => c.Profit)
                .Skip(skip)
                .Take(3)
                .ToList();
    }

    /// <summary>
    /// Selects the top affordable bazaar flips ranked by profit per hour. A flip is only affordable if
    /// the player can afford at least one unit at the buy-order price (<see cref="BazaarFlip.SellPrice"/>).
    /// </summary>
    internal static List<BazaarFlip> SelectFlips(IEnumerable<BazaarFlip> flips, long? purse, int skip)
    {
        return flips
            .Where(f => purse == null || f.SellPrice <= purse)
            .OrderByDescending(f => f.ProfitPerHour)
            .Skip(skip)
            .Take(3)
            .ToList();
    }

    /// <summary>
    /// The tier rule shared by the crafts and flips lists: premium tiers with a non-expired
    /// subscription see the top 3 entries (skip 0), everyone else sees entries ranked 4-6 (skip 3).
    /// </summary>
    internal static int TierSkip(AccountInfo accountInfo)
        => accountInfo.Tier >= AccountTier.STARTER_PREMIUM && accountInfo.ExpiresAt > DateTime.UtcNow ? 0 : 3;

    /// <inheritdoc/>
    /// <remarks>Both the crafts and flips lists are filtered to what the player's purse can afford
    /// (via <see cref="PurseLoadKey"/>) before the tier skip/take is applied.</remarks>
    public void Apply(DataContainer data)
    {
        if (data.inventory.Version < 3)
            return; // not supported
        var bazaarItems = data.bazaarPrices.Keys.ToHashSet();
        var skip = TierSkip(data.accountInfo);
        long? purse = null;
        if (data.Loaded != null && data.Loaded.TryGetValue(PurseLoadKey, out var purseTask)
            && long.TryParse(purseTask.Result, out var parsedPurse) && parsedPurse > 0)
            purse = parsedPurse;
        var topCrafts = SelectCrafts(data.allCrafts.Values, bazaarItems, purse, skip);

        var display = new List<DescModification>();
        data.mods.Add(display);
        AddAdvisorPanel(data, display);
        if (topCrafts.Count > 0)
            display.Add(new LoreBuilder().AddText($"{McColorCodes.GOLD}SkyC{McColorCodes.AQUA}ofl {McColorCodes.GRAY}● §7Top Bazaar Crafts:  ").BuildLine());
        foreach (var craft in topCrafts)
        {
            var line = new StringBuilder();
            line.Append("§a● §6");
            line.Append(craft.Craft.ItemName.Truncate(22));
            line.Append(" " + McColorCodes.RED);
            line.Append(FormatCoins((long)craft.Craft.CraftCost));
            line.Append(craft.Craft.ItemName.Length > 22 ? "§7>§6" : "§7 -> §6");
            line.Append(FormatCoins((long)craft.SellPrice));
            var builder = CreateCraftLore(line.ToString(), craft.Craft.ItemName, craft.Profit, $"/recipe {craft.Craft.ItemName}", craft.SellPrice);
            display.Add(new(builder.Build()));
        }
        display.Add(new(new LoreBuilder().AddText("_", "You can also drag this text by holding right click", "/cofl bazaarsearch obsidian").Build()));

        var bazaarFlips = data.Loaded[nameof(BazaarInfo)].Result;
        var deserializedFlips = Newtonsoft.Json.JsonConvert.DeserializeObject<List<BazaarFlip>>(bazaarFlips);
        Console.WriteLine($"Got {deserializedFlips.Count} bazaar flips from bazaarflipper {bazaarFlips.Truncate(20)}");
        var biggestSpreads = SelectFlips(deserializedFlips, purse, skip);
        if (biggestSpreads.Count > 0)
            display.Add(new($"{McColorCodes.GOLD}SkyC{McColorCodes.AQUA}ofl {McColorCodes.GRAY}● §7Best flips on avg:"));
        foreach (var spread in biggestSpreads)
        {
            var name = BazaarUtils.GetSearchValue(spread.ItemTag, data.itemTagToName.GetValueOrDefault(spread.ItemTag) ?? spread.ItemTag);
            var line = new StringBuilder();
            line.Append("§a● §6");
            line.Append(name.Truncate(22));
            line.Append(" " + McColorCodes.RED);
            line.Append(FormatCoins((long)spread.SellPrice));
            line.Append(name.Length > 22 ? "§7>§6" : "§7 -> §6");
            line.Append(FormatCoins((long)spread.BuyPrice));
            var command = data.inventory.Settings.NoCookie ? $"/cofl bazaarsearch {name}" : $"/bz {name}";
            var builder = new LoreBuilder()
                .AddText(line.ToString(), $"Click to view {McColorCodes.AQUA}{name}", command);
            display.Add(new(builder.Build()));
        }

        var bookmarks = data.inventory.Settings.BazaarBookmarks;
        if (bookmarks != null && bookmarks.Count > 0)
        {
            display.Add(new($"{McColorCodes.GOLD}SkyC{McColorCodes.AQUA}ofl {McColorCodes.GRAY}● §7Bookmarked items:"));
            foreach (var tag in bookmarks)
            {
                var name = BazaarUtils.GetSearchValue(tag, data.itemTagToName.GetValueOrDefault(tag) ?? tag);
                var line = new StringBuilder();
                line.Append("§a● §6");
                line.Append(name.Truncate(22));
                if (data.bazaarPrices.TryGetValue(tag, out var price))
                {
                    line.Append(" " + McColorCodes.RED);
                    line.Append(FormatCoins((long)price.SellPrice));
                    line.Append(name.Length > 22 ? "§7>§6" : "§7 -> §6");
                    line.Append(FormatCoins((long)price.BuyPrice));
                }
                var command = data.inventory.Settings.NoCookie ? $"/cofl bazaarsearch {name}" : $"/bz {name}";
                var builder = new LoreBuilder()
                    .AddText(line.ToString(), $"Click to view {McColorCodes.AQUA}{name}\n{McColorCodes.GRAY}Manage bookmarks on the bazaar item page", command);
                display.Add(new(builder.Build()));
            }
        }

        AddPendingSearches(data, display);
        AddPanel(data, display, GoalPanelLoadKey, "For your goal:");
    }

    private static void AddPanel(DataContainer data, List<DescModification> display, string loadKey, string header)
    {
        if (!TryGetLoaded(data, loadKey, out var json))
            return;
        AddEntries(display, JsonConvert.DeserializeObject<GoalPanelData>(json), header);
    }

    private static void AddAdvisorPanel(DataContainer data, List<DescModification> display)
    {
        if (!TryGetLoaded(data, AdvisorPanelLoadKey, out var json))
            return;
        var loaded = JsonConvert.DeserializeObject<AdvisorPanelLoad>(json);
        var hasCookie = BoosterCookieService.HasCookie(data.inventory?.Settings, loaded.Cookie);
        AddEntries(display, BuildAdvisorPanel(loaded.Purchases, hasCookie), "For your advisor task:");
    }

    private static bool TryGetLoaded(DataContainer data, string loadKey, out string json)
    {
        json = null;
        if (data.Loaded == null || !data.Loaded.TryGetValue(loadKey, out var panelTask) || panelTask.Result is not { Length: > 0 } result)
            return false;
        json = result;
        return true;
    }

    private static void AddEntries(List<DescModification> display, GoalPanelData panel, string header)
    {
        if (panel?.Entries == null || panel.Entries.Count == 0)
            return;
        display.Add(new($"{McColorCodes.GRAY}{header}"));
        if (!string.IsNullOrEmpty(panel.FirstAuctionName))
            display.Add(new($"{McColorCodes.YELLOW}First buy {panel.FirstAuctionName} on the auction house"));
        foreach (var entry in panel.Entries)
        {
            var label = entry.Amount > 0 ? $"order {entry.Amount}x {entry.Name.Truncate(22)}" : $"search {entry.Name.Truncate(22)}";
            var hover = entry.Amount > 0 ? "Click to set the amount and open the bazaar page" : "Click to search it in the bazaar";
            display.Add(new(new LoreBuilder().AddText($"§a● §6{label}", hover, entry.Command).Build()));
        }
    }

    private static void AddPendingSearches(DataContainer data, List<DescModification> display)
    {
        if (data.Loaded == null || !data.Loaded.TryGetValue(PendingLoadKey, out var pendingTask)
            || pendingTask.Result is not { Length: > 0 } json)
            return;
        var pending = JsonConvert.DeserializeObject<List<PendingBazaarSearch>>(json);
        if (pending == null || pending.Count == 0)
            return;
        display.Add(new($"{McColorCodes.GRAY}Pending searches:"));
        foreach (var search in pending)
        {
            var builder = new LoreBuilder()
                .AddText($"§a● §6{search.Name.Truncate(22)}", $"Click to search {search.Name} in the bazaar", $"/cofl bazaarsearch {search.Name}");
            display.Add(new(builder.Build()));
        }
    }

    // add these helper methods to the class
    private LoreBuilder CreateCraftLore(string rawLine, string itemName, long profit, string command, double sellPrice)
    {
        var hover = $"Click to view craft of {itemName}\nestimated profit {FormatCoins(profit)}{McColorCodes.GRAY}, sellorder at {McColorCodes.GOLD}{FormatCoins((long)(sellPrice - 0.1))}";
        return new LoreBuilder().AddText(rawLine, hover, command);
    }

    private string FormatCoins(long coins)
    {
        if (coins >= 1_000_000_000)
            return $"{coins / 1_000_000_000.0:F1}B";
        if (coins >= 1_000_000)
            return $"{coins / 1_000_000.0:F1}M";
        if (coins >= 1_000)
            return $"{coins / 1_000.0:F1}K";
        return coins.ToString();
    }

    /// <inheritdoc/>
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        if (!string.IsNullOrWhiteSpace(preRequest.mcName))
            preRequest.ToLoad[PurseLoadKey] = InstantBuyMaxAmount.LoadPurse(preRequest.mcName);
        if (preRequest.userId != null)
            preRequest.ToLoad[PendingLoadKey] = LoadPending(preRequest);
        if (preRequest.userId != null && !string.IsNullOrWhiteSpace(preRequest.mcName))
            preRequest.ToLoad[GoalPanelLoadKey] = LoadGoalPanel(preRequest);
        if (!string.IsNullOrWhiteSpace(preRequest.mcName))
            preRequest.ToLoad[AdvisorPanelLoadKey] = LoadAdvisorPanel(preRequest);
        preRequest.ToLoad[nameof(BazaarInfo)] = Task.Run(async () =>
        {
            try
            {
                var bazaarFlipper = DiHandler.GetService<IBazaarFlipperApi>();
                var data = await bazaarFlipper.FlipsGetWithHttpInfoAsync();
                return data.RawContent;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error fetching bazaar flips: " + ex);
                return "[]";
            }
        });
    }

    /// <summary>What the preload hands to <see cref="Apply"/>: the cookie decision needs the settings only known there.</summary>
    internal class AdvisorPanelLoad
    {
        /// <summary>Open purchases of the task</summary>
        public List<PlayerState.Client.Model.StepPurchase> Purchases { get; set; } = new();
        /// <summary>Booster cookie state</summary>
        public CookieState Cookie { get; set; }
    }

    /// <summary>
    /// The advisor's open bazaar purchases as goal panel entries (same order command as the goal flow). Without an
    /// amount there is nothing to prefill, the entry only opens the bazaar search.
    /// </summary>
    internal static GoalPanelData BuildAdvisorPanel(IEnumerable<PlayerState.Client.Model.StepPurchase> purchases, bool hasCookie)
    {
        var panel = new GoalPanelData();
        foreach (var purchase in purchases.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
        {
            var search = BazaarUtils.GetSearchValue(purchase.Tag, purchase.Name);
            panel.Entries.Add(new GoalPanelEntry
            {
                Name = purchase.Name,
                Amount = purchase.Amount ?? 0,
                Command = OrderCommand(purchase.Amount, search, hasCookie)
            });
        }
        return panel;
    }

    private static string OrderCommand(int? amount, string search, bool hasCookie)
        => amount is not > 0 ? $"/cofl bazaarsearch {search}"
            : hasCookie ? $"/cofl bzorder {amount} {search}" : $"/cofl bzorder search {amount} {search}";

    private static async Task<string> LoadAdvisorPanel(ModDescriptionService.PreRequestContainer preRequest)
    {
        try
        {
            var userId = await AdvisorAccess.WithTimeout(preRequest.userId, TimeSpan.FromSeconds(3));
            var account = await AdvisorAccess.WithTimeout(preRequest.accountInfo, TimeSpan.FromSeconds(1));
            if (!AdvisorAccess.IsPremPlus(account))
                return "";
            var open = await DiHandler.GetService<IAdvisorPurchases>().GetOpen(userId, preRequest.mcName, "bazaar");
            if (open.Purchases.Count == 0)
                return "";
            return JsonConvert.SerializeObject(new AdvisorPanelLoad { Purchases = open.Purchases.ToList(), Cookie = open.Cookie });
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error loading advisor panel: " + ex.Message);
            return "";
        }
    }

    private static async Task<string> LoadGoalPanel(ModDescriptionService.PreRequestContainer preRequest)
    {
        try
        {
            var idTask = preRequest.userId;
            if (await Task.WhenAny(idTask, Task.Delay(TimeSpan.FromSeconds(3))) != idTask)
                return "";
            var userId = await idTask;
            if (string.IsNullOrEmpty(userId))
                return "";
            var service = DiHandler.GetService<GoalService>();
            await service.EnsureLoaded(userId, preRequest.mcName);
            return JsonConvert.SerializeObject(service.GetPanel(preRequest.mcName));
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error loading goal panel: " + ex);
            return "";
        }
    }

    private static async Task<string> LoadPending(ModDescriptionService.PreRequestContainer preRequest)
    {
        try
        {
            var idTask = preRequest.userId;
            if (await Task.WhenAny(idTask, Task.Delay(TimeSpan.FromSeconds(3))) != idTask)
                return "[]";
            var userId = await idTask;
            if (string.IsNullOrEmpty(userId))
                return "[]";
            var service = DiHandler.GetService<IPendingBazaarSearchService>();
            var pending = await service.Get(userId);
            var chestName = preRequest.inventory?.ChestName;
            if (!string.IsNullOrEmpty(chestName)
                && pending.Any(p => chestName.Contains(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                _ = service.RemoveMatching(userId, chestName).ContinueWith(t => Console.WriteLine("Failed to remove pending bazaar search " + t.Exception),
                    TaskContinuationOptions.OnlyOnFaulted);
                pending = pending.Where(p => !chestName.Contains(p.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return JsonConvert.SerializeObject(pending);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error loading pending bazaar searches: " + ex);
            return "[]";
        }
    }
}
