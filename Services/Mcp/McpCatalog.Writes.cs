using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Api.Models.Bazaar;
using Coflnet.Sky.Api.Models.Notifications;
using Coflnet.Sky.Api.Services.Mod;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.EventBroker.Client.Model;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>
/// Write functions for notifiers and goals. Each one does the same controller calls as the website or the mod,
/// so limits and paywalls stay the same. Nothing here sends anything to the game client.
/// </summary>
public partial class McpCatalog
{
    private static McpFunction Write(string group, string name, string signature, string description, string returns,
            Func<McpCall, McpArgs, Task<object>> run, params string[] keywords)
        => new(name, group, signature, description, returns, null, run) { Keywords = keywords };

    private static IEnumerable<McpFunction> Writes()
    {
        var types = string.Join(", ", Enum.GetNames<Listener.SubType>().Where(n => n != nameof(Listener.SubType.NONE)));
        yield return Write(McpGroups.Notifications, "notifications.add",
            "notifications.add({ topic: string, types: string[], price?: number, filter?: object, targets?: number[] })",
            $"Creates a notifier like the website does. topic is an item tag, a player uuid or an auction uuid. types: {types}. "
            + "It is sent to the given channel ids (from me.notifications().targets), all channels by default. The usual notifier limit of the user's tier applies.",
            "{ id, topicId, price, type, filter }",
            AddNotifier, "alert", "notify", "price alert", "notifier", "subscribe");
        yield return Write(McpGroups.Notifications, "notifications.remove", "notifications.remove(id: number)",
            "Deletes a notifier, the id is from me.notifications().listeners.",
            "{ removed: id }",
            async (call, a) =>
            {
                var id = a.Int(0, 0, 0, int.MaxValue);
                var notifications = call.Controller<NotificationController>();
                var listener = (await notifications.ListListeners()).FirstOrDefault(l => l.Id == id)
                    ?? throw new CoflnetException("not_found", $"The user has no notifier with id {id}, see me.notifications().listeners");
                await notifications.RemoveListener(listener);
                return new { removed = id };
            }, "alert", "delete", "notifier");

        yield return Write(McpGroups.Goals, "goals.add",
            "goals.add(kind: 'craft' | 'forge', tag: string, quantity?: number = 1, sell?: boolean = false)",
            "Creates a craft or forge goal the mod shows with its steps. The first goal becomes the focused one.",
            "{ id, title, rootItemTag, quantity, done, total, ... }",
            async (call, a) => await call.Controller<ModBridgeController>().CreateGoal(new ModGoalCreateRequest
            {
                Kind = a.String(0, "kind"),
                ItemTag = a.String(1, "tag"),
                Quantity = a.Int(2, 1, 1, 100_000),
                Sell = a.Bool(3, false)
            }), "goal", "craft", "forge", "track", "plan");
        yield return Write(McpGroups.Goals, "goals.remove", "goals.remove(id: string)",
            "Deletes a goal, the id is from me.goals().",
            "{ removed: id }",
            async (call, a) =>
            {
                var id = a.String(0, "id");
                McpSandbox.Unwrap(await call.Controller<ModBridgeController>().DeleteGoal(id));
                return new { removed = id };
            }, "goal", "delete");
        yield return Write(McpGroups.Goals, "goals.focus", "goals.focus(id: string)",
            "Makes a goal the one the mod shows in its hud.",
            "{ focused: id }",
            async (call, a) =>
            {
                var id = a.String(0, "id");
                McpSandbox.Unwrap(await call.Controller<ModBridgeController>().FocusGoal(id));
                return new { focused = id };
            }, "goal", "focus", "hud");
        yield return Write(McpGroups.Goals, "plan.trackItem",
            "plan.trackItem(tag: string, options?: { modes?: string[], horizonHours?: number, budget?: number })",
            "Plans the bazaar buy order of one item for the user and tracks it in the mod as a guided bazaar flip goal, like the track button of the bazaar planner. "
            + "Only one bazaar goal can be active.",
            "{ itemTag, entryPrice, amount, ... }",
            async (call, a) =>
            {
                var o = a.Object(1);
                return await call.Controller<FlipController>().PostBazaarPlanTrackItem(new BazaarPlanTrackItemRequest
                {
                    ItemTag = a.String(0, "tag"),
                    Modes = (o["modes"] as JArray)?.Select(m => m.ToString()).ToList(),
                    InvestingHorizonHours = o.Value<int?>("horizonHours"),
                    BudgetCoins = o.Value<long?>("budget")
                }, call.Service<BazaarPlanService>(), call.Service<GoalService>(), call.Service<ApiKeyService>());
            }, "bazaar", "plan", "track", "goal", "flip");
    }

    private static async Task<object> AddNotifier(McpCall call, McpArgs a)
    {
        var o = a.Object(0);
        var topic = o.Value<string>("topic");
        if (string.IsNullOrWhiteSpace(topic))
            throw new CoflnetException("invalid_argument", "notifications.add: topic is required, e.g. an item tag like 'HYPERION'");
        var type = Listener.SubType.NONE;
        foreach (var name in (o["types"] as JArray)?.Select(t => t.ToString()) ?? [])
            type |= Enum.TryParse<Listener.SubType>(name, true, out var flag) && flag != Listener.SubType.NONE
                ? flag
                : throw new CoflnetException("invalid_argument", $"notifications.add: unknown type {name}, use {string.Join(", ", Enum.GetNames<Listener.SubType>().Skip(1))}");
        if (type == Listener.SubType.NONE)
            throw new CoflnetException("invalid_argument", "notifications.add: give at least one type, e.g. ['PriceLowerThan']");
        var filter = o["filter"] switch
        {
            JObject f => f.ToString(Newtonsoft.Json.Formatting.None),
            JValue { Type: JTokenType.String } s => s.Value<string>(),
            _ => null
        };

        var notifications = call.Controller<NotificationController>();
        var channels = await notifications.GetNotifications();
        var wanted = (o["targets"] as JArray)?.Select(t => t.Value<int>()).ToHashSet();
        var targets = channels.Where(c => wanted == null || wanted.Contains(c.Id)).ToList();
        if (targets.Count == 0)
            throw new CoflnetException("no_targets", wanted == null
                ? "The user has no notification channel yet, they can add one on sky.coflnet.com/notifications"
                : "None of the given target ids belong to the user, see me.notifications().targets");

        // the same two steps as the website: the listener says what to watch, the subscription where to send it
        var listener = await notifications.AddListener(new Listener { TopicId = topic, Price = o.Value<long?>("price") ?? 0, Type = type, Filter = filter });
        try
        {
            var subscription = new JObject
            {
                ["sourceSubIdRegex"] = listener.Id.ToString(),
                ["sourceType"] = "Subscription",
                ["targets"] = new JArray(targets.Select(t => new JObject { ["id"] = t.Id, ["name"] = t.Name ?? "", ["isDisabled"] = false, ["priority"] = 0 }))
            }.ToObject<PublicSubscription>();
            await notifications.AddSubscription(subscription, call.Service<PremiumTierService>());
        }
        catch
        {
            // a notifier without channels would count against the limit without ever being sent
            await notifications.RemoveListener(listener);
            throw;
        }
        return listener;
    }
}
