using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Coflnet.Sky.Bazaar.Client.Model;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// Estimates how long an outbid bazaar order needs to fill and at which price it would be first again.
/// The queue ahead is everything at a better price plus the rest of the order's own price level, which may
/// have been placed earlier.
/// </summary>
/// <param name="Hours">Hours until the order is filled at its current price</param>
/// <param name="RelistPrice">Price beating the best order, null when relisting isn't worth suggesting</param>
public sealed record BazaarFillEstimate(double Hours, double? RelistPrice)
{
    /// <summary>Orders filling faster than this are not worth relisting.</summary>
    private const double RelistThresholdHours = 1;
    private const double PriceStep = 0.1;
    private const double SamePrice = PriceStep / 2;

    private static readonly Regex Amount = new(@"(?:Order|Offer) amount: ([\d,]+)x", RegexOptions.Compiled);
    // large orders abbreviate the fill (Filled: 29k/30k)
    private static readonly Regex Filled = new(@"Filled: ([\d,.]+)([kKmMbB]?)/", RegexOptions.Compiled);
    private static readonly Regex ColorCode = new("§.", RegexOptions.Compiled);

    /// <summary>Estimates the fill time of an order.</summary>
    /// <param name="sameSide">All orders on the side of the player's order</param>
    /// <param name="isBuy">Whether it is a buy order</param>
    /// <param name="price">Price per unit of the player's order</param>
    /// <param name="remaining">Items left to fill</param>
    /// <param name="dailyVolume">Items per day filling orders of this side</param>
    /// <param name="ownPrices">Prices of all orders the player has for this item and side</param>
    /// <returns>null when the order isn't outbid, is filled or the volume is unknown</returns>
    public static BazaarFillEstimate Create(IReadOnlyCollection<OrderEntry> sameSide, bool isBuy, double price, long remaining,
        double dailyVolume, IReadOnlyCollection<double> ownPrices)
    {
        if (sameSide == null || price <= 0 || remaining <= 0 || dailyVolume <= 0)
            return null;
        var open = sameSide.Where(o => OpenAmount(o) > 0).ToList();
        var better = open.Where(o => isBuy ? o.PricePerUnit > price + SamePrice : o.PricePerUnit < price - SamePrice).ToList();
        if (better.Count == 0)
            return null;
        var sameLevel = open.Where(o => IsSame(o.PricePerUnit, price)).Sum(OpenAmount);
        var ahead = better.Sum(OpenAmount) + Math.Max(0, sameLevel - remaining);
        var hours = (ahead + remaining) / (dailyVolume / 24);
        var best = isBuy ? better.Max(o => o.PricePerUnit) : better.Min(o => o.PricePerUnit);
        var relistPrice = Math.Round(isBuy ? best + PriceStep : best - PriceStep, 1);
        // the player already is first with another order, beating it would only outbid themselves
        var isFirstAlready = ownPrices.Any(own => IsSame(own, best));
        var worthIt = hours > RelistThresholdHours && relistPrice > 0 && !isFirstAlready;
        return new(hours, worthIt ? relistPrice : null);
    }

    /// <summary>Items an order of the book still waits for. Orders of known players keep their original amount and count fills separately.</summary>
    public static long OpenAmount(OrderEntry order) => Math.Max(0, (long)order.Amount - order.Filled);

    /// <summary>Items an order still waits for, 0 when the description has no amount.</summary>
    public static long Remaining(IEnumerable<string> description)
    {
        var text = ColorCode.Replace(string.Join('\n', description), "");
        var amountMatch = Amount.Match(text);
        if (!amountMatch.Success || !TryParse(amountMatch.Groups[1].Value, out var amount))
            return 0;
        var filledMatch = Filled.Match(text);
        if (!filledMatch.Success || !TryParse(filledMatch.Groups[1].Value, out var filled))
            return (long)amount;
        return (long)Math.Max(0, amount - Math.Round(filled * Multiplier(filledMatch.Groups[2].Value)));
    }

    /// <summary>30m, 3h or 3d.</summary>
    public string FormatDuration() => Hours switch
    {
        < 1 => $"{Math.Max(1, Math.Round(Hours * 60))}m",
        < 48 => $"{Math.Round(Hours)}h",
        _ => $"{Math.Round(Hours / 24)}d"
    };

    private static bool IsSame(double a, double b) => Math.Abs(a - b) < SamePrice;

    private static bool TryParse(string value, out double number)
        => double.TryParse(value, NumberStyles.AllowThousands | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number);

    private static double Multiplier(string suffix) => suffix.ToLowerInvariant() switch
    {
        "k" => 1_000,
        "m" => 1_000_000,
        "b" => 1_000_000_000,
        _ => 1
    };
}
