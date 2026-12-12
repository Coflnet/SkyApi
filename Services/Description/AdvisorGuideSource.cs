using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Commands.Shared.Goals;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>What a description request knows about who is looking at which screen.</summary>
/// <param name="UserId">Coflnet user id of the player</param>
/// <param name="McName">Minecraft name</param>
/// <param name="ChestName">Title of the open screen</param>
/// <param name="Account">Subscription of the user, the advisor is prem+ only</param>
/// <param name="Settings">Description settings of the request (the NoCookie decision)</param>
public record GuideRequest(string UserId, string McName, string ChestName, AccountInfo Account, DescriptionSetting Settings);

/// <summary>A guide source that knows the user, so the advisor's state can be read without per request instances.</summary>
public interface IAdvisorGuideSource : IGoalGuideSource
{
    /// <summary>Loads the goals and, for prem+ users on bazaar screens, the advisor purchases. Never throws.</summary>
    Task EnsureLoaded(string userId, string mcName, AccountInfo account, string chestName);

    /// <summary>First actionable step for the screen: the advisor purchase on bazaar screens, otherwise the goal's.</summary>
    GoalGuideContext GetGuideContext(GuideRequest request);

    /// <summary>The player confirms a purchase of the advisor's item: the bazaar screens of the next seconds load fresh snapshots.</summary>
    void Refresh(GuideRequest request);
}

/// <summary>
/// Feeds the open bazaar purchases of the advisor's task into the goal guide (<see cref="GoalGuideModifier"/>), so
/// the bazaar screens guide exactly the missing amount the same way they do for goals. An advisor purchase can be
/// ordered or bought instantly (<see cref="OffersInstantBuy"/>), while the player's buy order is filling only the
/// instant buy of the rest is guided. Without an open advisor purchase, for non prem+ users and outside the bazaar
/// the goal source decides. Holds no state: everything lives in <see cref="IAdvisorPurchases"/>, so instances can be
/// created per call.
/// </summary>
public class AdvisorGuideSource : IAdvisorGuideSource
{
    /// <summary>Id of the synthetic step, it matches no goal step so <see cref="MarkOrdered"/> is a no-op for it.</summary>
    internal const string AdvisorStepId = "advisor";
    private const string Market = "bazaar";
    private static readonly string[] OrderScreens = ["How many do you want?", "How much do you want to pay?", "Confirm Buy Order", "Confirm Instant Buy"];

    private readonly IGoalGuideSource goals;
    private readonly IAdvisorPurchases advisor;

    /// <summary>Creates the source wrapping the goal source.</summary>
    public AdvisorGuideSource(IGoalGuideSource goals, IAdvisorPurchases advisor)
    {
        this.goals = goals;
        this.advisor = advisor;
    }

    /// <inheritdoc/>
    public Task EnsureLoaded(string userId, string mcName) => goals.EnsureLoaded(userId, mcName);

    /// <inheritdoc/>
    public async Task EnsureLoaded(string userId, string mcName, AccountInfo account, string chestName)
    {
        var goalsLoad = goals.EnsureLoaded(userId, mcName);
        if (AdvisorAccess.IsPremPlus(account) && IsBazaarScreen(chestName))
            await advisor.GetOpen(userId, mcName, Market);
        await goalsLoad;
    }

    /// <inheritdoc/>
    public GoalGuideContext GetGuideContext(string mcName) => goals.GetGuideContext(mcName);

    /// <inheritdoc/>
    public GoalGuideContext GetGuideContext(GuideRequest request)
    {
        if (!AdvisorAccess.IsPremPlus(request.Account) || !IsBazaarScreen(request.ChestName))
            return goals.GetGuideContext(request.McName);
        var open = advisor.GetCachedOpen(request.UserId, request.McName, Market);
        var item = open.Purchases.Select(AdvisorItem.From).FirstOrDefault(i => !string.IsNullOrWhiteSpace(i.Name) && !i.NothingToDo);
        return item == null
            ? goals.GetGuideContext(request.McName)
            : ToContext(item, BoosterCookieService.HasCookie(request.Settings, open.Cookie));
    }

    /// <inheritdoc/>
    public void Refresh(GuideRequest request) => advisor.ReadFresh(request.UserId, request.McName);

    /// <summary>The step is an advisor purchase, not a goal step.</summary>
    internal static bool IsAdvisorStep(GoalGuideContext context) => context?.Step?.Id == AdvisorStepId;

    /// <summary>The advisor's buy step, the player chooses between a buy order and buying instantly.</summary>
    internal static bool OffersInstantBuy(GoalGuideContext context) => IsAdvisorStep(context) && context.Kind == StepKind.BuyOrder;

    /// <summary>The advisor's instant buy of what the player's open buy order has not filled yet.</summary>
    internal static bool BuysRestOfOrder(GoalGuideContext context) => IsAdvisorStep(context) && context.Kind == StepKind.InstaBuy;

    /// <summary>The bazaar and the order screens the goal guide handles, advisor purchases are not guided anywhere else.</summary>
    internal static bool IsBazaarScreen(string chestName)
    {
        var title = Regex.Replace(chestName ?? "", "§.", string.Empty).Trim();
        return title.StartsWith("Bazaar", StringComparison.OrdinalIgnoreCase) || title.Contains('➜')
            || OrderScreens.Contains(title, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A buy step for the amount still to order; while the buy order is filling an instant buy of the rest.</summary>
    internal static GoalGuideContext ToContext(AdvisorItem item, bool hasCookie)
    {
        var kind = item.IsWaiting ? StepKind.InstaBuy : StepKind.BuyOrder;
        var quantity = item.BuyAmount;
        var step = new GoalStep { Id = AdvisorStepId, Kind = kind, ItemTag = item.Tag, Quantity = quantity };
        return new GoalGuideContext(step, kind, item.Name, item.Search, quantity, hasCookie);
    }

    /// <inheritdoc/>
    public Task MarkOrdered(string mcName, string stepId) => goals.MarkOrdered(mcName, stepId);
}
