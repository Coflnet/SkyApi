using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Newtonsoft.Json.Linq;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Permission groups a user can turn on per connected client.</summary>
public static class McpGroups
{
    /// <summary>Public market data, always on.</summary>
    public const string Market = "market";
    /// <summary>Reads data of the user's own account.</summary>
    public const string Account = "account";
    /// <summary>Creates and removes price and auction notifiers.</summary>
    public const string Notifications = "notifications";
    /// <summary>Creates, removes and focuses craft, forge and bazaar goals.</summary>
    public const string Goals = "goals";
    /// <summary>Changes the flip filter, with undo.</summary>
    public const string Filter = "filter";

    /// <summary>Groups that can not be turned off.</summary>
    public static readonly IReadOnlySet<string> AlwaysOn = new HashSet<string> { Market };

    /// <summary>Every group with the text the consent and settings pages show.</summary>
    public static readonly IReadOnlyList<McpGroupInfo> All = new[]
    {
        new McpGroupInfo(Market, "Market data", "Prices, auctions, bazaar, crafts, flips and other public data. Always on.", true),
        new McpGroupInfo(Account, "Your account (read only)",
            "Your inventory, bazaar orders, own flips, notifications, goals and your flip filter, including why flips were blocked.", false),
        new McpGroupInfo(Notifications, "Change notifications",
            "Create and delete price and auction notifiers, sent to the channels you already set up.", false),
        new McpGroupInfo(Goals, "Change goals",
            "Create, delete and focus craft, forge and bazaar goals shown by the mod.", false),
        new McpGroupInfo(Filter, "Change the flip filter",
            "Change min profit and other filter settings and add or remove blacklist and whitelist entries. Every change can be undone.", false),
    };

    /// <summary>The known groups among the given ones, without the always-on ones.</summary>
    public static HashSet<string> Optional(IEnumerable<string> groups)
        => (groups ?? Array.Empty<string>()).Where(g => All.Any(i => i.Id == g) && !AlwaysOn.Contains(g)).ToHashSet();
}

/// <summary>A permission group as the user sees it.</summary>
/// <param name="Id">Id stored in the grant</param>
/// <param name="Name">Short name</param>
/// <param name="Description">What the AI can see with it</param>
/// <param name="AlwaysOn">Whether it can't be turned off</param>
public record McpGroupInfo(string Id, string Name, string Description, bool AlwaysOn);

/// <summary>One function the agent can call from an execute script, e.g. <c>prices.summary</c>.</summary>
/// <param name="Name">Namespace and name, e.g. prices.summary</param>
/// <param name="Group">Permission group, see <see cref="McpGroups"/></param>
/// <param name="Signature">JavaScript signature shown to the agent</param>
/// <param name="Description">What it does, one or two sentences</param>
/// <param name="Returns">Short description of the returned fields</param>
/// <param name="Access">Tier needed, matches the existing endpoint, null if none</param>
/// <param name="Run">Implementation, gets the positional arguments of the call</param>
public record McpFunction(
    string Name,
    string Group,
    string Signature,
    string Description,
    string Returns,
    string Access,
    Func<McpCall, McpArgs, Task<object>> Run)
{
    /// <summary>Extra search words.</summary>
    public string[] Keywords { get; init; } = [];
}

/// <summary>Positional arguments of a function call, parsed from the script.</summary>
public class McpArgs
{
    private readonly JArray args;
    private readonly string function;

    /// <summary>Creates a new instance.</summary>
    public McpArgs(string function, JArray args)
    {
        this.function = function;
        this.args = args ?? new JArray();
    }

