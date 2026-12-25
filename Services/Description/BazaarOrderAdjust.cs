using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Client.Model;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>Represents a bazaar order adjust.</summary>
public class BazaarOrderAdjust : ICustomModifier
{
    private BazaarApi bazaarApi;

    /// <summary>Initializes a new instance of the <see cref="BazaarOrderAdjust"/> class.</summary>
    public BazaarOrderAdjust(BazaarApi bazaarApi)
    {
        this.bazaarApi = bazaarApi;
    }

    /// <inheritdoc/>
    public void Apply(DataContainer data)
    {
        var loaded = data.Loaded[nameof(BazaarOrderAdjust)].Result;
        var result = JsonConvert.DeserializeObject<Dictionary<string, Bazaar.Client.Model.OrderBook>>(loaded);
        var slotCount = data.auctionRepresent.TakeWhile(x => (x.auction?.Tag ?? "false") != "GO_BACK").Count();
        var offerLookup = data.auctionRepresent.Take(slotCount).Where(x => x.auction != null).ToLookup(x => (x.auction.ItemName.Contains("BUY"), x.auction.Tag));
        var buySum = 0L;
        var sellSum = 0L;
        var orders = new List<(string tag, bool isBuy, long amount)>();
        for (int i = 0; i < slotCount; i++)
        {
            var auction = data.auctionRepresent[i].auction;
            var description = data.auctionRepresent[i].desc;
            if (auction?.Tag == null) // unknown item, e.g. a new shard
                continue;
            var bazaar = result.GetValueOrDefault(auction.Tag);
            var buyOrders = bazaar?.Buy.OrderByDescending(o=>o.PricePerUnit);
            var sellOrders = bazaar?.Sell.OrderBy(o=>o.PricePerUnit);
            // New order system: derive top prices from order lists (if available)
            var topSellPrice =  buyOrders?.FirstOrDefault()?.PricePerUnit ?? 0;
            var topBuyPrice = sellOrders?.FirstOrDefault()?.PricePerUnit ?? 0;

            if (bazaar != null && (topSellPrice != 0 || topBuyPrice != 0))
            {
                var isBuy = auction.ItemName.Contains("BUY");
                var allPrices = offerLookup[(isBuy, auction.Tag)].Select(x => x.desc).Where(x => x != null)
                    .Select(x => x.FirstOrDefault(p => p.StartsWith("§7Price per unit: §6")))
                    .Where(p => p != null)
                    .Select(p => p.Split("§7Price per unit: §6").Last().Split(" coins").First())
                    .Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

                if (allPrices.Length == 0 && data.inventory.Version < 2)
                    continue;
                var price = allPrices.Length == 0 ? 0d : (isBuy ? allPrices.Max() : allPrices.Min());
                if (data.inventory.Version >= 2)
                {
                    price = description.Where(l => l.StartsWith("§7Price per unit: §6"))
                        .FirstOrDefault()?.Split("§7Price per unit: §6").Last().Split(" coins").First() is string priceStr
                        && double.TryParse(priceStr, System.Globalization.CultureInfo.InvariantCulture, out var parsedPrice) ? parsedPrice : price;
                }
                var isTop = isBuy ? topSellPrice <= price : topBuyPrice >= price;
                var isOnlyOne = offerLookup[(isBuy, auction.Tag)].Count() == 1 || data.inventory.Version >= 2;
                var isFilled = description.Any(l => l.EndsWith("100%!"));
                var isOpen = !isFilled && !description.Any(l => l.EndsWith("Expired!"));
                if (isFilled)
                {
                    data.mods[i].Add(new(Models.Mod.DescModification.ModType.HIGHLIGHT, 0, "00ff00"));
                }
                else if (isOpen && isTop)
                {
                    var color = isOnlyOne ? "50af50" : "508f50";
                    data.mods[i].Add(new(Models.Mod.DescModification.ModType.HIGHLIGHT, 0, color));
                    data.mods[i].Add(new(Models.Mod.DescModification.ModType.INSERT, 2, $"{McColorCodes.DARK_GREEN}You have best offer ({ModDescriptionService.FormatPriceShort(price)})"));
                }
                else if (isOpen)
                {
                    var color = isOnlyOne ? "ff0000" : "af5050";
                    data.mods[i].Add(new(Models.Mod.DescModification.ModType.HIGHLIGHT, 0, color));
                    var list = isBuy
                        ? buyOrders?.TakeWhile(s => s.PricePerUnit > price)
                        : sellOrders?.TakeWhile(s => s.PricePerUnit < price);
                    var ahead = list?.Sum(BazaarFillEstimate.OpenAmount) ?? 0;
                    data.mods[i].Add(new(Models.Mod.DescModification.ModType.INSERT, 2, $"{McColorCodes.RED}{ModDescriptionService.FormatPriceShort(ahead)}{McColorCodes.GRAY} available for better price "));
                    AddFillEstimate(data, i, bazaar, isBuy, price, allPrices);
                }
                if (isOpen && !isOnlyOne)
                {
                    data.mods[i].Add(new($"{McColorCodes.RED}Multiple offers, best used ({ModDescriptionService.FormatPriceShort(price)})"));
                }
                // Extract filled and total amounts
                var filledMatch = Regex.Match(description.Where(l => l.Contains("Filled:")).FirstOrDefault(""), @"Filled: §6(\d+)§7/(\d+)");
                var filled = filledMatch.Success ? int.Parse(filledMatch.Groups[1].Value) : 0;
                var total = filledMatch.Success ? int.Parse(filledMatch.Groups[2].Value) : 0;

                // Extract coins or items to claim
                var claimMatch = Regex.Match(description.Where(l => l.Contains("to claim!")).FirstOrDefault(""), @"You have §6([\d,]+) (?:coins|(.+?)) §eto claim!");
                var claimAmount = claimMatch.Success ? int.Parse(claimMatch.Groups[1].Value.Replace(",", "")) : 0;
                var claimType = claimMatch.Groups[2].Success ? claimMatch.Groups[2].Value : "coins";
                var amount = Regex.Match(description.Where(l => l.Contains("amount: §")).FirstOrDefault("amount: §a1"), @"amount: §a([\d,]+)").Groups[1].Value;
                if (total == 0)
                    total = int.Parse(amount.Replace(",", ""));
                var amountParsed = total - filled;
                if (claimType != "coins")
                    amountParsed += claimAmount;
                orders.Add((auction.Tag, isBuy, amountParsed));
                if (isBuy)
                {
                    buySum += (long)(price * amountParsed) ;
                }
                else
                {
                    sellSum += (long)(price * amountParsed) + claimAmount;
                }
            }
        }
        if (!string.IsNullOrEmpty(data.userId))
        {
            try
            {
                _ = DiHandler.GetService<Services.Mod.GoalService>().OnBazaarOrders(data.userId, orders);
            }
            catch (Exception e)
            {
                Console.WriteLine("Failed to forward bazaar orders to goals " + e.Message);
            }
        }
        var extra = new List<Models.Mod.DescModification>();
        data.mods.Add(extra);
        if (buySum > 0)
            extra.Add(new(Models.Mod.DescModification.ModType.APPEND, 0, $"{McColorCodes.GRAY}Total buy: §6{ModDescriptionService.FormatPriceShort(buySum)}"));
        if (sellSum > 0)
            extra.Add(new(Models.Mod.DescModification.ModType.APPEND, 0, $"{McColorCodes.GRAY}Total sell: §6{ModDescriptionService.FormatPriceShort(sellSum)}"));

        if (Random.Shared.NextDouble() < 0.1)
        {
            extra.Add(new($"{McColorCodes.GREEN}Also checkout"));
            extra.Add(new($"{McColorCodes.GOLD}/cofl bazaar"));
        }
    }

