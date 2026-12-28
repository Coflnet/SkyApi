using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Coflnet.Payments.Client.Api;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Tasks.Setups;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// Compares value of receiving and sending in trade menu and suggests lowball prices
/// </summary>
public class TradeInfoDisplay(IConnectionMultiplexer eventsRedis = null) : ICustomModifier
{
    private const string CoinSuffix = " coins";

    /// <inheritdoc />
    public void Apply(DataContainer data)
    {
        var index = 0;
        long sendSum = 0L;
        long receiveSum = 0L;
        long receiveCount = 0L;
        var likelyLowballing = true;
        var lowballPrice = 0L;
        var worstCaseLowballPrice = 0L;
        long aiReceiveSum = 0L;
        long? aiMedianSum = 0L; // null once an AI priced item has no median
        var settings = data.inventory.Settings;
        var showBreakdown = !settings.LowballHideBreakdown;
        var showWorstCase = !settings.LowballHideWorstCase;
        var nonExactPct = (int)settings.LowballNonExactExtraPct;
        var worstCasePct = (int)settings.LowballWorstCaseExtraPct;
        // the median undercut is 0 by default, an lbin undercut of 100 only switches the lbin off
        var aiUndercut = Math.Max(settings.LowballMedUndercut, settings.LowballLbinUndercut < 100 ? settings.LowballLbinUndercut : (byte)0);
        var itemBreakdown = new List<LowballItemBreakdown>();
        foreach (var sniperPrice in data.PriceEst)
        {
            var i = index++;
            if (i >= 36)
                break;
            var column = i % 9;
            long value = 0;
            var item = data.Items[i];
            var aiVal = (long)(sniperPrice?.SelfLearningEstimatedValue ?? 0);
            var sniperValue = aiVal > 0 ? aiVal : sniperPrice?.Median ?? 0;
            if (item?.ItemName is { } name && name.EndsWith(CoinSuffix, StringComparison.Ordinal))
            {
                value = ParseCoinAmount(Regex.Replace(name[..^CoinSuffix.Length], "§.", string.Empty));
            }
            else if (sniperValue != 0)
            {
                value = sniperValue;
            }
            else if (item?.Tag != null && (data.bazaarPrices?.TryGetValue(item.Tag, out var price) ?? false))
            {
                value = (long)BazaarPriceSelector.Select(price, data.UseBuyOrderPrices) * item.Count;
            }
            if (column < 4)
            {
                sendSum += value;
                if (sniperValue > 0)
                    likelyLowballing = false;
            }
            else if (column > 4)
            {
                receiveSum += value;
                if (value > 0)
                    receiveCount++;
                var volume = sniperPrice?.Volume ?? 0;
                aiReceiveSum += aiVal;
                var isBazaar = IsBazaar(data, i);
                AdjustedValueEstimate Adjust(short undercut, long input, bool exact) => GetAdjustedValueBreakdown(
                    undercut, input, volume, exact, nonExactPct, showWorstCase ? worstCasePct : 0, isBazaar);
                var medianEstimate = Adjust(settings.LowballMedUndercut, sniperPrice?.Median ?? 0,
                    IsExactMatch(sniperPrice?.MedianKey, sniperPrice?.ItemKey));
                var lbinEstimate = Adjust(settings.LowballLbinUndercut, sniperPrice?.Lbin?.Price ?? 0,
                    IsExactMatch(sniperPrice?.LbinKey, sniperPrice?.ItemKey));

                var useLbin = lbinEstimate.Recommended > 0 && (medianEstimate.InputValue == 0 || lbinEstimate.Recommended < medianEstimate.Recommended);
                var source = useLbin ? "lbin" : "median";
                var selectedEstimate = useLbin ? lbinEstimate : medianEstimate;
                // the model values the item itself, so no non-exact penalty and no cap by median or lbin
                if (aiVal > 0)
                {
                    (source, selectedEstimate) = ("ai", Adjust(aiUndercut, aiVal, true));
                    aiMedianSum += medianEstimate.InputValue > 0 ? medianEstimate.InputValue : null;
                }
                lowballPrice += selectedEstimate.Recommended;
                worstCaseLowballPrice += selectedEstimate.WorstCase;

                if (selectedEstimate.Recommended > 0)
                {
                    itemBreakdown.Add(new LowballItemBreakdown(
                        i,
                        Regex.Replace(item?.ItemName ?? item?.Tag ?? $"slot-{i}", "§.", string.Empty),
                        volume,
                        medianEstimate,
                        lbinEstimate,
                        source,
                        aiVal,
                        selectedEstimate));
                }
            }
        }
        data.mods[39].Add(new($"Send value: {data.modService.FormatNumber(sendSum)}"));
        data.mods[39].Add(new($"Receive value: {data.modService.FormatNumber(receiveSum)}"));
        data.mods[39].Add(new($"CoflMod estimate, please report issues"));
        if (receiveSum < sendSum / 2)
        {
            data.mods[39].Insert(0, new(DescModification.ModType.REPLACE, 0, $"{McColorCodes.RED}You are sending way more coins"));
            data.mods[39].Insert(0, new(DescModification.ModType.INSERT, 1, $"{McColorCodes.RED}than you are receiving! {McColorCodes.OBFUSCATED}A"));
        }
        if (receiveSum == 0)
        {
            return;
        }
        if (data.inventory.Settings.DisableInfoIn?.Contains("Trade") ?? false)
            return;
        if (!likelyLowballing)
        {
            var youEarnPercent = (int)(100 * (receiveSum - sendSum) / (double)receiveSum);
            var valueDisplay = new List<DescModification>()
            {
                new ("SkyCofl price comparison"),
                new ($"Receive {McColorCodes.GOLD}{data.modService.FormatNumber(receiveSum)}{McColorCodes.GRAY} coins"),
                new ($"Send {McColorCodes.GOLD}{data.modService.FormatNumber(sendSum)}{McColorCodes.GRAY} coins"),
                new ($"You earn {McColorCodes.GREEN}{youEarnPercent}%{McColorCodes.GRAY}"),
                new ($"{McColorCodes.GRAY}Hover items to see their worth"),
            };
            data.mods.Add(valueDisplay);
            return;
        }
        var extraInfo = new List<DescModification>()
        {
            new ("Looks like you are lowballing")
        };
        data.mods.Add(extraInfo);
        if (!settings.Fields.Any(line => line.Contains(DescriptionField.MEDIAN)))
        {
            extraInfo.Add(new LoreBuilder()
                .AddText($"{McColorCodes.GRAY}Item price can be shown with {McColorCodes.AQUA}/cofl lore",
                    $"{McColorCodes.YELLOW}Click to add MEDIAN to a new lore line",
                    $"/cofl lore add {settings.Fields.Count} {DescriptionField.MEDIAN}")
                .BuildLine());
        }
        if (data.inventory.Settings.LowballMedUndercut == 100)
        {
            extraInfo.Add(new($"{McColorCodes.GRAY}You disabled lowballing suggestions"));
            return;
        }
        if (data.accountInfo.ExpiresAt < DateTime.UtcNow || data.accountInfo.Tier < AccountTier.PREMIUM)
        {
            if(string.IsNullOrEmpty(data.accountInfo.UserId))
            {
                NoPremium(extraInfo);
                return;
            }
            Console.WriteLine($"Lowballcheck for {data.accountInfo.UserId} no premium {data.accountInfo.Tier} expires at {data.accountInfo.ExpiresAt}");

            var owns = DiHandler.GetService<IUserApi>().UserUserIdOwnsUntilPostAsync(data.accountInfo.UserId.ToString(), requestBody: new List<string>() { "premium" }).Result;
            if (owns.TryGetValue("premium", out var time) && time > DateTime.Now)
            {
                Console.WriteLine($"User {data.accountInfo.UserId} actually has premium until {time} recovered from refresh");
                data.accountInfo.Tier = AccountTier.PREMIUM;
                data.accountInfo.ExpiresAt = time;
            }
            else
            {
                NoPremium(extraInfo);

                return;
            }
        }
        extraInfo.Add(new($"{McColorCodes.GREEN}For lowballing these {receiveCount} items we"));
        // exact, the short format rounds up and would eat into the fee margin
        if (data.inventory.Settings.DisableSuggestions)
            extraInfo.Add(new($"{McColorCodes.GRAY}Recommend: {McColorCodes.AQUA}{data.modService.FormatNumber(lowballPrice)}"));
        else
            extraInfo.Add(new(DescModification.ModType.SUGGEST, 0, $"----------------: {lowballPrice}"));
        var breakdownHover = BuildLowballBreakdownHover(showBreakdown ? itemBreakdown : [], lowballPrice, worstCaseLowballPrice,
            aiReceiveSum, receiveCount, showWorstCase, nonExactPct > 0, showBreakdown);
        extraInfo.Add(new LoreBuilder()
            .AddText($"{McColorCodes.GRAY}SkyCofl recommended", breakdownHover, "/cofl set")
            .BuildLine());
        if (aiReceiveSum > 0)
            extraInfo.Add(new($"{McColorCodes.GRAY}AI value: {McColorCodes.AQUA}{ModDescriptionService.FormatPriceShort(aiReceiveSum)}"
                + $"{McColorCodes.GRAY} | median {McColorCodes.WHITE}{(aiMedianSum is { } median ? ModDescriptionService.FormatPriceShort(median) : "unknown")}"));
        if (lowballPrice > 0)
        {
            var profit = itemBreakdown.Sum(b => IsBazaar(data, b.Slot)
                ? (long)MarketTax.NetBazaar(b.Selected.InputValue) - b.Selected.Recommended
                : FlipInstance.ProfitAfterFees(b.Selected.InputValue, b.Selected.Recommended));
            // the slowest item decides, Max skips the ones with unknown time
            var timeToSell = itemBreakdown.Max(b => GetTimeToSell(data.PriceEst[b.Slot]));
            extraInfo.Add(new($"{McColorCodes.GRAY}Est. profit after fees: {McColorCodes.WHITE}{ModDescriptionService.FormatPriceShort(profit)}"));
            extraInfo.Add(new($"{McColorCodes.GRAY}Est. time to sell: {McColorCodes.WHITE}{(timeToSell == null ? "unknown" : ModDescriptionService.FormatTime(timeToSell.Value))}"));
        }
        if (data.inventory.Settings.LowballMedUndercut == 0)
        {
            extraInfo.Add(new($"{McColorCodes.GRAY}Adjust median and lbin undercut"));
            extraInfo.Add(new($"{McColorCodes.GRAY}percentage with these settings:"));
            extraInfo.Add(new($"{McColorCodes.GRAY}/cofl set medUndercut 10"));
            extraInfo.Add(new($"{McColorCodes.GRAY}/cofl set lbinUndercut 10"));
        }
        else
        {
            var medSetting = data.inventory.Settings.LowballMedUndercut;
            var lbinSetting = data.inventory.Settings.LowballLbinUndercut;
            extraInfo.Add(new LoreBuilder()
                .AddText($"{McColorCodes.GRAY}Undercut: med {medSetting}% / lbin {lbinSetting}%",
                    $"{McColorCodes.GRAY}Median undercut: {medSetting}%\n"
                  + $"{McColorCodes.GRAY}LBIN undercut: {lbinSetting}%\n"
                  + $"{McColorCodes.GRAY}AI undercut: {aiUndercut}%\n\n"
                  + $"{McColorCodes.GRAY}Adjust with:\n"
                  + $"{McColorCodes.GRAY}/cofl set medUndercut <value>\n"
                  + $"{McColorCodes.GRAY}/cofl set lbinUndercut <value>", "/cofl set").BuildLine());
        }

        extraInfo.Add(new LoreBuilder()
            .AddText($"{McColorCodes.GRAY}Lowball detail settings",
                $"{McColorCodes.GRAY}Non-exact penalty: {McColorCodes.WHITE}{nonExactPct}%\n"
              + $"{McColorCodes.GRAY}  /cofl set lorelbNonExactPct <0-10>\n\n"
              + $"{McColorCodes.GRAY}Worst-case extra %: {McColorCodes.WHITE}{worstCasePct}%\n"
              + $"{McColorCodes.GRAY}  /cofl set lorelbWorstCasePct <0-15>\n\n"
              + $"{McColorCodes.GRAY}Hide per-item breakdown:\n"
                            + $"{McColorCodes.GRAY}  /cofl set lorelbHideBreakdown true\n\n"
              + $"{McColorCodes.GRAY}Hide worst-case total:\n"
              + $"{McColorCodes.GRAY}  /cofl set lorelbHideWorstCase true",
                "/cofl set")
            .BuildLine());

        if (lowballPrice > 0 && data.receivedAt != default && !string.IsNullOrWhiteSpace(data.mcName))
            LogRecommendation(data, itemBreakdown, lowballPrice);

        static void NoPremium(List<DescModification> extraInfo)
        {
            var lines = new string[]
                            {
                "With premium we will suggest",
                "a lowball price automatically",
                "looks like you don't currently",
                "have SkyCofl premium :("
                            };
            foreach (var line in lines)
                extraInfo.Add(new LoreBuilder()
                    .AddText($"{McColorCodes.GRAY}{line}",
                        "Supporting us by buying premium\n"
                      + "helps us pay for upkeep and servers\n"
                      + "and gives you extra features\n"
                      + $"{McColorCodes.YELLOW}Click to see options\n"
                      + $"{McColorCodes.GRAY}/cofl set loreDisableIn Trade"
                      + $"{McColorCodes.GRAY}To disable this display", "/cofl buy").BuildLine());
        }
    }

