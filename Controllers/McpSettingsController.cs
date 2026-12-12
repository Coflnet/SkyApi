using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services.Mcp;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Controller;

/// <summary>
/// The user's MCP settings: connected AI apps and api keys, what each may see, and the activity log.
/// Only needs the Google login, so a user whose Premium ended can still see and disconnect clients.
/// </summary>
[ApiController]
[Route("api/mcp/settings")]
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
public class McpSettingsController : ControllerBase
{
    private readonly GoogletokenService tokens;
    private readonly McpSettingsStore settings;
    private readonly ILogger<McpSettingsController> logger;

    /// <summary>Creates a new instance.</summary>
    public McpSettingsController(GoogletokenService tokens, McpSettingsStore settings, ILogger<McpSettingsController> logger)
    {
        this.tokens = tokens;
        this.settings = settings;
        this.logger = logger;
    }

    /// <summary>Connected clients and the permission groups they can get.</summary>
    [HttpGet]
    public async Task<McpSettingsView> Get([FromServices] McpOAuthService oauth, [FromServices] McpAuthenticator authenticator)
    {
        var user = await tokens.GetUserWithToken(this);
        string blocked = null;
        try
        {
            await authenticator.CheckEligible(user);
        }
        catch (McpAuthException e)
        {
            blocked = e.Code;
        }
        catch (Exception e)
        {
            // the page has to load even when the tier lookup fails, so connected apps can still be disconnected
            logger.LogWarning(e, "Could not check MCP access of user {UserId}", user.Id);
        }
        var current = await settings.Get(user.Id);
        var lastUsed = await settings.GetLastUsed(user.Id, current.Clients);
        var clients = current.Clients
            .Select(c => new McpClientView(c.Id, c.Name, c.Host, c.IsOAuth ? "oauth" : "api-key", McpGroups.Optional(c.Groups).ToList(),
                c.CreatedAt, lastUsed.GetValueOrDefault(c.Id, c.LastUsed), c.Revoked))
            .OrderBy(c => c.Revoked).ThenByDescending(c => c.LastUsed)
            .ToList();
        return new McpSettingsView(oauth.Resource, McpGroups.All, clients, blocked);
    }

    /// <summary>Changes the groups of a client, or disconnects (revoked: true) or allows an api key again (revoked: false).</summary>
    /// <param name="id">Client id from <see cref="Get"/></param>
    /// <param name="update">What to change, missing fields stay</param>
    [HttpPut("clients/{id}")]
    public async Task<ActionResult<McpClientView>> Update(string id, [FromBody] McpClientUpdate update)
    {
        var user = await tokens.GetUserWithToken(this);
        McpClientGrant grant;
        try
        {
            grant = await settings.Update(user.Id, id, update?.Groups, update?.Revoked);
        }
        catch (CoflnetException e)
        {
            return BadRequest(new ErrorResponse { Slug = e.Slug, Message = e.Message });
        }
        if (grant == null)
            return NotFound(new ErrorResponse { Slug = "client_not_found", Message = "No connected client with this id" });
        var lastUsed = await settings.GetLastUsed(user.Id, new[] { grant });
        return new McpClientView(grant.Id, grant.Name, grant.Host, grant.IsOAuth ? "oauth" : "api-key", grant.Groups.ToList(),
            grant.CreatedAt, lastUsed[grant.Id], grant.Revoked);
    }

    /// <summary>The latest MCP calls of the user, newest first.</summary>
    /// <param name="guard">Activity log</param>
    /// <param name="count">How many entries, at most 200</param>
    [HttpGet("activity")]
    public async Task<List<McpActivity>> GetActivity([FromServices] McpGuard guard, int count = 50)
    {
        var user = await tokens.GetUserWithToken(this);
        return await guard.GetActivity(user.Id, Math.Clamp(count, 1, McpGuard.ActivityEntries));
    }
}

/// <summary>MCP settings as the settings page shows them.</summary>
/// <param name="ServerUrl">Address to add in the AI app</param>
/// <param name="Groups">Permission groups a client can get</param>
/// <param name="Clients">Connected clients, disconnected ones last</param>
/// <param name="Blocked">Null when the user can use the MCP server, otherwise why not: premium_required or terms_acceptance_required</param>
public record McpSettingsView(string ServerUrl, IReadOnlyList<McpGroupInfo> Groups, List<McpClientView> Clients, string Blocked);

/// <summary>A connected client.</summary>
/// <param name="Id">Id to change it with</param>
/// <param name="Name">Name the app registered with, or which api key</param>
/// <param name="Host">Where an OAuth app receives its login</param>
/// <param name="Kind">oauth or api-key</param>
/// <param name="Groups">Optional groups it has, the always-on ones not included</param>
/// <param name="CreatedAt">When it was connected first</param>
/// <param name="LastUsed">When it last made a call</param>
/// <param name="Revoked">Whether the user disconnected it</param>
public record McpClientView(string Id, string Name, string Host, string Kind, List<string> Groups, DateTime CreatedAt, DateTime LastUsed, bool Revoked);

/// <summary>Change of a connected client.</summary>
public class McpClientUpdate
{
    /// <summary>New optional groups, null to keep them.</summary>
    public List<string> Groups { get; set; }
    /// <summary>true disconnects the client, false allows an api key again, null keeps it.</summary>
    public bool? Revoked { get; set; }
}
