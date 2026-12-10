using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>An OAuth error as RFC 6749 describes it.</summary>
public class McpOAuthException : Exception
{
    /// <summary>Creates a new instance.</summary>
    public McpOAuthException(string error, string description, int statusCode = 400) : base(description)
    {
        Error = error;
        StatusCode = statusCode;
    }

    /// <summary>Error code, e.g. invalid_grant.</summary>
    public string Error { get; }
    /// <summary>Http status to answer with.</summary>
    public int StatusCode { get; }
}

/// <summary>An app that registered itself with dynamic client registration.</summary>
public record McpOAuthClient(string ClientId, string Name, List<string> RedirectUris, DateTime CreatedAt);

/// <summary>An authorization request waiting for the user on the consent page.</summary>
/// <param name="RedirectUriGiven">Whether the app sent redirect_uri, only then the token request has to repeat it (RFC 6749 4.1.3)</param>
public record McpAuthorizeRequest(string ClientId, string RedirectUri, string State, string CodeChallenge, DateTime ExpiresAt, bool RedirectUriGiven = true);

/// <summary>What an authorization code, access token or refresh token stands for.</summary>
public record McpTokenGrant(int UserId, string ClientId, int GrantVersion, string RedirectUri = null, string CodeChallenge = null, bool RedirectUriGiven = true);

/// <summary>Tokens the token endpoint answers with.</summary>
public record McpTokenResponse(
    [property: JsonProperty("access_token")] string AccessToken,
    [property: JsonProperty("token_type")] string TokenType,
    [property: JsonProperty("expires_in")] int ExpiresIn,
    [property: JsonProperty("refresh_token")] string RefreshToken,
    [property: JsonProperty("scope")] string Scope);

/// <summary>
/// OAuth 2.1 authorization server for MCP clients: dynamic client registration, authorization code with PKCE (S256 only)
/// and rotating refresh tokens. The user logs in and picks the permission groups on the consent page of the website.
/// Codes and tokens are only stored hashed.
/// </summary>
public class McpOAuthService
{
    /// <summary>Lifetime of access tokens.</summary>
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromHours(1);
    /// <summary>Lifetime of refresh tokens, each refresh issues a new one.</summary>
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan UnusedClientLifetime = TimeSpan.FromDays(1);
    private static readonly TimeSpan ClientLifetime = TimeSpan.FromDays(365);
    /// <summary>Most registrations per IP and hour.</summary>
    public const int RegistrationsPerHour = 100;
    private const string Scope = "mcp";

    private readonly IMcpKeyValueStore values;
    private readonly McpSettingsStore settings;

    /// <summary>Creates a new instance.</summary>
    public McpOAuthService(IMcpKeyValueStore values, McpSettingsStore settings, IConfiguration config)
    {
        this.values = values;
        this.settings = settings;
        PublicUrl = (config["MCP_PUBLIC_URL"] ?? "https://sky.coflnet.com").TrimEnd('/');
        ConsentUrl = config["MCP_CONSENT_URL"] ?? PublicUrl + "/mcp/authorize";
    }

    /// <summary>Origin the site is reachable at, from config because behind the ingress the request host is internal.</summary>
    public string PublicUrl { get; }
    /// <summary>Page where the user approves a client.</summary>
    public string ConsentUrl { get; }
    /// <summary>The protected resource, the MCP endpoint.</summary>
    public string Resource => PublicUrl + McpServerSetup.Path;
    /// <summary>Issuer of the authorization server.</summary>
    public string Issuer => Resource;
    /// <summary>Where clients find the protected resource metadata, sent in the WWW-Authenticate header.</summary>
    public string ResourceMetadataUrl => Resource + "/.well-known/oauth-protected-resource";

    /// <summary>Protected resource metadata (RFC 9728).</summary>
    public object ResourceMetadata() => new Dictionary<string, object>
    {
        ["resource"] = Resource,
        ["authorization_servers"] = new[] { Issuer },
        ["bearer_methods_supported"] = new[] { "header" },
        ["scopes_supported"] = new[] { Scope },
        ["resource_name"] = "SkyCofl",
        ["resource_documentation"] = PublicUrl + "/account#ai-assistants",
    };