    private static bool IsBazaar(DataContainer data, int slot) => data.bazaarPrices?.ContainsKey(
        data.auctionRepresent?[slot].auction?.Tag ?? data.Items[slot]?.Tag ?? "") == true;

    private void LogRecommendation(DataContainer data, List<LowballItemBreakdown> items, long price)
    {
        // PlayerState uses this same view's OpenedAt and player to match the confirmed purchase.
        var snapshot = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{data.mcName.ToLowerInvariant()}:{data.receivedAt.Ticks}")))[..24];
        var quotes = items.Select(b => new
        {
            b.Slot, data.Items[b.Slot].Tag, data.Items[b.Slot].Count, data.PriceEst[b.Slot].ItemKey,
            data.PriceEst[b.Slot].MedianKey, data.PriceEst[b.Slot].LbinKey, LbinAuctionId = data.PriceEst[b.Slot].Lbin?.AuctionId,
            b.Volume, Median = b.Median.InputValue, Lbin = b.Lbin.InputValue, b.AiEstimate,
            b.SelectedSource, b.Selected.Recommended, b.Selected.AppliedUndercut, b.Selected.ExactMatch
        });
        data.modService.logger.LogInformation("LowballRecommendation {Snapshot} {RecommendedCoins} {Items}",
            snapshot, price, JsonConvert.SerializeObject(quotes));
        if (string.IsNullOrEmpty(data.userId) || eventsRedis?.IsConnected != true)
            return;

        // Only a fully priced purchase will have the same slots. Don't wait for Redis on the tooltip path.
        var slots = string.Join(',', items.Select(i => i.Slot));
        try
        {
            eventsRedis.GetDatabase().StringSet($"lowball:v1:{data.userId}:{snapshot}:{slots}", price,
                TimeSpan.FromMinutes(2), flags: CommandFlags.FireAndForget);
        }
        catch (RedisException e)
        {
            data.modService.logger.LogWarning(e, "Could not cache lowball recommendation for feedback");
        }
    }

