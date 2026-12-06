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

    /// <summary>The player is shown the confirm screen of the order the context asked for: remember it so the amount is not offered again.</summary>
    /// <param name="request">The request of the screen</param>
    /// <param name="context">What the guide asked for</param>
    /// <param name="shownAmount">The amount the confirm screen shows, null when it could not be read (the guide's amount is used)</param>
    void NoteOrdered(GuideRequest request, GoalGuideContext context, long? shownAmount);
}

/// <summary>
/// Feeds the open bazaar purchases of the advisor's task into the goal guide (<see cref="GoalGuideModifier"/>), so
/// the order screens guide exactly the missing amount the same way they do for goals. Without an open advisor
/// purchase, for non prem+ users and outside the bazaar the goal source decides. Holds no state: everything
/// lives in <see cref="IAdvisorPurchases"/>, so instances can be created per call.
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
        var purchase = open.Purchases.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Name));
        return purchase == null
            ? goals.GetGuideContext(request.McName)
            : ToContext(purchase, BoosterCookieService.HasCookie(request.Settings, open.Cookie));
    }

    /// <summary>The bazaar and the order screens the goal guide handles, advisor purchases are not guided anywhere else.</summary>
    internal static bool IsBazaarScreen(string chestName)
    {
        var title = Regex.Replace(chestName ?? "", "§.", string.Empty).Trim();
        return title.StartsWith("Bazaar", StringComparison.OrdinalIgnoreCase) || title.Contains('➜')
            || OrderScreens.Contains(title, StringComparer.OrdinalIgnoreCase);
    }

    private static GoalGuideContext ToContext(PlayerState.Client.Model.StepPurchase purchase, bool hasCookie)
    {
        var quantity = purchase.Amount ?? 0;
        var step = new GoalStep { Id = AdvisorStepId, Kind = StepKind.BuyOrder, ItemTag = purchase.Tag, Quantity = quantity };
        var search = BazaarUtils.GetSearchValue(purchase.Tag, purchase.Name);
        return new GoalGuideContext(step, StepKind.BuyOrder, purchase.Name, search, quantity, hasCookie);
    }

    /// <inheritdoc/>
    public void NoteOrdered(GuideRequest request, GoalGuideContext context, long? shownAmount)
    {
        if (context?.Step?.Id == AdvisorStepId)
            advisor.NoteOrdered(request.UserId, request.McName, context.Step.ItemTag, shownAmount ?? context.Quantity);
    }

    /// <inheritdoc/>
    public Task MarkOrdered(string mcName, string stepId) => goals.MarkOrdered(mcName, stepId);
}
