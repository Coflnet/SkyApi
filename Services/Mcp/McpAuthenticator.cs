using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Why an MCP request was refused.</summary>
public class McpAuthException : Exception
{
    /// <summary>Creates a new instance.</summary>
    public McpAuthException(int statusCode, string code, string message) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    /// <summary>Http status to answer with.</summary>
    public int StatusCode { get; }
    /// <summary>Machine readable reason.</summary>
    public string Code { get; }
}

/// <summary>Finds out who calls the MCP endpoint and what the connected client may do.</summary>
public class McpAuthenticator
{
    /// <summary>Tiers that may use the MCP server.</summary>
    public static readonly IReadOnlySet<string> AllowedTiers = new HashSet<string> { "premium", "premium_plus" };

    private readonly ApiKeyService apiKeys;
    private readonly PremiumTierService tiers;
    private readonly McpSettingsStore settings;
    private readonly McpOAuthService oauth;

    /// <summary>Creates a new instance.</summary>
    public McpAuthenticator(ApiKeyService apiKeys, PremiumTierService tiers, McpSettingsStore settings, McpOAuthService oauth)
    {
        this.apiKeys = apiKeys;
        this.tiers = tiers;
        this.settings = settings;
        this.oauth = oauth;
    }

    /// <summary>Resolves the caller, throws <see cref="McpAuthException"/> if it may not use the MCP server.</summary>
    public virtual async Task<McpPrincipal> Authenticate(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.FirstOrDefault();
        if (authorization != null && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return await AuthenticateToken(authorization["Bearer ".Length..].Trim());

        // only the header: keys in the query string end up in logs and caches
        var apiKey = context.Request.Headers["X-Api-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new McpAuthException(401, "unauthorized", "Log in with OAuth or send an api key in the X-Api-Key header, create one in game with /cofl api new");

        ModCommands.Client.Model.ApiKeyInfoResponse key;
        try
        {
            key = await apiKeys.GetKeyInfo(apiKey.Trim());
        }
        catch (CoflnetException)
        {
            throw new McpAuthException(401, "invalid_api_key", "The api key is invalid or was deactivated, create a new one in game with /cofl api new");
        }
        if (!int.TryParse(key?.UserId, out var userId) || !TryGetUser(userId, out var user))
            throw new McpAuthException(401, "invalid_api_key", "The api key does not belong to an account");

        var clientId = McpSettingsStore.ApiKeyPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey.Trim())))[..12].ToLowerInvariant();
        return await Authorize(user, clientId, $"API key{(string.IsNullOrEmpty(key.MinecraftName) ? "" : $" ({key.MinecraftName})")}");
    }

    private async Task<McpPrincipal> AuthenticateToken(string token)
    {
        var grant = await oauth.ValidateAccessToken(token);
        if (grant == null || !TryGetUser(grant.UserId, out var user))
            throw new McpAuthException(401, "invalid_token", "The access token is invalid or expired");
        return await Authorize(user, settings.OAuthId(grant.ClientId), null, grant.GrantVersion);
    }

    /// <summary>Checks terms, tier and the client's grant of an already identified user.</summary>
    /// <param name="user">The calling user</param>
    /// <param name="clientId">Id of the grant</param>
    /// <param name="clientName">Name of a new api key client</param>
    /// <param name="grantVersion">Version of the grant an OAuth token was issued for</param>
    public async Task<McpPrincipal> Authorize(GoogleUser user, string clientId, string clientName, int? grantVersion = null)
    {
        var tier = await CheckEligible(user);
        var grant = await settings.Touch(user.Id, clientId, clientName);
        if (grant == null)
            throw grantVersion == null
                ? new McpAuthException(403, "client_revoked", "This client was disconnected in the MCP settings on sky.coflnet.com")
                : new McpAuthException(401, "invalid_token", "This app was disconnected, log in again");
        // tokens issued before a revoke or a newer approval stop working
        if (grantVersion != null && grant.Version != grantVersion)
            throw new McpAuthException(401, "invalid_token", "This login was replaced or revoked, log in again");
        return new McpPrincipal(user, tier, clientId, grant.Groups);
    }

    /// <summary>Looks up a user by id.</summary>
    protected virtual bool TryGetUser(int userId, out GoogleUser user) => UserService.Instance.TryGetUserById(userId, out user);

    /// <summary>Checks that the user accepted the terms and has a tier that may use the MCP server.</summary>
    /// <returns>The tier</returns>
    public virtual async Task<string> CheckEligible(GoogleUser user)
    {
        // the controllers are called directly, so the terms check of the authentication handler has to happen here
        if (!await UserService.Instance.CanSignInUnderPriorAgreement(user))
            throw new McpAuthException(403, "terms_acceptance_required", "Accept the current terms on sky.coflnet.com first");
        var tier = await tiers.GetTier(user);
        if (!AllowedTiers.Contains(tier))
            throw new McpAuthException(403, "premium_required", "The SkyCofl MCP server needs Premium or Premium+, see https://sky.coflnet.com/premium");
        return tier;
    }
}