    /// <summary>Authorization server metadata (RFC 8414).</summary>
    public object ServerMetadata() => new Dictionary<string, object>
    {
        ["issuer"] = Issuer,
        ["authorization_endpoint"] = Issuer + "/oauth/authorize",
        ["token_endpoint"] = Issuer + "/oauth/token",
        ["registration_endpoint"] = Issuer + "/oauth/register",
        ["response_types_supported"] = new[] { "code" },
        ["grant_types_supported"] = new[] { "authorization_code", "refresh_token" },
        ["code_challenge_methods_supported"] = new[] { "S256" },
        ["token_endpoint_auth_methods_supported"] = new[] { "none" },
        ["scopes_supported"] = new[] { Scope },
        ["authorization_response_iss_parameter_supported"] = true,
        ["service_documentation"] = PublicUrl + "/account#ai-assistants",
    };

    /// <summary>Dynamic client registration (RFC 7591), only public clients.</summary>
    public async Task<McpOAuthClient> Register(string name, IEnumerable<string> redirectUris, string ip)
    {
        if (await values.Increment($"mcp:oauth:reg:{ip}:{DateTime.UtcNow:yyyyMMddHH}", TimeSpan.FromHours(2)) > RegistrationsPerHour)
            throw new McpOAuthException("too_many_requests", "Too many registrations from this address, try again later", 429);
        var uris = redirectUris?.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList() ?? new();
        if (uris.Count == 0 || uris.Count > 10)
            throw new McpOAuthException("invalid_redirect_uri", "Register between 1 and 10 redirect_uris");
        foreach (var uri in uris)
            if (!IsAllowedRedirect(uri))
                throw new McpOAuthException("invalid_redirect_uri", $"{uri} is not allowed, use https, a loopback http address or an app scheme");
        name = string.IsNullOrWhiteSpace(name) ? "Unnamed app" : name.Trim();
        if (name.Length > 80)
            name = name[..80];
        var client = new McpOAuthClient("mcp_" + Random(18), name, uris, DateTime.UtcNow);
        await SaveClient(client, UnusedClientLifetime);
        return client;
    }

