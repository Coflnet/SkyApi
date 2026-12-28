using System;
using Coflnet.Sky.Commands.Shared;

namespace Coflnet.Sky.Api.Services.Tasks.Setups;

/// <summary>
/// Coin taxes taken when selling on the Skyblock markets.
/// The auction fees are in <see cref="FlipInstance.GetFeeRateForStartingBid"/>. Bazaar verified 2026-11-07:
/// https://hypixelskyblock.minecraft.wiki/w/Bazaar (1.25% on all sales, the Bazaar Flipper perk lowers it by at most 0.25%)
/// </summary>
public static class MarketTax
{
    public const double BazaarRate = 0.0125;
    /// <summary>PricesService reports AH sell prices as lowest BIN times this haircut</summary>
    public const double PricesServiceAhHaircut = 0.98;

    /// <summary>Coins kept after selling a BIN auction at the given price</summary>
    public static double NetAh(double listPrice, DateTime? date = null)
        => listPrice <= 0 ? 0 : listPrice * (1 - FlipInstance.GetFeeRateForStartingBid((long)listPrice, date) / 100d);

    /// <summary>Coins kept after a bazaar sale at the given price</summary>
    public static double NetBazaar(double price) => price <= 0 ? 0 : price * (1 - BazaarRate);
}
