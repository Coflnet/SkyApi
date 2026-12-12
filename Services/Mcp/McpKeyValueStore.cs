using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Short lived values of the MCP server (OAuth codes and tokens, last use of clients), shared by all api instances.</summary>
public interface IMcpKeyValueStore
{
    /// <summary>Stores a value that expires after <paramref name="ttl"/>.</summary>
    Task Set(string key, string value, TimeSpan ttl);
    /// <summary>The value, null if missing or expired.</summary>
    Task<string> Get(string key);
    /// <summary>Gets and deletes the value in one step, so only one caller can redeem it.</summary>
    Task<string> Take(string key);
    /// <summary>Deletes the value.</summary>
    Task Delete(string key);
    /// <summary>Increments a counter, the first increment sets its expiry.</summary>
    Task<long> Increment(string key, TimeSpan ttl);
}

/// <summary>Redis backed <see cref="IMcpKeyValueStore"/>.</summary>
public class RedisMcpKeyValueStore : IMcpKeyValueStore
{
    private readonly IConnectionMultiplexer redis;

    /// <summary>Creates a new instance.</summary>
    public RedisMcpKeyValueStore(IConnectionMultiplexer redis)
    {
        this.redis = redis;
    }

    private IDatabase Db => redis.GetDatabase();

    /// <inheritdoc/>
    public Task Set(string key, string value, TimeSpan ttl) => Db.StringSetAsync(key, value, ttl);

    /// <inheritdoc/>
    public async Task<string> Get(string key) => await Db.StringGetAsync(key);

    /// <inheritdoc/>
    public async Task<string> Take(string key) => await Db.StringGetDeleteAsync(key);

    /// <inheritdoc/>
    public Task Delete(string key) => Db.KeyDeleteAsync(key);

    /// <inheritdoc/>
    public async Task<long> Increment(string key, TimeSpan ttl)
    {
        var count = await Db.StringIncrementAsync(key);
        if (count == 1)
            await Db.KeyExpireAsync(key, ttl);
        return count;
    }
}

/// <summary>In memory <see cref="IMcpKeyValueStore"/> for tests and single instance setups.</summary>
public class MemoryMcpKeyValueStore : IMcpKeyValueStore
{
    private readonly ConcurrentDictionary<string, (string value, DateTime expires)> values = new();

    /// <inheritdoc/>
    public Task Set(string key, string value, TimeSpan ttl)
    {
        values[key] = (value, DateTime.UtcNow + ttl);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<string> Get(string key)
        => Task.FromResult(values.TryGetValue(key, out var entry) && entry.expires > DateTime.UtcNow ? entry.value : null);

    /// <inheritdoc/>
    public Task<string> Take(string key)
        => Task.FromResult(values.TryRemove(key, out var entry) && entry.expires > DateTime.UtcNow ? entry.value : null);

    /// <inheritdoc/>
    public Task Delete(string key)
    {
        values.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<long> Increment(string key, TimeSpan ttl)
    {
        var updated = values.AddOrUpdate(key, _ => ("1", DateTime.UtcNow + ttl),
            (_, old) => old.expires > DateTime.UtcNow ? ((long.Parse(old.value) + 1).ToString(), old.expires) : ("1", DateTime.UtcNow + ttl));
        return Task.FromResult(long.Parse(updated.value));
    }
}
