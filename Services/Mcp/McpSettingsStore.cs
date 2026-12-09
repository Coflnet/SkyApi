using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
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
    /// <summary>Stable id, e.g. api-key:ab12cd34.</summary>
    [JsonProperty("id")]
    public string Id { get; set; }
    /// <summary>Name shown in the settings.</summary>
    [JsonProperty("name")]
    public string Name { get; set; }
    /// <summary>Permission groups besides the always-on ones, see <see cref="McpGroups"/>.</summary>
    [JsonProperty("groups")]
    public HashSet<string> Groups { get; set; } = new();
    /// <summary>When the client was first seen.</summary>
    [JsonProperty("createdAt")]
    public DateTime CreatedAt { get; set; }
    /// <summary>When the client last made a call.</summary>
    [JsonProperty("lastUsed")]
    public DateTime LastUsed { get; set; }
    /// <summary>Access ends at this time, null for never.</summary>
    [JsonProperty("expiresAt")]
    public DateTime? ExpiresAt { get; set; }
    /// <summary>Set when the user revoked the client.</summary>
    [JsonProperty("revoked")]
    public bool Revoked { get; set; }
}

/// <summary>Stores <see cref="McpSettings"/> in the settings service, next to the user's other settings.</summary>
public class McpSettingsStore
{
    /// <summary>Settings key.</summary>
    public const string Key = "mcp";
    private static readonly TimeSpan LastUsedPrecision = TimeSpan.FromMinutes(10);
    private readonly SettingsService settings;

    /// <summary>Creates a new instance.</summary>
    public McpSettingsStore(SettingsService settings)
    {
        this.settings = settings;
    }

    /// <summary>The settings of a user, empty if none are stored.</summary>
    public virtual Task<McpSettings> Get(int userId)
        => settings.GetCurrentValue(userId.ToString(), Key, () => new McpSettings());

    /// <summary>Replaces the settings of a user.</summary>
    public virtual Task Save(int userId, McpSettings value)
        => settings.UpdateSetting(userId.ToString(), Key, value);

    /// <summary>
    /// The grant of a client, created with only the always-on groups when the client is new.
    /// Returns null if the user revoked the client or its access expired.
    /// </summary>
    public virtual async Task<McpClientGrant> Touch(int userId, string clientId, string name)
    {
        var current = await Get(userId);
        var grant = current.Clients.FirstOrDefault(c => c.Id == clientId);
        var now = DateTime.UtcNow;
        if (grant == null)
        {
            grant = new McpClientGrant { Id = clientId, Name = name, CreatedAt = now, LastUsed = now };
            current.Clients.Add(grant);
            await Save(userId, current);
            return grant;
        }
        if (grant.Revoked || grant.ExpiresAt < now)
            return null;
        if (now - grant.LastUsed > LastUsedPrecision)
        {
            grant.LastUsed = now;
            await Save(userId, current);
        }
        return grant;
    }
}