    /// <summary>A registered client, null if unknown.</summary>
    public async Task<McpOAuthClient> GetClient(string clientId)
    {
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 64)
            return null;
        var stored = await values.Get(ClientKey(clientId));
        return stored == null ? null : JsonConvert.DeserializeObject<McpOAuthClient>(stored);
    }

    /// <summary>
    /// Checks an authorization request and parks it for the consent page.
    /// Errors before the redirect uri is known to belong to the client are thrown, they must not be redirected.
    /// </summary>
    /// <returns>Where to send the browser: the consent page, or back to the client with an error</returns>
    public async Task<string> Authorize(Dictionary<string, string> query)
    {
        var client = await GetClient(query.GetValueOrDefault("client_id"))
            ?? throw new McpOAuthException("invalid_client", "This app is not registered, remove the connection in the app and add it again");
        var redirect = query.GetValueOrDefault("redirect_uri");
        var redirectGiven = !string.IsNullOrEmpty(redirect);
        if (!redirectGiven && client.RedirectUris.Count == 1)
            redirect = client.RedirectUris[0];
        if (redirect == null || !client.RedirectUris.Contains(redirect))
            throw new McpOAuthException("invalid_request", "The redirect_uri is not registered for this app");
        var state = query.GetValueOrDefault("state");

        string Fail(string error, string description) => ErrorRedirect(redirect, state, error, description);
        if (query.GetValueOrDefault("response_type") != "code")
            return Fail("unsupported_response_type", "Only response_type=code is supported");
        var challenge = query.GetValueOrDefault("code_challenge");
        if (string.IsNullOrEmpty(challenge) || query.GetValueOrDefault("code_challenge_method") != "S256" || challenge.Length is < 43 or > 128)
            return Fail("invalid_request", "PKCE with code_challenge_method=S256 is required");
        var resource = query.GetValueOrDefault("resource");
        if (!string.IsNullOrEmpty(resource) && resource.TrimEnd('/') != Resource)
            return Fail("invalid_target", $"This server only issues tokens for {Resource}");

        var id = Random(18);
        var request = new McpAuthorizeRequest(client.ClientId, redirect, state, challenge, DateTime.UtcNow + RequestLifetime, redirectGiven);
        await values.Set(RequestKey(id), JsonConvert.SerializeObject(request), RequestLifetime);
        return QueryHelpers.AddQueryString(ConsentUrl, "request", id);
    }

    /// <summary>The request the consent page shows, null if it expired.</summary>
    public async Task<(McpAuthorizeRequest request, McpOAuthClient client)> GetRequest(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
            return default;
        var stored = await values.Get(RequestKey(id));
        if (stored == null)
            return default;
        var request = JsonConvert.DeserializeObject<McpAuthorizeRequest>(stored);
        var client = await GetClient(request.ClientId);
        return client == null ? default : (request, client);
    }

    /// <summary>The user's answer on the consent page.</summary>
    /// <returns>Where to send the browser, back to the app with a code or an error</returns>
    public async Task<string> Decide(GoogleUser user, string requestId, bool approve, IEnumerable<string> groups)
    {
        // taken atomically, so a double click can't approve twice and invalidate the first code
        var stored = string.IsNullOrEmpty(requestId) || requestId.Length > 64 ? null : await values.Take(RequestKey(requestId));
        var request = stored == null ? null : JsonConvert.DeserializeObject<McpAuthorizeRequest>(stored);
        var client = request == null ? null : await GetClient(request.ClientId);
        if (request == null || client == null)
            throw new CoflnetException("request_expired", "This login request expired, start connecting again from the app");
        if (!approve)
            return ErrorRedirect(request.RedirectUri, request.State, "access_denied", "The user denied access");

        var grant = await settings.Approve(user.Id, settings.OAuthId(client.ClientId), client.Name, HostOf(request.RedirectUri), groups);
        // a client that was approved once is kept for a year after its last login
        await SaveClient(client, ClientLifetime);
        var code = Random(32);
        var codeGrant = new McpTokenGrant(user.Id, client.ClientId, grant.Version, request.RedirectUri, request.CodeChallenge, request.RedirectUriGiven);
        await values.Set(CodeKey(code), JsonConvert.SerializeObject(codeGrant), CodeLifetime);
        return QueryHelpers.AddQueryString(request.RedirectUri, new Dictionary<string, string>
        {
            ["code"] = code,
            ["state"] = request.State,
            ["iss"] = Issuer,
        }.Where(p => p.Value != null));
    }

    /// <summary>Token endpoint, authorization_code and refresh_token grants.</summary>
    public async Task<McpTokenResponse> Token(Dictionary<string, string> form)
    {
        var resource = form.GetValueOrDefault("resource");
        if (!string.IsNullOrEmpty(resource) && resource.TrimEnd('/') != Resource)
            throw new McpOAuthException("invalid_target", $"This server only issues tokens for {Resource}");
        var clientId = form.GetValueOrDefault("client_id");
        switch (form.GetValueOrDefault("grant_type"))
        {
            case "authorization_code":
                var stored = await values.Take(CodeKey(form.GetValueOrDefault("code") ?? ""))
                    ?? throw new McpOAuthException("invalid_grant", "The code is invalid, expired or was already used");
                var code = JsonConvert.DeserializeObject<McpTokenGrant>(stored);
                if (code.ClientId != clientId)
                    throw new McpOAuthException("invalid_grant", "The code was issued to another client");
                var redirect = form.GetValueOrDefault("redirect_uri");
                if ((code.RedirectUriGiven || !string.IsNullOrEmpty(redirect)) && code.RedirectUri != redirect)
                    throw new McpOAuthException("invalid_grant", "redirect_uri does not match the authorization request");
                if (!PkceMatches(form.GetValueOrDefault("code_verifier"), code.CodeChallenge))
                    throw new McpOAuthException("invalid_grant", "code_verifier does not match the code_challenge");
                return await Issue(code with { RedirectUri = null, CodeChallenge = null, RedirectUriGiven = false });
            case "refresh_token":
                var refresh = await values.Take(RefreshKey(form.GetValueOrDefault("refresh_token") ?? ""))
                    ?? throw new McpOAuthException("invalid_grant", "The refresh token is invalid, expired or was already used");
                var grant = JsonConvert.DeserializeObject<McpTokenGrant>(refresh);
                if (grant.ClientId != clientId)
                    throw new McpOAuthException("invalid_grant", "The refresh token was issued to another client");
                if (!await IsCurrent(grant))
                    throw new McpOAuthException("invalid_grant", "The user disconnected this app, log in again");
                var client = await GetClient(clientId);
                if (client != null)
                    await SaveClient(client, ClientLifetime);
                return await Issue(grant);
            default:
                throw new McpOAuthException("unsupported_grant_type", "Use authorization_code or refresh_token");
        }
    }

    /// <summary>What an access token stands for, null if it is unknown or expired.</summary>
    public async Task<McpTokenGrant> ValidateAccessToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
            return null;
        var stored = await values.Get(AccessKey(token));
        return stored == null ? null : JsonConvert.DeserializeObject<McpTokenGrant>(stored);
    }

    /// <summary>Whether the grant still has the version the user approved last, revoking or approving again raises it.</summary>
    private async Task<bool> IsCurrent(McpTokenGrant grant)
    {
        var current = (await settings.Get(grant.UserId)).Clients.FirstOrDefault(c => c.Id == settings.OAuthId(grant.ClientId));
        return current != null && !current.Revoked && current.Version == grant.GrantVersion;
    }

    private async Task<McpTokenResponse> Issue(McpTokenGrant grant)
    {
        var access = "mcp_at_" + Random(32);
        var refresh = "mcp_rt_" + Random(32);
        var json = JsonConvert.SerializeObject(grant);
        await values.Set(AccessKey(access), json, AccessTokenLifetime);
        await values.Set(RefreshKey(refresh), json, RefreshTokenLifetime);
        return new McpTokenResponse(access, "Bearer", (int)AccessTokenLifetime.TotalSeconds, refresh, Scope);
    }

    private Task SaveClient(McpOAuthClient client, TimeSpan lifetime)
        => values.Set(ClientKey(client.ClientId), JsonConvert.SerializeObject(client), lifetime);

    private string ErrorRedirect(string redirect, string state, string error, string description)
        => QueryHelpers.AddQueryString(redirect, new Dictionary<string, string>
        {
            ["error"] = error,
            ["error_description"] = description,
            ["state"] = state,
            ["iss"] = Issuer,
        }.Where(p => p.Value != null));

    /// <summary>https, loopback http (RFC 8252) or a private app scheme like cursor://, never script or file urls.</summary>
    internal static bool IsAllowedRedirect(string uri)
    {
        if (uri.Length > 500 || !Uri.TryCreate(uri, UriKind.Absolute, out var parsed) || !string.IsNullOrEmpty(parsed.Fragment))
            return false;
        return parsed.Scheme switch
        {
            "https" => true,
            "http" => parsed.IsLoopback,
            "javascript" or "data" or "file" or "vbscript" or "about" or "blob" or "ftp" or "ws" or "wss" => false,
            _ => true
        };
    }

    internal static string HostOf(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        ? string.IsNullOrEmpty(parsed.Host) ? parsed.Scheme + "://" : parsed.Host
        : uri;

    internal static bool PkceMatches(string verifier, string challenge)
    {
        if (string.IsNullOrEmpty(verifier) || verifier.Length is < 43 or > 128 || challenge == null)
            return false;
        var computed = Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    private static string Random(int bytes) => Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(bytes));

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string ClientKey(string clientId) => $"mcp:oauth:client:{clientId}";
    private static string RequestKey(string id) => $"mcp:oauth:request:{id}";
    private static string CodeKey(string code) => $"mcp:oauth:code:{Hash(code)}";
    private static string AccessKey(string token) => $"mcp:oauth:at:{Hash(token)}";
    private static string RefreshKey(string token) => $"mcp:oauth:rt:{Hash(token)}";
}
