using System;
using System.Collections.Generic;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.MC;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// What buying an amount on the bazaar costs with a buy order (cheaper, waits for sellers) and instantly.
/// <see cref="ItemPrice.SellPrice"/> is the top buy order, i.e. what an order pays per unit, and
/// <see cref="ItemPrice.BuyPrice"/> the lowest sell offer, i.e. what an instant buy pays per unit
/// (see <see cref="DataContainer.GetItemprice(string, bool)"/> and <see cref="BazaarPriceSelector"/>).
/// The instant cost is amount × the lowest offer: a large instant buy walks up the book and pays a bit more.
/// Implausible prices (an order total of 0, an instant buy above <see cref="MaxSpread"/> times the order) give
/// <see cref="None"/>, so nothing misleading is shown.
/// </summary>
/// <param name="Order">Approximate cost of a buy order, null without a buy order price</param>
/// <param name="Instant">Cost of buying instantly, null without a sell offer</param>
public sealed record BazaarBuyCost(long? Order, long? Instant)
{
    /// <summary>No price known.</summary>
    public static readonly BazaarBuyCost None = new(null, null);

    /// <summary>An instant buy costing more than this many times the order means a broken or empty book.</summary>
    internal const int MaxSpread = 10;
    private const int MaxPercent = 999;

    /// <summary>Costs of <paramref name="amount"/> of the item, <see cref="None"/> without an amount or a price.</summary>
    public static BazaarBuyCost Of(IReadOnlyDictionary<string, ItemPrice> prices, string tag, long amount)
    {
        if (amount <= 0 || tag == null || prices == null || !prices.TryGetValue(tag, out var price) || price == null)
            return None;
        var cost = new BazaarBuyCost(Total(price.SellPrice, amount), Total(price.BuyPrice, amount));
        return cost.IsPlausible ? cost : None;
    }

    /// <summary>Null without a price, and for totals a long can not hold.</summary>
    private static long? Total(double unitPrice, long amount)
    {
        var total = Math.Round(unitPrice * amount);
        return unitPrice > 0 && double.IsFinite(total) && total < long.MaxValue ? (long)total : null;
    }

    private bool IsPlausible => Order is not 0 && !(Order is { } order && Instant is { } instant && instant / (double)order > MaxSpread);

    /// <summary>Coins an instant buy costs more than the order, null when a side is missing.</summary>
    public long? Extra => Order is { } order && Instant is { } instant ? instant - order : null;

    /// <summary>The extra cost in percent of the order (at most 1000, so the text can say "&gt;999%"), null when a side is missing.</summary>
    public int? ExtraPercent => Order is long order && order > 0 && Instant is { } instant
        ? (int)Math.Min(Math.Round((instant - (double)order) * 100 / order, MidpointRounding.AwayFromZero), MaxPercent + 1)
        : null;

    /// <summary>"~1.2M", null without an order price.</summary>
    public string OrderText => Order is { } order ? "~" + BazaarInfo.FormatCoins(order) : null;

    /// <summary>"1.4M", null without an instant price.</summary>
    public string InstantText => Instant is { } instant ? BazaarInfo.FormatCoins(instant) : null;

    /// <summary>"+12%", null when a side is missing.</summary>
    public string ExtraPercentText => ExtraPercent switch
    {
        null => null,
        > MaxPercent => $">{MaxPercent}%",
        < 0 and var negative => $"{negative}%",
        var percent => $"+{percent}%"
    };

    /// <summary>"+12%, +150.0K", null when a side is missing.</summary>
    public string ExtraText => Extra is { } extra && ExtraPercentText is { } percent
        ? $"{percent}, {Signed(extra)}{BazaarInfo.FormatCoins(Math.Abs(extra))}"
        : null;

    private static string Signed(long value) => value < 0 ? "-" : "+";

    /// <summary>
    /// "Order: ~1.2M (waits for sellers) · Instant: 1.4M (+12%, +150.0K)" with color codes; a missing price leaves its
    /// part out, null when no price is known.
    /// </summary>
    public string Comparison()
    {
        var parts = new List<string>();
        if (OrderText != null)
            parts.Add($"{McColorCodes.GRAY}Order: {McColorCodes.GOLD}{OrderText} {McColorCodes.GRAY}(waits for sellers)");
        if (InstantText != null)
            parts.Add($"{McColorCodes.GRAY}Instant: {McColorCodes.GOLD}{InstantText}" + (ExtraText == null ? "" : $" {McColorCodes.RED}({ExtraText})"));
        return parts.Count == 0 ? null : string.Join($" {McColorCodes.GRAY}· ", parts);
    }
}
