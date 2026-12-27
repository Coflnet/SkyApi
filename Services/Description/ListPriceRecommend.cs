using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.FlipTracker.Client.Api;
using Coflnet.Sky.ModCommands.Client.Api;
using Coflnet.Sky.Sniper.Client.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>Represents a list price recommend.</summary>
public class ListPriceRecommend : ICustomModifier
{
    /// <inheritdoc/>
    public void Apply(DataContainer data)
    {
        var currentListPrice = data.Items[31]?.ItemName;
        var currentPrice = 0L;
        if (!string.IsNullOrEmpty(currentListPrice))
        {
            // Example input: "§fItem price: §65,000,000,000 coins"
            // Remove Minecraft color codes (e.g. "§f") then extract the first numeric group (with commas)
            var cleaned = System.Text.RegularExpressions.Regex.Replace(currentListPrice, "§.", "");
            var m = System.Text.RegularExpressions.Regex.Match(cleaned, @"([\d,]+)");
            if (m.Success)
            {
                var digits = m.Groups[1].Value.Replace(",", "");
                if (!long.TryParse(digits, out currentPrice))
                {
                    currentPrice = 0L;
                }
            }
        }

        string text = GetRecommendText(data.PriceEst[13], data.modService);
        data.mods[31].Insert(0, new DescModification(DescModification.ModType.INSERT, 1, text));


        var priceEst = data.PriceEst[13];
        if (priceEst == null)
            return;
        var (baseline, priceSource) = Baseline(priceEst);
        var hasAiValue = priceSource == AiSource;
        if (baseline == 0)
            return;
        var suggestedPrice = baseline;
        var priceInfo = JsonConvert.DeserializeObject<PriceInfo>(data.Loaded[nameof(ListPriceRecommend)].Result);
        // Recommended is null whenever the item wasn't sent as flip to the player, which is the common case
        var hasFlipEstimate = priceInfo.Recommended > 0 && !priceInfo.WasListedBefore
            && !priceInfo.WasChanged && IsEstimateOfThisItem(priceInfo, data);

        if (priceEst.Volume <= 0.5 && !hasFlipEstimate && !hasAiValue)
        {
            data.mods.Add([
                new DescModification("Looks like this is not sold often"),
                new DescModification("SkyCofl won't fill in a price"),
                new DescModification($"{McColorCodes.GRAY}Estimated value: {McColorCodes.WHITE}" + ModDescriptionService.FormatPriceShort(priceEst.Median)),
            ]);
            return;
        }
        if (!hasFlipEstimate && !hasAiValue && priceEst.MedianKey?.Replace("&comb", "") != priceEst.ItemKey)
        {
            data.mods.Add([
                new DescModification("item has too few similar sales"),
                new DescModification("so we can't give you a price suggestion."),
                new DescModification($"{McColorCodes.GRAY}Estimated value: {McColorCodes.WHITE}" + ModDescriptionService.FormatPriceShort(priceEst.Median)),
            ]);
            return;
        }

        if (currentPrice / 10 > suggestedPrice)
        {
            data.mods.Add([
                new ($"{McColorCodes.RED}The current list price is"),
                new ($"{McColorCodes.RED}way above the estimated value{McColorCodes.OBFUSCATED}!{McColorCodes.RESET}"),
                new ("Double check to don't overpay fees!"),
                new ($"{McColorCodes.GRAY}SkyCofl value estimate is: {McColorCodes.WHITE}" + ModDescriptionService.FormatPriceShort(suggestedPrice)),
            ]);
            return;
        }

        var lbin = priceEst.Lbin?.Price ?? 0;
        var quickPrice = priceEst.Lbin == null ? 0 : (long)SniperClient.InstaSellPrice(priceEst).Item1;
        if (data.inventory.Settings.PreferLbinInSuggestions && lbin > 0)
        {
            priceSource = "lbin (as configured)";
            suggestedPrice = lbin;
        }
        if (hasFlipEstimate)
        {
            suggestedPrice = priceInfo.Recommended.Value;
            priceSource = "Flip estimate";
            // never above the estimate, the user may have capped it
            if (priceInfo.IsFinderEstimate && baseline < suggestedPrice && (hasAiValue || priceEst.Volume > 0.5 && priceEst.MedianKey?.Replace("&comb", "") == priceEst.ItemKey))
            {
                // the estimate is from the time of purchase, only follow the market half way as it may recover until the item sells
                suggestedPrice = (suggestedPrice + baseline) / 2;
                priceSource = "Flip estimate and current market";
            }
        }
        else if (priceInfo.LastListings.Count > 0)
        {
            suggestedPrice = priceInfo.LastListings.First();
            priceSource = McColorCodes.GREEN + "last listings of item";
        }
        else if (lbin > baseline && priceEst.LbinKey == priceEst.ItemKey
            && priceEst.Volume > 3 && (priceEst.Volatility < 10 || priceEst.Volatility < 30 && priceEst.Volume > 15)
            && !data.inventory.Settings.PreferLbinInSuggestions)
        {
            suggestedPrice = (long)(lbin * 0.995);
            priceSource = "matching lbin";
        }
        else if (priceSource == "median" && quickPrice > suggestedPrice)
        {
            // the median lags behind when prices rise, don't suggest less than what it should sell for quickly
            suggestedPrice = baseline = quickPrice;
            priceSource = "instasell (lbin)";
        }

        if (data.inventory.Settings.SuggestQuicksell && quickPrice > 0)
            suggestedPrice = Math.Min(suggestedPrice, quickPrice);

        var generalSellTime = TimeSpan.FromMinutes(priceEst.AvgSellTime);
        if (suggestedPrice > baseline)
            generalSellTime = generalSellTime.Multiply(2) + TimeSpan.FromMinutes(20);
        else if (suggestedPrice < baseline)
            generalSellTime = generalSellTime.Divide(1.2);
        var list = new List<DescModification>
        {
            new(McColorCodes.GREEN + "For this item, SkyCofl has a price" + McColorCodes.RESET),
            new($"{McColorCodes.GRAY}Est. time to sell: " + ModDescriptionService.FormatTime(generalSellTime)),
        };
        if (data.inventory.Settings.SuggestQuicksell)
        {
            list.Add(new($"{McColorCodes.YELLOW}Quicksell enabled"));
            list.Add(new($"{McColorCodes.GRAY}/cofl set suggestQuicksell false, to disable"));
        }
        else if (priceInfo.WasListedBefore)
        {
            list.Add(new($"{McColorCodes.GRAY}Seems like you are relisting an item"));
            list.Add(new($"{McColorCodes.GRAY}to sell it quickly you could enable quicksell: "));
            list.Add(new($"{McColorCodes.GRAY}/cofl set suggestQuicksell true"));
        }
        if (data.inventory.Settings.DisableSuggestions)
        {
            list.Add(new DescModification("Suggested price: " + ModDescriptionService.FormatPriceShort(suggestedPrice)));
            list.Add(new DescModification(McColorCodes.DARK_GRAY + "Enable automatic filling with"));
            list.Add(new DescModification("/cofl set noSuggest false"));
        }
        else
        {
            list.Add(new("We will fill in the price"));
            list.Add(new($"Based on: {McColorCodes.WHITE}{priceSource}{McColorCodes.GRAY}"));
            list.Add(
                new(DescModification.ModType.SUGGEST, 0, "starting bid: " + (priceSource.Contains("lbin") ? suggestedPrice - 1 : ModDescriptionService.FormatPriceShort(suggestedPrice - 1).ToLower())));
            list.Add(new DescModification(McColorCodes.DARK_GRAY + "Disable suggestions with"));
            list.Add(new DescModification("/cofl s noSuggest true"));
        }
        var hasAnyGems = data.auctionRepresent[13].auction.FlatenedNBT.Any(n => n.Value == "PERFECT" || n.Value == "FLAWLESS");
        if (hasAnyGems)
        {
            list.Add(new DescModification(McColorCodes.RED + "You should remove gems before selling!"));
            list.Add(new DescModification("People underpay for applied gems"));
        }
        DiHandler.GetService<ILogger<ListPriceRecommend>>().LogInformation("For {itemUuid} sending suggestion text {text}",
            data.auctionRepresent[13].auction.FlatenedNBT.GetValueOrDefault("uuid"), string.Join(", ", list.Select(l => l.Value)));
        data.mods.Add(list);
    }

