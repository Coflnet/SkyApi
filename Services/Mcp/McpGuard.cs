using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Newtonsoft.Json;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>One entry of the activity log the user sees in the MCP settings.</summary>
/// <param name="Time">When the call finished</param>
/// <param name="ClientId">Which connected client made it</param>
/// <param name="Tool">search or execute</param>
/// <param name="Functions">Functions the script called, with how often</param>
/// <param name="DurationMs">How long it took</param>
/// <param name="Error">Error if it failed</param>
public record McpActivity(DateTime Time, string ClientId, string Tool, Dictionary<string, int> Functions, long DurationMs, string Error);

/// <summary>
/// Abuse limits and the activity log. The MCP endpoint skips the per IP limits because many users share
/// the IPs of their AI provider, so this flat per user limit is the only one. It is the same for every tier.
/// </summary>
public class McpGuard
{
    /// <summary>Most tool calls (search and execute) per user and minute.</summary>
    public const int CallsPerMinute = 30;
    /// <summary>How many activity entries are kept per user.</summary>
    public const int ActivityEntries = 200;
    private static readonly TimeSpan LockTime = McpSandbox.Timeout + TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ActivityRetention = TimeSpan.FromDays(30);

    private readonly IConnectionMultiplexer redis;

    /// <summary>Creates a new instance.</summary>
    public McpGuard(IConnectionMultiplexer redis)
    {
        this.redis = redis;
    }

    /// <summary>Counts a tool call, throws when the user made too many this minute.</summary>
    public virtual async Task CountCall(int userId)
    {
        var key = $"mcp:rate:{userId}:{DateTime.UtcNow:yyyyMMddHHmm}";
        var db = redis.GetDatabase();
        var count = await db.StringIncrementAsync(key);
        if (count == 1)
            await db.KeyExpireAsync(key, TimeSpan.FromMinutes(2));
        if (count > CallsPerMinute)
            throw new CoflnetException("rate_limited", $"At most {CallsPerMinute} MCP tool calls per minute, wait a moment and combine more work into one execute call");
    }

    /// <summary>Allows one execute call at a time per user, across all api instances.</summary>
    /// <returns>Releases the lock when disposed</returns>
    public virtual async Task<IAsyncDisposable> LockExecute(int userId)
    {
        var key = $"mcp:lock:{userId}";
        var token = Guid.NewGuid().ToString();
        var db = redis.GetDatabase();
        if (!await db.LockTakeAsync(key, token, LockTime))
            throw new CoflnetException("busy", "Another execute call of this user is still running, run them one after another");
        return new Release(db, key, token);
    }

    /// <summary>Adds an entry to the user's activity log.</summary>
    public virtual async Task Log(int userId, McpActivity activity)
    {
        var key = $"mcp:activity:{userId}";
        var db = redis.GetDatabase();
        await db.ListLeftPushAsync(key, JsonConvert.SerializeObject(activity));
        await db.ListTrimAsync(key, 0, ActivityEntries - 1);
        await db.KeyExpireAsync(key, ActivityRetention);
    }

    /// <summary>The newest activity entries of the user.</summary>
    public async Task<List<McpActivity>> GetActivity(int userId, int count = 50)
    {
        var values = await redis.GetDatabase().ListRangeAsync($"mcp:activity:{userId}", 0, Math.Clamp(count, 1, ActivityEntries) - 1);
        return values.Select(v => JsonConvert.DeserializeObject<McpActivity>(v)).ToList();
    }

    /// <summary>Counts how often each function was called.</summary>
    public static Dictionary<string, int> Summarize(IEnumerable<string> functions)
        => functions.GroupBy(f => f).ToDictionary(g => g.Key, g => g.Count());

    private sealed class Release(IDatabase db, string key, string token) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await db.LockReleaseAsync(key, token);
    }
}