    private static string BuildLowballBreakdownHover(
        List<LowballItemBreakdown> itemBreakdown,
        long lowballPrice,
        long worstCaseLowballPrice,
        long aiReceiveSum,
        long receiveCount,
        bool showWorstCase,
        bool nonExactPenaltyEnabled,
        bool showBreakdown)
    {
        var hover = new StringBuilder();
        hover.AppendLine($"{McColorCodes.GRAY}Calculation: price * (100 - undercut)%");
        hover.AppendLine($"{McColorCodes.GRAY}Items valued: {receiveCount}");
        hover.AppendLine($"{McColorCodes.GRAY}Recommended: {McColorCodes.WHITE}{ModDescriptionService.FormatPriceShort(lowballPrice)}");
        if (showWorstCase && worstCaseLowballPrice < lowballPrice)
            hover.AppendLine($"{McColorCodes.GRAY}Worst-case:  {McColorCodes.YELLOW}{ModDescriptionService.FormatPriceShort(worstCaseLowballPrice)}");
        if (aiReceiveSum > 0)
            hover.AppendLine($"{McColorCodes.GRAY}AI estimate: {McColorCodes.AQUA}{ModDescriptionService.FormatPriceShort(aiReceiveSum)}");
        if (itemBreakdown.Any(b => !b.Selected.ExactMatch))
        {
            hover.AppendLine($"{McColorCodes.DARK_GRAY}Some prices use similar items. Check their modifiers.");
        }
        hover.AppendLine();

        if (!showBreakdown)
        {
            hover.Append($"{McColorCodes.GRAY}Per-item breakdown hidden");
            return hover.ToString().TrimEnd();
        }

        if (itemBreakdown.Count == 0)
        {
            hover.Append($"{McColorCodes.GRAY}No priced receive-items found.");
            return hover.ToString().TrimEnd();
        }

        foreach (var bd in itemBreakdown.Take(6))
        {
            var chosen = bd.Selected;
            var exactMark = chosen.ExactMatch ? string.Empty : $" {McColorCodes.RED}~";
            hover.AppendLine($"{McColorCodes.WHITE}{bd.ItemName}{McColorCodes.GRAY} ({bd.SelectedSource}){exactMark}");
            hover.AppendLine($"{McColorCodes.GRAY}  vol {bd.Volume:0.##} | med {ModDescriptionService.FormatPriceShort(bd.Median.InputValue)}->{ModDescriptionService.FormatPriceShort(bd.Median.Recommended)} ({bd.Median.AppliedUndercut}%)");
            hover.AppendLine($"{McColorCodes.GRAY}  lbin {ModDescriptionService.FormatPriceShort(bd.Lbin.InputValue)}->{ModDescriptionService.FormatPriceShort(bd.Lbin.Recommended)} ({bd.Lbin.AppliedUndercut}%)");
            if (showWorstCase && chosen.WorstCase < chosen.Recommended)
                hover.AppendLine($"{McColorCodes.GRAY}  worst {McColorCodes.YELLOW}{ModDescriptionService.FormatPriceShort(chosen.WorstCase)}");
            if (bd.SelectedSource == "ai")
                hover.AppendLine($"{McColorCodes.GRAY}  AI    {McColorCodes.AQUA}{ModDescriptionService.FormatPriceShort(chosen.InputValue)}->{ModDescriptionService.FormatPriceShort(chosen.Recommended)} ({chosen.AppliedUndercut}%)");
            hover.AppendLine();
        }

        if (itemBreakdown.Count > 6)
            hover.AppendLine($"{McColorCodes.GRAY}...and {itemBreakdown.Count - 6} more items");

        hover.AppendLine($"{McColorCodes.DARK_GRAY}Low vol (+3/+2%), price band (+/-2/3%), non-exact (+{(nonExactPenaltyEnabled ? "custom" : "0")}%)");
        hover.AppendLine($"{McColorCodes.DARK_GRAY}Auction items: undercut at least AH fees + 1%");
        return hover.ToString().TrimEnd();
    }

