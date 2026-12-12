using System.Collections.Generic;
using System.Linq;
using Coflnet.Core;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Bazaar.Client.Model;
using Coflnet.Sky.Commands.MC;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// The "For your advisor task:" part of the bazaar panel. Per item: an order entry (same command as the goal flow),
/// the cost of ordering compared to buying instantly, and an instant buy entry for players who do not want to wait.
/// While the player's buy order is still filling only buying the rest instantly is offered. The instant buy entries
/// search the item on the bazaar (<c>/cofl bazaarsearch</c> fills the bazaar search, the player opens the item from
/// the results); the guide then offers both ways to buy on the item's page.
/// </summary>
internal static class AdvisorPanel
{
    internal const string Header = "For your advisor task:";
    /// <summary>Shown wherever buying the rest of a filling buy order instantly is offered.</summary>
    internal const string CancelOrderNote = "Cancel your open buy order first, or you will end up with extra items";
    private const string SearchThenBuy = "Click to search it in the bazaar,\nthen open it and Buy Instantly";
    private const int MaxNameLength = 22;

    /// <summary>Panel lines, empty when nothing is to do.</summary>
    internal static List<DescModification> Lines(IEnumerable<AdvisorItem> items, bool hasCookie, IReadOnlyDictionary<string, ItemPrice> prices)
    {
        var lines = items.Where(i => !string.IsNullOrWhiteSpace(i.Name)).SelectMany(i => Entry(i, hasCookie, prices)).ToList();
        if (lines.Count > 0)
            lines.Insert(0, new DescModification($"{McColorCodes.GRAY}{Header}"));
        return lines;
    }

    private static IEnumerable<DescModification> Entry(AdvisorItem item, bool hasCookie, IReadOnlyDictionary<string, ItemPrice> prices)
    {
        if (item.IsWaiting)
            return [Waiting(item, BazaarBuyCost.Of(prices, item.Tag, item.BuyAmount))];
        if (item.Amount == null)
            return [Search(item)];
        if (item.NothingToDo)
            return [];
        return OrderOrInstant(item, hasCookie, BazaarBuyCost.Of(prices, item.Tag, item.BuyAmount));
    }

    private static IEnumerable<DescModification> OrderOrInstant(AdvisorItem item, bool hasCookie, BazaarBuyCost cost)
    {
        yield return Line($"§a● §6order {item.BuyAmount}x {Short(item.Name)}", "Click to set the amount and open the bazaar page", OrderCommand(item, hasCookie));
        if (cost.Comparison() is { } comparison)
            yield return Line($"  {comparison}", "A buy order is cheaper but waits for sellers,\nbuying instantly gets the items right away");
        yield return Line($"{McColorCodes.YELLOW}  » buy {item.BuyAmount}x instantly", InstantHover(cost), InstantCommand(item));
    }

    /// <summary>"● Moondew: Waiting for your buy order: 5 left · buy the rest now for 1.4M (+12%)", clicking searches the item on the bazaar.</summary>
    private static DescModification Waiting(AdvisorItem item, BazaarBuyCost cost)
    {
        var price = cost.InstantText == null ? "" : $" for {cost.InstantText}" + (cost.ExtraPercentText == null ? "" : $" ({cost.ExtraPercentText})");
        var text = $"§a● §6{Short(item.Name)}{McColorCodes.GRAY}: Waiting for your buy order: {item.OnOrder} left · {McColorCodes.YELLOW}buy the rest now{price}";
        var hover = SearchThenBuy + "\n" + CancelOrderNote;
        return Line(text, hover, InstantCommand(item));
    }

    private static DescModification Search(AdvisorItem item)
        => Line($"§a● §6search {Short(item.Name)}", "Click to search it in the bazaar", InstantCommand(item));

    private static string InstantHover(BazaarBuyCost cost)
        => SearchThenBuy + (cost.ExtraText == null ? "" : $"\nCosts {cost.ExtraText} compared to the order");

    private static string OrderCommand(AdvisorItem item, bool hasCookie)
        => hasCookie ? $"/cofl bzorder {item.BuyAmount} {item.Search}" : $"/cofl bzorder search {item.BuyAmount} {item.Search}";

    /// <summary>Fills the bazaar search with the item; from the results the player opens its page, where the guide offers both ways to buy.</summary>
    internal static string InstantCommand(AdvisorItem item) => $"/cofl bazaarsearch {item.Search}";

    private static string Short(string name) => name.Truncate(MaxNameLength);

    private static DescModification Line(string text, string hover, string onClick = null)
        => new LoreBuilder().AddText(text, hover, onClick).BuildLine();
}