    /// <summary>Adds the time to fill and, for slow orders, the price to relist at below the outbid line.</summary>
    private static void AddFillEstimate(DataContainer data, int slot, Bazaar.Client.Model.OrderBook book, bool isBuy, double price, double[] ownPrices)
    {
        var (auction, description) = data.auctionRepresent[slot];
        if (data.bazaarPrices?.TryGetValue(auction.Tag, out var market) != true)
            return;
        // insta sells fill buy orders, insta buys fill sell offers
        var dailyVolume = isBuy ? market.DailySellVolume : market.DailyBuyVolume;
        var estimate = BazaarFillEstimate.Create(isBuy ? book.Buy : book.Sell, isBuy, price,
            BazaarFillEstimate.Remaining(description), dailyVolume, ownPrices);
        if (estimate == null)
            return;
        data.mods[slot].Add(new(Models.Mod.DescModification.ModType.INSERT, 3, $"{McColorCodes.GRAY}~{estimate.FormatDuration()} to fill at this price"));
        if (estimate.RelistPrice is not double relistPrice)
            return;
        var steps = description.Any(l => l.Contains("to claim!")) ? "claim, cancel and relist" : "cancel and relist";
        var formatted = relistPrice.ToString("#,0.#", System.Globalization.CultureInfo.InvariantCulture);
        data.mods[slot].Add(new(Models.Mod.DescModification.ModType.INSERT, 4, $"{McColorCodes.YELLOW}Suggested: {steps} at {McColorCodes.GOLD}{formatted}"));
    }

    /// <inheritdoc/>
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        var task = Task.Run(async () =>
        {
            var slotCount = preRequest.auctionRepresent.TakeWhile(x => (x.auction?.Tag ?? "false") != "GO_BACK").Count();
            var ids = preRequest.auctionRepresent.Take(slotCount).Where(x => x.auction?.Tag != null)
                    .Select(x => x.auction.Tag).Distinct().ToList();
            var all = await DiHandler.GetService<IOrderBookApi>().GetOrderBooksWithHttpInfoAsync(ids);
            return all.RawContent;
        });
        preRequest.ToLoad.Add(nameof(BazaarOrderAdjust), task);
    }
}