    private static AdjustedValueEstimate GetAdjustedValueBreakdown(
        short underCutPercentage, long medLowballValue, float volume,
        bool exactMatch, int nonExactPct, int worstCaseExtraPct, bool isBazaar)
    {
        var appliedUndercut = (int)underCutPercentage;
        var valueBandAdjustment = 0;
        var volumeAdjustment = 0;
        if (medLowballValue < 10_000_000)
        {
            appliedUndercut += 2;
            valueBandAdjustment += 2;
        }
        else if (medLowballValue > 100_000_000)
        {
            appliedUndercut -= 2;
            valueBandAdjustment -= 2;
        }
        if (medLowballValue > 1_000_000_000)
        {
            appliedUndercut -= 3;
            valueBandAdjustment -= 3;
        }
        if (volume <= 1)
        {
            appliedUndercut += 3;
            volumeAdjustment += 3;
        }
        if (volume <= 0.4f)
        {
            appliedUndercut += 2;
            volumeAdjustment += 2;
        }
        var nonExactAdjustment = (!exactMatch && nonExactPct > 0) ? nonExactPct : 0;
        // auction items keep a margin over the fees paid when reselling
        var minUndercut = isBazaar || medLowballValue <= 0 ? 0
            : (int)Math.Ceiling(FlipInstance.GetFeeRateForStartingBid(medLowballValue) + 1);
        appliedUndercut = Math.Min(100, Math.Max(minUndercut, appliedUndercut + nonExactAdjustment));

        var recommended = medLowballValue <= 0 ? 0L : (long)(medLowballValue * (100 - appliedUndercut) / 100.0);
        // worst-case: simulate volume dropping below 0.4 threshold when currently above it
        var worstCaseUndercut = appliedUndercut + (volume > 0.4f && worstCaseExtraPct > 0 ? worstCaseExtraPct : 0);
        var worstCase = medLowballValue <= 0 ? 0L : (long)(medLowballValue * (100 - Math.Min(100, worstCaseUndercut)) / 100.0);

        return new AdjustedValueEstimate(medLowballValue, recommended, worstCase, exactMatch, appliedUndercut,
            valueBandAdjustment, volumeAdjustment, nonExactAdjustment);
    }

