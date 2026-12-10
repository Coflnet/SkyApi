using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>MCP settings of one user: the connected clients and what each may do.</summary>
public class McpSettings
{
    /// <summary>Connected clients.</summary>
    [JsonProperty("clients")]
    public List<McpClientGrant> Clients { get; set; } = new();
}

/// <summary>One connected client (an AI app or api key) and the permission groups the user gave it.</summary>
public class McpClientGrant
{
    /// <summary>Stable id, api-key:ab12cd34 or oauth:mcp_...</summary>
    [JsonProperty("id")]
    public string Id { get; set; }
    /// <summary>Name shown in the settings, for OAuth clients the name the app registered with.</summary>
    [JsonProperty("name")]
    public string Name { get; set; }
    /// <summary>Host the app receives its login at, only for OAuth clients. Unlike the name it can't be chosen freely.</summary>
    [JsonProperty("host")]
    public string Host { get; set; }
    /// <summary>Permission groups besides the always-on ones, see <see cref="McpGroups"/>.</summary>
    [JsonProperty("groups")]
    public HashSet<string> Groups { get; set; } = new();
    /// <summary>When the client was first seen.</summary>
    [JsonProperty("createdAt")]
    public DateTime CreatedAt { get; set; }
    /// <summary>Last call before the per client value in the key value store existed, the settings api reports the newer one.</summary>
    [JsonProperty("lastUsed")]
    public DateTime LastUsed { get; set; }
    /// <summary>Access ends at this time, null for never.</summary>
    [JsonProperty("expiresAt")]
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Set when the user revoked the client.</summary>
    [JsonProperty("revoked")]
    public bool Revoked { get; set; }
    /// <summary>Raised on every consent and revoke, OAuth tokens of an older version stop working.</summary>
    [JsonProperty("version")]
    public int Version { get; set; }

    /// <summary>Whether this client logged in with OAuth.</summary>
    [JsonIgnore]
    public bool IsOAuth => Id?.StartsWith(McpSettingsStore.OAuthPrefix) ?? false;
}

/// <summary>
/// Stores <see cref="McpSettings"/> in the settings service, next to the user's other settings.
/// The settings are only written on user actions (consent, edit, revoke) and the first use of an api key,
/// the last use of a client is kept in the key value store so calls of connected clients don't write the settings.
/// The writes are read-modify-write without locking: a user action at the same moment as an api key's very first call can be lost.
/// </summary>
public class McpSettingsStore
{
    /// <summary>Settings key.</summary>
    public const string Key = "mcp";
    /// <summary>Id prefix of clients connected with OAuth.</summary>
    public const string OAuthPrefix = "oauth:";
    /// <summary>Id prefix of clients using an api key.</summary>
    public const string ApiKeyPrefix = "api-key:";
    private static readonly TimeSpan LastUsedRetention = TimeSpan.FromDays(90);
    private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(5);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> lastWritten = new();
    private readonly SettingsService settings;
    private readonly IMcpKeyValueStore values;

    /// <summary>Creates a new instance.</summary>
    public McpSettingsStore(SettingsService settings, IMcpKeyValueStore values)
    {
        this.settings = settings;
        this.values = values;
    }

    /// <summary>The settings of a user, empty if none are stored.</summary>
    public virtual async Task<McpSettings> Get(int userId)
        => await settings.GetCurrentValue(userId.ToString(), Key, () => new McpSettings()) ?? new McpSettings();

    /// <summary>Replaces the settings of a user.</summary>
    public virtual Task Save(int userId, McpSettings value)
        => settings.UpdateSetting(userId.ToString(), Key, value);

    /// <summary>
    /// The grant of a client for a call. An api key client is created with only the always-on groups when it is new,
    /// an OAuth client only exists after the user approved it. Returns null if the client is unknown, revoked or expired.
    /// </summary>
    public virtual async Task<McpClientGrant> Touch(int userId, string clientId, string name)
    {
        var current = await Get(userId);
        var grant = current.Clients.FirstOrDefault(c => c.Id == clientId);
        var now = DateTime.UtcNow;
        if (grant == null)
        {
            if (!clientId.StartsWith(ApiKeyPrefix))
                return null;
            grant = new McpClientGrant { Id = clientId, Name = name, CreatedAt = now, LastUsed = now };
            current.Clients.Add(grant);
            await Save(userId, current);
        }
        if (grant.Revoked || grant.ExpiresAt < now)
            return null;
        // the settings page shows the last use roughly, so it is written at most every few minutes per client and instance
        var key = LastUsedKey(userId, clientId);
        if (!lastWritten.TryGetValue(key, out var written) || now - written > LastUsedPrecision)
        {
            if (lastWritten.Count > 100_000)
                lastWritten.Clear();
            lastWritten[key] = now;
            await values.Set(key, now.ToString("O"), LastUsedRetention);
        }
        return grant;
    }

    /// <summary>Saves what the user approved on the consent page, a revoked client is connected again.</summary>
    /// <returns>The grant with its new version</returns>
    public virtual async Task<McpClientGrant> Approve(int userId, string clientId, string name, string host, IEnumerable<string> groups)
    {
        var current = await Get(userId);
        var grant = current.Clients.FirstOrDefault(c => c.Id == clientId);
        if (grant == null)
        {
            grant = new McpClientGrant { Id = clientId, CreatedAt = DateTime.UtcNow, LastUsed = DateTime.UtcNow };
            current.Clients.Add(grant);
        }
        grant.Name = name;
        grant.Host = host;
        grant.Groups = McpGroups.Optional(groups);
        grant.Revoked = false;
        grant.Version++;
        await Save(userId, current);
        return grant;
    }

    /// <summary>Changes the groups of a client or revokes it. Only api key clients can be allowed again here, OAuth apps have to log in again.</summary>
    /// <returns>The changed grant, null if the client is unknown</returns>
    public virtual async Task<McpClientGrant> Update(int userId, string clientId, IEnumerable<string> groups, bool? revoked)
    {
        var current = await Get(userId);
        var grant = current.Clients.FirstOrDefault(c => c.Id == clientId);
        if (grant == null)
            return null;
        if (groups != null)
            grant.Groups = McpGroups.Optional(groups);
        if (revoked == true && !grant.Revoked)
        {
            grant.Revoked = true;
            grant.Version++;
        }
        else if (revoked == false && grant.Revoked)
        {
            if (grant.IsOAuth)
                throw new CoflnetException("reconnect_required", "Connect the app again from the app itself, it has to log in again");
            grant.Revoked = false;
        }
        await Save(userId, current);
        return grant;
    }

    /// <summary>When each client of the user was last used.</summary>
    public virtual async Task<Dictionary<string, DateTime>> GetLastUsed(int userId, IEnumerable<McpClientGrant> clients)
    {
        var result = new Dictionary<string, DateTime>();
        foreach (var client in clients)
        {
            var stored = await values.Get(LastUsedKey(userId, client.Id));
            result[client.Id] = DateTime.TryParse(stored, null, System.Globalization.DateTimeStyles.RoundtripKind, out var time) && time > client.LastUsed
                ? time : client.LastUsed;
        }
        return result;
    }

    /// <summary>Id of the grant of an OAuth client.</summary>
    public string OAuthId(string oauthClientId) => OAuthPrefix + oauthClientId;

    private static string LastUsedKey(int userId, string clientId) => $"mcp:used:{userId}:{clientId}";
}
