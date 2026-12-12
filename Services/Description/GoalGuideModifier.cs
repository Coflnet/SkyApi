using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Commands.MC;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Commands.Shared.Goals;
using Coflnet.Sky.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// Guides the player through the next actionable step of their focused goal: outlines the slot to
/// click on the current screen, adds a "Step:" line to the side panel and offers the amount on sign
/// screens. Everything is read from the goal cache, <see cref="Apply"/> never touches the network.
/// </summary>
public class GoalGuideModifier : ICustomModifier
{
    private const string OutlineColor = "00FF00";
    private readonly Func<IGoalGuideSource> sourceFactory;

    /// <summary>Creates a modifier resolving the goal service lazily from DI.</summary>
    public GoalGuideModifier() : this(() => new AdvisorGuideSource(DiHandler.GetService<GoalService>(), DiHandler.GetService<IAdvisorPurchases>()))
    {
    }

    /// <summary>Creates a modifier with an explicit goal source (tests).</summary>
    public GoalGuideModifier(Func<IGoalGuideSource> sourceFactory)
    {
        this.sourceFactory = sourceFactory;
    }

    /// <summary>The step must not hide the info panel of the screen it is shown on.</summary>
    public bool AbsorbsPreviousPanel => true;

    /// <inheritdoc/>
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        if (string.IsNullOrWhiteSpace(preRequest.mcName) || preRequest.userId == null)
            return;
        preRequest.ToLoad["goalGuide"] = EnsureLoaded(preRequest);
    }

    private async Task<string> EnsureLoaded(ModDescriptionService.PreRequestContainer preRequest)
    {
        try
        {
            var idTask = preRequest.userId;
            if (await Task.WhenAny(idTask, Task.Delay(TimeSpan.FromSeconds(3))) != idTask)
                return "";
            var userId = await idTask;
            if (!string.IsNullOrEmpty(userId))
                await Load(sourceFactory(), userId, preRequest);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error loading goal guide: " + ex.Message);
        }
        return "";
    }

    private static async Task Load(IGoalGuideSource source, string userId, ModDescriptionService.PreRequestContainer preRequest)
    {
        if (source is not IAdvisorGuideSource advisorSource)
        {
            await source.EnsureLoaded(userId, preRequest.mcName);
            return;
        }
        var account = await AdvisorAccess.WithTimeout(preRequest.accountInfo, TimeSpan.FromSeconds(1));
        await advisorSource.EnsureLoaded(userId, preRequest.mcName, account, preRequest.inventory?.ChestName);
    }

    private static GoalGuideContext GetContext(IGoalGuideSource source, DataContainer data)
    {
        if (source is not IAdvisorGuideSource advisorSource)
            return source?.GetGuideContext(data.mcName);
        return advisorSource.GetGuideContext(Request(data));
    }

    private static GuideRequest Request(DataContainer data)
        => new(data.userId, data.mcName, data.inventory?.ChestName, data.accountInfo, data.inventory?.Settings);

    /// <summary>
    /// The player is about to buy the advisor's item: the bazaar screens of the next seconds read fresh snapshots
    /// (SkyUserState counts the order from chat) instead of the cached amount, the confirm screen itself is shown
    /// before the click.
    /// </summary>
    private static void RefreshOnConfirm(IGoalGuideSource source, Screen s, GoalGuideContext ctx, DataContainer data)
    {
        if (source is not IAdvisorGuideSource advisorSource || !AdvisorGuideSource.IsAdvisorStep(ctx))
            return;
        if ((s.Is("Confirm Buy Order") || s.Is("Confirm Instant Buy")) && s.MatchesItem(ctx))
            advisorSource.Refresh(Request(data));
    }

    /// <inheritdoc/>
    public void Apply(DataContainer data)
    {
        try
        {
            if (string.IsNullOrEmpty(data?.mcName) || data.mods == null)
                return;
            var source = sourceFactory();
            var ctx = GetContext(source, data);
            if (ctx == null)
                return;
            var screen = new Screen(data);
            RefreshOnConfirm(source, screen, ctx, data);
            var guide = ctx.Kind switch
            {
                StepKind.BuyOrder when AdvisorGuideSource.OffersInstantBuy(ctx) => OrderOrInstant(screen, ctx, data),
                StepKind.BuyOrder => BuyOrder(screen, ctx, data),
                StepKind.InstaBuy when AdvisorGuideSource.BuysRestOfOrder(ctx) => WithCancelOrderNote(InstaBuy(screen, ctx)),
                StepKind.InstaBuy => InstaBuy(screen, ctx),
                StepKind.Auction => Auction(screen, ctx),
                StepKind.Npc => new Guide($"Buy {ctx.Quantity}x {ctx.ItemName} from the NPC" + (string.IsNullOrEmpty(ctx.Step.Note) ? "" : $" ({ctx.Step.Note})")),
                StepKind.Craft => Craft(screen, ctx),
                StepKind.Forge => Forge(screen, ctx),
                StepKind.Sell => Sell(screen, ctx),
                _ => null
            };
            if (guide == null)
                return;
            guide = WithMarginWarning(guide, ctx);
            Mark(data, guide);
            var lines = new List<DescModification>
            {
                new LoreBuilder().AddText($"{McColorCodes.GOLD}Step: {McColorCodes.WHITE}{guide.Hint}", guide.Hover, guide.OnClick).BuildLine()
            };
            if (guide.Fill != null)
                lines.Add(guide.Fill);
            data.mods.Add(lines);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error applying goal guide: " + ex);
        }
    }

    /// <summary>What the guide shows on the screen.</summary>
    /// <param name="Hint">Text of the "Step:" line</param>
    /// <param name="Slot">Slot to outline</param>
    /// <param name="OnClick">Command of the step line</param>
    /// <param name="Hover">Hover of the step line</param>
    /// <param name="Fill">Extra line filling a sign</param>
    /// <param name="Marks">Further slots to outline, each with a lore line, when the player has a choice</param>
    private sealed record Guide(string Hint, int? Slot = null, string OnClick = null, string Hover = null, DescModification Fill = null,
        IReadOnlyList<SlotHint> Marks = null);

    /// <summary>A slot to outline with a short line appended to its lore.</summary>
    private sealed record SlotHint(int Slot, string Lore);

    private static void Mark(DataContainer data, Guide guide)
    {
        if (guide.Slot is int slot)
            Highlight(data, slot);
        foreach (var mark in guide.Marks ?? [])
        {
            if (Highlight(data, mark.Slot))
                data.mods[mark.Slot].Add(new DescModification(DescModification.ModType.APPEND, 0, mark.Lore));
        }
    }

    private static bool Highlight(DataContainer data, int slot)
    {
        if (slot < 0 || slot >= data.mods.Count)
            return false;
        data.mods[slot].Add(new DescModification(DescModification.ModType.HIGHLIGHT, -1, OutlineColor));
        return true;
    }

    /// <summary>Buying the rest of a filling buy order instantly: the order has to be cancelled first.</summary>
    private static Guide WithCancelOrderNote(Guide guide)
        => guide with
        {
            Hint = guide.Hint + $" {McColorCodes.RED}(cancel your buy order first)",
            Hover = (guide.Hover == null ? "" : guide.Hover + "\n") + AdvisorPanel.CancelOrderNote
        };

    /// <summary>Same warning as the hud line when the buy price leaves no margin after the sell tax.</summary>
    private static Guide WithMarginWarning(Guide guide, GoalGuideContext ctx)
        => ctx.Kind == StepKind.BuyOrder && BazaarFlipProgress.NoMargin(ctx.Plan, ctx.Step.UnitPrice)
            ? guide with { Hint = BazaarFlipProgress.NoMarginWarning + McColorCodes.WHITE + guide.Hint }
            : guide;

    private static Guide BuyOrder(Screen s, GoalGuideContext ctx, DataContainer data)
    {
        var qty = ctx.Quantity;
        if (s.IsProductPage && s.IsProductOf(ctx))
            return new Guide($"Click Create Buy Order ({AmountOf(ctx)})", s.Find("Create Buy Order", 15));
        if (s.Is("How many do you want?") && s.MatchesItem(ctx))
        {
            var slot = s.Find("Custom Amount", 16);
            if (qty <= 0)
                return new Guide("Custom Amount -> enter how many you need", slot);
            return new Guide($"Custom Amount -> enter {qty}", slot, Fill: FillSign(data, s, qty, slot, $"{McColorCodes.GRAY}[set {McColorCodes.YELLOW}{qty:N0}{McColorCodes.GRAY}]"));
        }
        if (s.Is("How much do you want to pay?") && s.MatchesItem(ctx))
        {
            // bazaar plan goals carry the planned entry price, the custom price slot enters exactly that. The price of a craft
            // goal is the crafts estimate from when the goal was created, it can lie far below the order book and Hypixel
            // refuses it ("Underbidding too much!"), so those goals bid one tick above the current top order.
            var customSlot = ctx.Plan != null && ctx.Step.UnitPrice.HasValue ? s.Find("Custom Price", -1) : -1;
            if (customSlot >= 0)
            {
                var entry = FormatPrice(ctx.Step.UnitPrice.Value);
                return new Guide($"Custom price -> enter {entry}", customSlot,
                    Fill: FillSign(s.Data, s, entry, customSlot, $"{McColorCodes.GRAY}[set price {McColorCodes.YELLOW}{entry}{McColorCodes.GRAY}]", "per unit", "Custom Price"));
            }
            return new Guide($"Pick Top Order +0.1{TopOrderBid(s)} to be first in line", s.Find("Top Order +0.1", 12));
        }
        if (s.Is("Confirm Buy Order") && s.MatchesItem(ctx))
            return new Guide("Confirm the order", s.FindConfirm());
        return ctx.HasCookie && qty > 0
            ? new Guide($"Open the bazaar page: /cofl bzorder {qty} {ctx.SearchName}", OnClick: $"/cofl bzorder {qty} {ctx.SearchName}", Hover: "Click to open the bazaar page")
            : new Guide("Open the bazaar and use the search", OnClick: $"/cofl bazaarsearch {ctx.SearchName}", Hover: $"Click to search {ctx.ItemName}");
    }

    /// <summary>" (251.1)": the price the Top Order +0.1 button sets, empty when the screen lists no top orders.</summary>
    private static string TopOrderBid(Screen s)
        => BazaarTopOrderReader.ReadBuyPriceScreen(s.Data.Items, DateTime.UtcNow) is { Price: > 0 } top
            ? $" ({FormatPrice(BazaarFlipProgress.RoundToTick(top.Price + BazaarFlipProgress.PriceTick))})"
            : "";

    /// <summary>"12x Moondew", just the name when the amount is not known.</summary>
    private static string AmountOf(GoalGuideContext ctx) => ctx.Quantity > 0 ? $"{ctx.Quantity}x {ctx.ItemName}" : ctx.ItemName;

    /// <summary>
    /// A buy the player may order or buy instantly (advisor): the product page offers both with their prices, the
    /// Instant Buy screens follow the instant buy flow, every other screen the buy order flow.
    /// </summary>
    private static Guide OrderOrInstant(Screen s, GoalGuideContext ctx, DataContainer data)
    {
        if (s.IsProductPage && s.IsProductOf(ctx))
            return ChooseHowToBuy(s, ctx, BazaarBuyCost.Of(data.bazaarPrices, ctx.Step.ItemTag, ctx.Quantity));
        if ((s.IsInstantBuyAmount && s.IsProductOf(ctx)) || (s.Is("Confirm Instant Buy") && s.MatchesItem(ctx)))
            return InstaBuy(s, ctx);
        return BuyOrder(s, ctx, data);
    }

    /// <summary>"Create Buy Order (12x Moondew, ~1.2M) or Buy Instantly (1.4M, +12%, +150.0K)", both buttons outlined.</summary>
    private static Guide ChooseHowToBuy(Screen s, GoalGuideContext ctx, BazaarBuyCost cost)
    {
        var order = $"Create Buy Order ({Join(AmountOf(ctx), cost.OrderText)})";
        var instant = "Buy Instantly" + (Join(cost.InstantText, cost.ExtraText) is { Length: > 0 } price ? $" ({price})" : "");
        var marks = new List<SlotHint>
        {
            new(s.Find("Create Buy Order", 15), $"{McColorCodes.GREEN}Advisor: {McColorCodes.GRAY}" + Join(cost.OrderText, "cheaper but waits for sellers")),
            new(s.Find("Buy Instantly", 10), $"{McColorCodes.GREEN}Advisor: {McColorCodes.GRAY}right away" + InstantPrice(cost))
        };
        return new Guide($"{order} or {instant}", Marks: marks);
    }

    /// <summary>" for 1.4M (+12%, +150.0K)", empty without a price.</summary>
    private static string InstantPrice(BazaarBuyCost cost)
        => cost.InstantText == null ? "" : $" for {cost.InstantText}" + (cost.ExtraText == null ? "" : $" ({cost.ExtraText})");

    private static string Join(params string[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p)));

    private static Guide InstaBuy(Screen s, GoalGuideContext ctx)
    {
        var qty = ctx.Quantity;
        if (s.IsProductPage && s.IsProductOf(ctx))
            return new Guide($"Click Buy Instantly ({qty}x {ctx.ItemName})", s.Find("Buy Instantly", 10));
        if (s.IsInstantBuyAmount && s.IsProductOf(ctx))
        {
            var slot = s.Find("Custom Amount", 16);
            if (qty <= 0)
                return new Guide("Custom Amount -> enter how many you need", slot);
            var cap = InstantBuyMaxAmount.ParseMaxAmountFromText(s.TextAt(slot));
            var amount = InstantBuyMaxAmount.CapAmount(qty, cap);
            return new Guide($"Custom Amount -> enter {amount}", slot,
                Fill: FillSign(s.Data, s, amount, slot, $"{McColorCodes.GRAY}[buy {McColorCodes.YELLOW}{amount:N0}{McColorCodes.GRAY}]"));
        }
        if (s.Is("Confirm Instant Buy"))
            return new Guide("Confirm the purchase", s.FindConfirm());
        var cmd = ctx.HasCookie ? $"/bz {ctx.SearchName}" : $"/cofl bazaarsearch {ctx.SearchName}";
        return new Guide($"Open the bazaar page of {ctx.ItemName} and buy {qty}x instantly", OnClick: cmd, Hover: "Click to open the bazaar page");
    }

    private static Guide Auction(Screen s, GoalGuideContext ctx)
    {
        if (s.Is("Confirm Purchase"))
            return new Guide("Confirm the purchase", s.Find("Confirm Purchase", 11));
        if (s.Is("BIN Auction View") && s.TagAt(13) == ctx.Step.ItemTag)
            return new Guide($"Buy {ctx.ItemName} now", s.Find("Buy Item Right Now", 31));
        if (ctx.Offer == null)
            return OpenAuctionHouse(ctx, $"Buy {ctx.ItemName} on the auction house", $"Buy {ctx.ItemName}");
        var price = $"({GoalHud.ShortPrice(ctx.Offer.Price)}{ProfitNote(ctx)})";
        var hint = $"Buy {ctx.ItemName} on the auction house {price}";
        return ctx.Offer.ViewCommand() is { } command
            ? new Guide(hint, OnClick: command, Hover: "Click to view the cheapest auction")
            : OpenAuctionHouse(ctx, hint, $"Buy {ctx.ItemName} {price}");
    }

    /// <summary>/ah needs a booster cookie, without one the hint only says where to go.</summary>
    private static Guide OpenAuctionHouse(GoalGuideContext ctx, string hint, string noCookieHint)
        => ctx.HasCookie
            ? new Guide(hint, OnClick: "/ah", Hover: "Click to open the auction house")
            : new Guide(noCookieHint + GoalHud.AtAuctionMaster, Hover: GoalHud.NoCookieAuctionHover);

    private static string ProfitNote(GoalGuideContext ctx)
        => GoalHud.PriceDifference(ctx.Step, ctx.Offer) switch
        {
            > 0 and var diff => $", {GoalHud.ShortPrice(diff)} less profit than planned",
            < 0 and var diff => $", {GoalHud.ShortPrice(-diff)} more profit than planned",
            _ => ""
        };

    private static Guide Craft(Screen s, GoalGuideContext ctx)
    {
        if (s.Is("Craft Item"))
        {
            var output = s.FindByTag(ctx.Step.ItemTag);
            if (output >= 0)
                return new Guide($"Take {ctx.ItemName} from the output", output);
            return new Guide("Place the ingredients in a crafting table (/craft)");
        }
        if (s.Contains("Recipe"))
            return new Guide("Place the ingredients in a crafting table (/craft)", OnClick: "/craft", Hover: "Click to open the crafting table");
        return new Guide($"Craft {ctx.ItemName}", OnClick: BazaarUtils.RecipeCommand(ctx.Step.ItemTag, ctx.ItemName), Hover: "Click to view the recipe");
    }

    private static Guide Forge(Screen s, GoalGuideContext ctx)
    {
        if (s.Contains("The Forge") || s.Contains("Select Process"))
            return new Guide($"Select {ctx.ItemName}", s.FindOrNone(ctx.ItemName));
        return new Guide("Go to the Forge", OnClick: "/warp forge", Hover: "Click to warp to the forge");
    }

    /// <summary>The hud's price format without grouping, so it can be typed into the sign.</summary>
    private static string FormatPrice(double price) => GoalHud.OrderPrice(price, grouping: false);

    private static Guide Sell(Screen s, GoalGuideContext ctx)
    {
        var at = ctx.Step.UnitPrice is { } exit ? $" @ {FormatPrice(exit)}" : "";
        if (s.Is("Create BIN Auction"))
            return new Guide($"Set the price of {ctx.ItemName} (see the price suggestion)");
        var bazaar = s.Data.bazaarPrices?.ContainsKey(ctx.Step.ItemTag ?? "") ?? false;
        if (!ctx.HasCookie)
            return bazaar
                ? new Guide($"List {ctx.ItemName}{at}" + GoalHud.AtBazaar, Hover: GoalHud.NoCookieBazaarHover)
                : new Guide($"List {ctx.ItemName}{at}" + GoalHud.AtAuctionMaster, Hover: GoalHud.NoCookieAuctionHover);
        return bazaar
            ? new Guide($"List {ctx.ItemName}{at}", OnClick: $"/bz {ctx.SearchName}", Hover: "Click to open the bazaar page")
            : new Guide($"List {ctx.ItemName}{at}", OnClick: "/ah", Hover: "Click to open the auction house");
    }

    private static DescModification FillSign(DataContainer data, Screen s, long amount, int slot, string text)
        => FillSign(data, s, amount.ToString(CultureInfo.InvariantCulture), slot, text, "to order", "Custom Amount");

    private static DescModification FillSign(DataContainer data, Screen s, string value, int slot, string text, string signLine, string defaultButton)
    {
        var hover = $"{McColorCodes.GRAY}Fills the sign with {McColorCodes.YELLOW}{value}";
        var builder = new LoreBuilder();
        if (data.inventory != null && data.inventory.Version >= 4)
            builder.AddFillSign(text, signLine, value, s.NameAt(slot) ?? defaultButton, slot, hover);
        else
            builder.AddText(text, hover + $"\n{McColorCodes.AQUA}Click to copy, then paste it into {defaultButton}", $"copy:{value}");
        return builder.BuildLine();
    }

    /// <summary>Read access to the slots of the open screen, from the uploaded items.</summary>
    private sealed class Screen
    {
        public DataContainer Data { get; }
        private readonly string title;

        public Screen(DataContainer data)
        {
            Data = data;
            title = Strip(data.inventory?.ChestName ?? "");
        }

        private int Count => Math.Max(Data.Items?.Count ?? 0, Data.auctionRepresent?.Count ?? 0);

        public bool Is(string name) => title.Equals(name, StringComparison.OrdinalIgnoreCase);
        public bool Contains(string part) => title.Contains(part, StringComparison.OrdinalIgnoreCase);
        public bool IsInstantBuyAmount => title.Contains('➜') && title.TrimEnd().EndsWith("Instant Buy", StringComparison.OrdinalIgnoreCase);

        public bool IsProductPage => title.Contains('➜') && !IsInstantBuyAmount
            && (IndexOf("Buy Instantly") >= 0 || IndexOf("Create Buy Order") >= 0 || IndexOf("Sell Instantly") >= 0);

        public string NameAt(int i)
        {
            if (i < 0)
                return null;
            var name = i < (Data.Items?.Count ?? 0) ? Data.Items[i]?.ItemName : null;
            if (string.IsNullOrEmpty(name) && i < (Data.auctionRepresent?.Count ?? 0))
                name = Data.auctionRepresent[i].auction?.ItemName;
            return string.IsNullOrEmpty(name) ? null : name;
        }

        public string TagAt(int i)
        {
            if (i < 0)
                return null;
            var tag = i < (Data.Items?.Count ?? 0) ? Data.Items[i]?.Tag : null;
            if (string.IsNullOrEmpty(tag) && i < (Data.auctionRepresent?.Count ?? 0))
                tag = Data.auctionRepresent[i].auction?.Tag;
            return string.IsNullOrEmpty(tag) ? null : tag;
        }

        public string TextAt(int i)
        {
            if (i < 0)
                return "";
            var text = i < (Data.Items?.Count ?? 0) ? Data.Items[i]?.Description : null;
            if (string.IsNullOrEmpty(text) && i < (Data.auctionRepresent?.Count ?? 0))
                text = string.Join('\n', Data.auctionRepresent[i].desc ?? Array.Empty<string>());
            return (text ?? "") + "\n" + (NameAt(i) ?? "");
        }

        public int IndexOf(string name)
        {
            for (int i = 0; i < Count; i++)
                if (NameAt(i) is { } n && Strip(n).Contains(name, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        /// <summary>Slot by item name, else the known index (when it exists on this screen).</summary>
        public int Find(string name, int fallback)
        {
            var index = IndexOf(name);
            return index >= 0 ? index : fallback < Count ? fallback : -1;
        }

        public int FindOrNone(string name) => IndexOf(name);

        public int FindConfirm()
        {
            for (int i = 0; i < Count; i++)
                if (NameAt(i) is { } n && Strip(n) is var s && (s.Contains("Confirm", StringComparison.OrdinalIgnoreCase) || s.Contains("Buy Order", StringComparison.OrdinalIgnoreCase)))
                    return i;
            return 13 < Count ? 13 : -1;
        }

        public int FindByTag(string tag)
        {
            if (tag == null)
                return -1;
            for (int i = 0; i < Count; i++)
                if (TagAt(i) == tag)
                    return i;
            return -1;
        }

        /// <summary>
        /// Product page / instant buy screen of the item the step is about. A product shown in the item slot decides by
        /// tag; otherwise a title segment must be exactly the item name ("Enchanted Diamond Block ➜ Instant Buy" is
        /// not "Enchanted Diamond"), or the item is the tag most items on the screen carry.
        /// </summary>
        public bool IsProductOf(GoalGuideContext ctx)
        {
            var shown = TagAt(13);
            if (shown != null && (shown == ctx.Step.ItemTag || IsBazaarProduct(shown)))
                return shown == ctx.Step.ItemTag;
            return TitleNames(ctx.ItemName) || (ctx.Step.ItemTag != null && MostShownTag() == ctx.Step.ItemTag);
        }

        private bool TitleNames(string itemName)
        {
            var name = Strip(itemName).Trim();
            return name.Length > 0 && title.Split('➜').Any(part => part.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        private string MostShownTag()
            => Data.auctionRepresent?.Select(a => a.auction?.Tag).Where(t => !string.IsNullOrEmpty(t))
                .GroupBy(t => t).OrderByDescending(g => g.Count()).FirstOrDefault()?.Key;

        private bool IsBazaarProduct(string tag) => Data.bazaarPrices?.ContainsKey(tag) ?? false;

        /// <summary>
        /// Screens without the item in the title: true when the item is shown, or when the screen shows
        /// no other bazaar product (so it can't be a different order).
        /// </summary>
        public bool MatchesItem(GoalGuideContext ctx)
        {
            var otherProduct = false;
            for (int i = 0; i < Count; i++)
            {
                var tag = TagAt(i);
                if (tag != null && tag == ctx.Step.ItemTag)
                    return true;
                if (tag != null && IsBazaarProduct(tag))
                {
                    // another product whose name contains ours ("Enchanted Diamond Block") is not our item
                    otherProduct = true;
                    continue;
                }
                if (NameAt(i) is { } n && ctx.ItemName != null && Strip(n).Contains(Strip(ctx.ItemName), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return !otherProduct;
        }
    }

    private static string Strip(string input) => Regex.Replace(input ?? "", "§.", string.Empty);
}