    private static bool IsExactMatch(string sourceKey, string itemKey)
    {
        return !string.IsNullOrEmpty(sourceKey)
            && !string.IsNullOrEmpty(itemKey)
            && sourceKey.Replace("&comb", string.Empty) == itemKey;
    }

    /// <summary>Same rules as the TimeToSell lore field. Null without known sales, e.g. for bazaar items.</summary>
    private static TimeSpan? GetTimeToSell(Sniper.Client.Model.PriceEstimate price) => price switch
    {
        { Volume: 0 } => null,
        { AvgSellTime: 0 } => TimeSpan.FromHours(24 / price.Volume),
        { AvgSellTime: < 0 } => TimeSpan.FromDays(14), // overflowed in the sniper, the lore shows "about two weeks"
        _ => TimeSpan.FromMinutes(price.AvgSellTime)
    };

    /// <inheritdoc />
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        return;
    }

    private static long ParseCoinAmount(string stringAmount)
    {
        stringAmount = stringAmount?.Trim().Replace(",", string.Empty);
        if (string.IsNullOrEmpty(stringAmount))
            return 0;

        var multiplier = 1d;
        if (stringAmount.EndsWith("B"))
        {
            multiplier = 1_000_000_000;
            stringAmount = stringAmount.TrimEnd('B');
        }
        else if (stringAmount.EndsWith("M"))
        {
            multiplier = 1_000_000;
            stringAmount = stringAmount.TrimEnd('M');
        }
        else if (stringAmount.EndsWith("k"))
        {
            multiplier = 1_000;
            stringAmount = stringAmount.TrimEnd('k');
        }

        if (!double.TryParse(stringAmount, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
            return 0;

        return (long)(parsed * multiplier);
    }

    private sealed record AdjustedValueEstimate(
        long InputValue,
        long Recommended,
        long WorstCase,
        bool ExactMatch,
        int AppliedUndercut,
        int ValueBandAdjustment,
        int VolumeAdjustment,
        int NonExactAdjustment);

    private sealed record LowballItemBreakdown(
        int Slot,
        string ItemName,
        float Volume,
        AdjustedValueEstimate Median,
        AdjustedValueEstimate Lbin,
        string SelectedSource,
        long AiEstimate,
        AdjustedValueEstimate Selected);
}
