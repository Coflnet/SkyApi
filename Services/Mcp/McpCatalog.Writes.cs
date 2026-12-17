using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Api.Models.Bazaar;
using Coflnet.Sky.Api.Models.Notifications;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Core;
using Coflnet.Sky.EventBroker.Client.Model;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Write functions for notifiers and goals, through the controllers of the website and the mod so limits and paywalls stay the same.</summary>
public partial class McpCatalog
{
    private static McpFunction Write(string group, string name, string signature, string description, string returns,
            Func<McpCall, McpArgs, Task<object>> run, params string[] keywords)
        => new(name, group, signature, description, returns, null, run) { Keywords = keywords };

    private static IEnumerable<McpFunction> Writes()
    {
        yield return Write(McpGroups.Notifications, "notifications.add",
            "notifications.add({ topic: string, types: string[], price?: number, filter?: object, targets?: number[] })",
            $"Creates a notifier. topic is an item tag, a player uuid or an auction uuid. types: {string.Join(", ", Enum.GetNames<Listener.SubType>().Skip(1))}. "
            + "targets are channel ids from me.notifications().targets, all channels by default. The notifier limit of the user's tier applies.",
            "{ id, topicId, price, type, filter }", AddNotifier, "alert", "notify", "price alert", "notifier", "subscribe");
        yield return Write(McpGroups.Notifications, "notifications.remove", "notifications.remove(id: number)",
            "Deletes a notifier, the id is from me.notifications().listeners.", "null",
            async (call, a) =>
            {
                var notifications = call.Controller<NotificationController>();
                var id = a.Int(0, 0, 0, int.MaxValue);
                await notifications.RemoveListener((await notifications.ListListeners()).Find(l => l.Id == id)
                    ?? throw new CoflnetException("not_found", $"The user has no notifier {id}"));
                return null;
            }, "alert", "delete", "notifier");

        yield return Write(McpGroups.Goals, "goals.add", "goals.add({ kind: 'craft' | 'forge', itemTag: string, quantity?: number, sell?: boolean })",
            "Creates a craft or forge goal the mod shows with its steps. The first goal becomes the focused one.",
            "{ id, title, rootItemTag, quantity, done, total, ... }",
            async (call, a) => await call.Controller<ModBridgeController>().CreateGoal(McpArgs.To<ModGoalCreateRequest>(a.Object(0))),
            "goal", "craft", "forge", "track", "plan");
        yield return Write(McpGroups.Goals, "goals.remove", "goals.remove(id: string)", "Deletes a goal, the id is from me.goals().", "null",
            async (call, a) => await call.Controller<ModBridgeController>().DeleteGoal(a.String(0, "id")), "goal", "delete");
        yield return Write(McpGroups.Goals, "goals.focus", "goals.focus(id: string)", "Makes a goal the one the mod shows in its hud.", "null",
            async (call, a) => await call.Controller<ModBridgeController>().FocusGoal(a.String(0, "id")), "goal", "focus", "hud");
        yield return Write(McpGroups.Goals, "plan.trackItem",
            "plan.trackItem({ itemTag: string, modes?: string[], investingHorizonHours?: number, budgetCoins?: number })",
            "Plans the bazaar buy order of one item and tracks it in the mod as a guided bazaar flip goal. Only one bazaar goal can be active.",
            "{ itemTag, itemName, entryPrice, ... }",
            async (call, a) => await call.Controller<FlipController>().PostBazaarPlanTrackItem(McpArgs.To<BazaarPlanTrackItemRequest>(a.Object(0)),
                call.Service<BazaarPlanService>(), call.Service<GoalService>(), call.Service<ApiKeyService>()),
            "bazaar", "track", "goal", "flip");
    }

    private record NotifierArgs(string Topic, List<Listener.SubType> Types, long Price, JObject Filter, List<int> Targets);

    private static async Task<object> AddNotifier(McpCall call, McpArgs a)
    {
        var args = McpArgs.To<NotifierArgs>(a.Object(0));
        var type = (args.Types ?? []).Aggregate(Listener.SubType.NONE, (x, y) => x | y);
        if (string.IsNullOrWhiteSpace(args.Topic) || type == Listener.SubType.NONE)
            throw new CoflnetException("invalid_argument", "notifications.add: topic and at least one type are required");
        var notifications = call.Controller<NotificationController>();
        var targets = (await notifications.GetNotifications()).Where(t => args.Targets?.Contains(t.Id) ?? true).ToList();
        if (targets.Count == 0)
            throw new CoflnetException("no_targets", "No matching channel in me.notifications().targets, the user can add one on sky.coflnet.com/notifications");

        // the same two steps as the website: the listener says what to watch, the subscription where to send it
        var listener = await notifications.AddListener(new Listener
        {
            TopicId = args.Topic, Price = args.Price, Type = type, Filter = args.Filter?.ToString(Formatting.None)
        });
        try
        {
            await notifications.AddSubscription(JObject.FromObject(new
            {
                sourceSubIdRegex = listener.Id.ToString(),
                sourceType = "Subscription",
                targets = targets.Select(t => new { id = t.Id, name = t.Name })
            }).ToObject<PublicSubscription>(), call.Service<PremiumTierService>());
        }
        catch
        {
            await notifications.RemoveListener(listener);
            throw;
        }
        return listener;
    }
}