    private const string AiSource = "AI finder";

    /// <summary>The AI finder estimate when available, the median otherwise.</summary>
    internal static (long price, string source) Baseline(PriceEstimate priceEst)
    {
        var aiValue = (long)priceEst.SelfLearningEstimatedValue;
        if (aiValue > 0)
            return (aiValue, AiSource);
        return (priceEst.Median, "median");
    }

    /// <summary>Gets recommend text.</summary>
    public static string GetRecommendText(PriceEstimate pricing, ModDescriptionService modService)
    {
        if (pricing?.Lbin == null || pricing.Median <= 4_000_000 || pricing.Volume == 0)
        {
            return $"No recommended instasell from Coflnet";
        }
        var isGuess = pricing.MedianKey != pricing.ItemKey && pricing.LbinKey != pricing.ItemKey;
        (double target, bool fromMedian) = SniperClient.InstaSellPrice(pricing);

        var formattedPrice = modService.FormatNumber(target);
        return $"{McColorCodes.GREEN}Instasell: {(isGuess ? $"{McColorCodes.GRAY}~" : "")}{McColorCodes.DARK_GREEN}{formattedPrice} {McColorCodes.WHITE}based on Coflnet {(fromMedian ? "median" : "lbin")}{(isGuess ? $" {McColorCodes.RED}(guess)" : "")}";
    }
    /// <inheritdoc/>
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        var task = Task.Run(async () =>
        {
            var result = new PriceInfo();
            var targetAuction = preRequest.auctionRepresent[13].auction;
            var itemUuid = targetAuction?.FlatenedNBT.GetValueOrDefault("uuid");
            var playerUuid = await DiHandler.GetService<PlayerName.PlayerNameService>().GetUuid(preRequest.mcName);
            var lastListingsTask = LoadLastListings(targetAuction, playerUuid);
            await AddFlipRecommend(result, itemUuid, playerUuid);
            var recentListingsOfItem = await lastListingsTask;
            var sameItem = recentListingsOfItem.Where(o => itemUuid != null && o.FlatenedNBT.GetValueOrDefault("uuid") == itemUuid).ToList();
            var likelyPurchase = sameItem.FirstOrDefault(o => o.AuctioneerId != targetAuction.AuctioneerId);// newest auction of same item from different player
            if (likelyPurchase != null && ComparisonKey(likelyPurchase) != ComparisonKey(targetAuction))
            {
                result.WasChanged = true;
            }
            result.PurchasedTag = likelyPurchase?.Tag;
            var sameitemListings = recentListingsOfItem.Where(o => o.AuctioneerId == targetAuction.AuctioneerId && o.Tag == targetAuction.Tag).ToList();

            result.LastListings = sameitemListings.Where(o => o.Start > DateTime.UtcNow.AddMinutes(-10) && ComparisonKey(o) == ComparisonKey(targetAuction)).Select(a => a.StartingBid).ToList();
            if (itemUuid != null)
            {
                var itemUid = ModDescriptionService.GetUidFromString(targetAuction.FlatenedNBT?.GetValueOrDefault("uid"));
                result.WasListedBefore = sameitemListings.Any(o => o.FlatenedNBT.GetValueOrDefault("uuid") == itemUuid);
            }
            if (result.Recommended > 0 && !result.WasListedBefore && !result.WasChanged && likelyPurchase != null && likelyPurchase.Tag == targetAuction.Tag)
                result.IsFinderEstimate = await IsFinderEstimate(DiHandler.GetService<ITrackerApi>(), result.Recommended.Value, likelyPurchase.UId);
            return JsonConvert.SerializeObject(result);
        });
        preRequest.ToLoad.Add(nameof(ListPriceRecommend), task);
        return;
    }

    /// <summary>
    /// Crafting keeps the uuid of one input item, so a flip estimate stored for that uuid may belong to the input item.
    /// Only trust it when the purchase was found and has the tag of the item being listed.
    /// </summary>
    private static bool IsEstimateOfThisItem(PriceInfo priceInfo, DataContainer data)
    {
        return priceInfo.PurchasedTag != null && priceInfo.PurchasedTag == data.auctionRepresent[13].auction?.Tag;
    }

    private string ComparisonKey(Core.SaveAuction likelyPurchase)
    {
        return string.Join(";", likelyPurchase.FlatenedNBT.OrderBy(f => f.Key).Select(kv => $"{kv.Key}:{kv.Value}")) + likelyPurchase.Enchantments.Count;
    }

    private async Task AddFlipRecommend(PriceInfo result, string itemUuid, string playerUuid)
    {
        if (itemUuid == null)
        {
            return;
        }
        var flipSent = await DiHandler.GetService<IFlipApi>().FlipForPlayerUuidItemItemUuidGetAsync(Guid.Parse(playerUuid), Guid.Parse(itemUuid));
        if (flipSent.TryOk(out var priceRecommend))
            result.Recommended = priceRecommend;
    }

    /// <summary>
    /// The stored price may also be one the user set with filters, only a price matching a finder estimate of the purchase is ours to adjust.
    /// Users set round prices, those could match an estimate by coincidence.
    /// </summary>
    internal static async Task<bool> IsFinderEstimate(ITrackerApi trackerApi, long price, long auctionUid)
    {
        if (price % 100_000 == 0)
            return false;
        try
        {
            var flips = await trackerApi.GetFlipsOfAuctionBatchAsync([auctionUid]).WaitAsync(TimeSpan.FromMilliseconds(500));
            return flips?.Any(f => f.TargetPrice == price) ?? false;
        }
        catch (Exception e)
        {
            DiHandler.GetService<ILogger<ListPriceRecommend>>().LogError(e, "failed to get finder estimates for {auctionUid}", auctionUid);
            return false;
        }
    }

    /// <summary>
    /// Holds information about pricing for an item.
    /// </summary>
    public class PriceInfo
    {
        /// <summary>Gets or sets the last listings.</summary>
        public List<long> LastListings { get; set; } = new();
        /// <summary>Gets or sets the recommended.</summary>
        public long? Recommended { get; set; }
        /// <summary>Gets or sets whether <see cref="Recommended"/> is proven to come from a finder, not from a user filter.</summary>
        public bool IsFinderEstimate { get; set; }
        /// <summary>Gets or sets the was changed.</summary>
        public bool WasChanged { get; set; }
        /// <summary>Gets or sets the was listed before.</summary>
        public bool WasListedBefore { get; set; }
        /// <summary>Gets or sets the tag of the item the player bought with the same uuid.</summary>
        public string PurchasedTag { get; set; }
    }

    private async Task<List<Core.SaveAuction>> LoadLastListings(Core.SaveAuction targetAuction, string playerUuid)
    {
        if (targetAuction == null || targetAuction.ItemName == null)
        {
            return new();
        }
        var itemId = DiHandler.GetService<ItemDetails>().GetItemIdForTag(targetAuction.Tag);
        using var scope = DiHandler.GetService<IServiceScopeFactory>().CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<HypixelContext>();

        var key = DiHandler.GetService<NBT>().GetKeyId("uid");
        long uidLong = -1;
        var uuid = targetAuction.FlatenedNBT?.GetValueOrDefault("uuid");
        if (uuid != null)
            uidLong = ModDescriptionService.GetUidFromString(uuid);
        var minEnd = DateTime.UtcNow.AddDays(-14);
        var ofItem = await LoadWithDetails(context.Auctions
            .Where(a => a.ItemId == itemId && a.End > minEnd
                && (a.SellerId == context.Players.Where(p => p.UuId == playerUuid).Select(p => p.Id).FirstOrDefault()
                    || a.NBTLookup.Any(n => n.KeyId == key && n.Value == uidLong))));
        // separate query for any item id of the uuid, crafting keeps the uuid of an input item but changes the tag
        if (uuid == null)
            return ofItem.OrderByDescending(o => o.Start).ToList();
        var ofUid = await LoadWithDetails(context.Auctions
            .Where(a => a.NBTLookup.Any(n => n.KeyId == key && n.Value == uidLong) && a.End > minEnd && a.ItemId != itemId));
        return ofItem.Concat(ofUid).OrderByDescending(o => o.Start).ToList();
    }

    private static Task<List<Core.SaveAuction>> LoadWithDetails(IQueryable<Core.SaveAuction> query)
    {
        return query.AsSplitQuery().AsNoTracking()
            .Include(a => a.Enchantments)
            .Include(a => a.NbtData)
            .Take(10)
            .ToListAsync();
    }
}
