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
/// </summary>
/// <param name="Order">Approximate cost of a buy order, null without a buy order price</param>
/// <param name="Instant">Cost of buying instantly, null without a sell offer</param>
public sealed record BazaarBuyCost(long? Order, long? Instant)
{
    /// <summary>No price known.</summary>
    public static readonly BazaarBuyCost None = new(null, null);

    /// <summary>Costs of <paramref name="amount"/> of the item, <see cref="None"/> without an amount or a price.</summary>
    public static BazaarBuyCost Of(IReadOnlyDictionary<string, ItemPrice> prices, string tag, long amount)
    {
        if (amount <= 0 || tag == null || prices == null || !prices.TryGetValue(tag, out var price) || price == null)
            return None;
        return new(Total(price.SellPrice, amount), Total(price.BuyPrice, amount));
    }

    private static long? Total(double unitPrice, long amount) => unitPrice > 0 ? (long)Math.Round(unitPrice * amount) : null;

    /// <summary>Coins an instant buy costs more than the order, null when a side is missing.</summary>
    public long? Extra => Order is { } order && Instant is { } instant ? instant - order : null;

    /// <summary>The extra cost in percent of the order, null when a side is missing.</summary>
    public int? ExtraPercent => Order is long order && order > 0 && Instant is { } instant
        ? (int)Math.Round((instant - order) * 100.0 / order, MidpointRounding.AwayFromZero)
        : null;

    /// <summary>"~1.2M", null without an order price.</summary>
    public string OrderText => Order is { } order ? "~" + BazaarInfo.FormatCoins(order) : null;

    /// <summary>"1.4M", null without an instant price.</summary>
    public string InstantText => Instant is { } instant ? BazaarInfo.FormatCoins(instant) : null;

    /// <summary>"+12%", null when a side is missing.</summary>
    public string ExtraPercentText => ExtraPercent is { } percent ? (percent < 0 ? $"{percent}%" : $"+{percent}%") : null;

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