    /// <summary>A required string argument.</summary>
    public string String(int index, string name)
    {
        var value = OptionalString(index);
        if (string.IsNullOrWhiteSpace(value))
            throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} ({name}) is required");
        return value;
    }

    /// <summary>An optional string argument.</summary>
    public string OptionalString(int index)
    {
        var token = Get(index);
        return token == null ? null : token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Newtonsoft.Json.Formatting.None);
    }

    /// <summary>An optional integer argument, clamped to the given range.</summary>
    public int Int(int index, int fallback, int min, int max)
    {
        var token = Get(index);
        if (token == null)
            return fallback;
        if (token.Type is not (JTokenType.Integer or JTokenType.Float))
            throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} must be a number");
        return (int)Math.Clamp(token.Value<double>(), min, max);
    }

    /// <summary>An optional object argument as string dictionary, e.g. filters.</summary>
    public Dictionary<string, string> StringMap(int index)
    {
        var token = Get(index);
        if (token == null)
            return new();
        if (token is not JObject obj)
            throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} must be an object like {{ Rarity: \"EPIC\" }}");
        var result = new Dictionary<string, string>();
        foreach (var property in obj.Properties())
            result[property.Name] = property.Value.Type == JTokenType.String ? property.Value.Value<string>() : property.Value.ToString(Newtonsoft.Json.Formatting.None);
        return result;
    }

    /// <summary>An optional object argument, empty if missing.</summary>
    public JObject Object(int index)
    {
        var token = Get(index);
        if (token == null)
            return new JObject();
        return token as JObject ?? throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} must be an object");
    }

    /// <summary>Converts an object argument to a request, unknown fields are refused.</summary>
    public static T To<T>(JObject json)
    {
        try
        {
            return json.ToObject<T>(Newtonsoft.Json.JsonSerializer.Create(new() { MissingMemberHandling = Newtonsoft.Json.MissingMemberHandling.Error }));
        }
        catch (Newtonsoft.Json.JsonException e)
        {
            throw new CoflnetException("invalid_argument", e.Message);
        }
    }

    /// <summary>An argument that may be a string or an object, null unless it is an object.</summary>
    public JObject Object(int index, bool allowString)
    {
        var token = Get(index);
        if (token == null || allowString && token.Type == JTokenType.String)
            return null;
        return Object(index);
    }

    /// <summary>An optional boolean argument.</summary>
    public bool Bool(int index, bool fallback)
    {
        var token = Get(index);
        return token == null ? fallback : token.Type == JTokenType.Boolean ? token.Value<bool>()
            : throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} must be true or false");
    }

    /// <summary>An optional list of strings, a single string is split at commas.</summary>
    public List<string> StringList(int index)
    {
        var token = Get(index);
        if (token == null)
            return new();
        if (token is JArray array)
            return array.Select(t => t.ToString()).ToList();
        return token.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
    }

    /// <summary>A required date, ISO 8601 or unix seconds.</summary>
    public DateTimeOffset Date(int index, string name)
        => OptionalDate(index) ?? throw new CoflnetException("invalid_argument", $"{function}: argument {index + 1} ({name}) is required, e.g. '2026-11-01'");

    /// <summary>An optional date, ISO 8601 or unix seconds.</summary>
    public DateTimeOffset? OptionalDate(int index) => ParseDate(Get(index), $"argument {index + 1}");

    /// <summary>An optional date inside an object argument.</summary>
    public DateTime? DateIn(JObject obj, string key) => ParseDate(obj[key], key)?.UtcDateTime;

    private DateTimeOffset? ParseDate(JToken token, string what)
    {
        if (token == null || token.Type is JTokenType.Null or JTokenType.Undefined)
            return null;
        if (token.Type is JTokenType.Integer or JTokenType.Float)
            return DateTimeOffset.FromUnixTimeSeconds(token.Value<long>());
        if (token.Type == JTokenType.Date)
            return new DateTimeOffset(token.Value<DateTime>().ToUniversalTime());
        if (DateTimeOffset.TryParse(token.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var date))
            return date;
        throw new CoflnetException("invalid_argument", $"{function}: {what} must be a date like '2026-11-01' or '2026-11-01T12:00:00Z'");
    }

    private JToken Get(int index)
    {
        if (index >= args.Count)
            return null;
        var token = args[index];
        return token.Type is JTokenType.Null or JTokenType.Undefined ? null : token;
    }
}
