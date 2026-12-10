using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services.Mcp;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Controller;

/// <summary>
/// OAuth login for MCP clients (Claude, ChatGPT, Cursor ...). The protocol endpoints follow the MCP authorization spec,
/// the consent page of the website uses <see cref="GetRequest"/> and <see cref="Decide"/>.
/// </summary>
[ApiController]
[Route("api/mcp")]
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
public class McpOAuthController : ControllerBase
{
    private readonly McpOAuthService oauth;

    /// <summary>Creates a new instance.</summary>
    public McpOAuthController(McpOAuthService oauth)
    {
        this.oauth = oauth;
    }

    /// <summary>Protected resource metadata (RFC 9728).</summary>
    [HttpGet(".well-known/oauth-protected-resource")]
    [HttpGet("~/.well-known/oauth-protected-resource/api/mcp")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult ResourceMetadata() => Json(oauth.ResourceMetadata());

    /// <summary>Authorization server metadata (RFC 8414), also under the OpenID path some clients try.</summary>
    [HttpGet(".well-known/oauth-authorization-server")]
    [HttpGet(".well-known/openid-configuration")]
    [HttpGet("~/.well-known/oauth-authorization-server/api/mcp")]
    [HttpGet("~/.well-known/openid-configuration/api/mcp")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public IActionResult ServerMetadata() => Json(oauth.ServerMetadata());

    /// <summary>Dynamic client registration (RFC 7591).</summary>
    [HttpPost("oauth/register")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Register([FromBody] McpRegistrationRequest request)
    {
        try
        {
            var ip = Helper.AiRateLimitFilter.GetClientIp(HttpContext) ?? "unknown";
            var client = await oauth.Register(request?.ClientName, request?.RedirectUris, ip);
            return StatusCode(201, new Dictionary<string, object>
            {
                ["client_id"] = client.ClientId,
                ["client_id_issued_at"] = new System.DateTimeOffset(client.CreatedAt).ToUnixTimeSeconds(),
                ["client_name"] = client.Name,
                ["redirect_uris"] = client.RedirectUris,
                ["grant_types"] = new[] { "authorization_code", "refresh_token" },
                ["response_types"] = new[] { "code" },
                ["token_endpoint_auth_method"] = "none",
            });
        }
        catch (McpOAuthException e)
        {
            return OAuthError(e);
        }
    }

    /// <summary>Starts a login, checks the request and sends the browser to the consent page.</summary>
    [HttpGet("oauth/authorize")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Authorize()
    {
        var query = Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString());
        try
        {
            return Redirect(await oauth.Authorize(query));
        }
        catch (McpOAuthException e)
        {
            // the redirect uri is not trusted, show the error on the website instead of redirecting to it
            return Redirect(Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(oauth.ConsentUrl,
                new Dictionary<string, string> { ["error"] = e.Error, ["message"] = e.Message }));
        }
    }

    /// <summary>The login request the consent page shows: which app wants access and the groups the user can give it.</summary>
    /// <param name="id">Request id from the consent page url</param>
    [HttpGet("oauth/request/{id}")]
    public async Task<ActionResult<McpConsentRequest>> GetRequest(string id)
    {
        var (request, client) = await oauth.GetRequest(id);
        if (request == null)
            return NotFound(new ErrorResponse { Slug = "request_expired", Message = "This login request expired, start connecting again from the app" });
        return new McpConsentRequest(client.Name, McpOAuthService.HostOf(request.RedirectUri), request.RedirectUri, request.ExpiresAt, McpGroups.All);
    }

    /// <summary>The user's answer on the consent page, needs the Google login of the user.</summary>
    /// <returns>Where the website sends the browser next, back to the app</returns>
    [HttpPost("oauth/consent")]
    public async Task<ActionResult<McpConsentResult>> Decide([FromBody] McpConsentDecision decision,
        [FromServices] GoogletokenService tokens, [FromServices] McpAuthenticator authenticator)
    {
        var user = await tokens.GetUserWithToken(this);
        if (decision?.Approve == true)
        {
            try
            {
                await authenticator.CheckEligible(user);
            }
            catch (McpAuthException e)
            {
                return StatusCode(e.StatusCode, new ErrorResponse { Slug = e.Code, Message = e.Message });
            }
        }
        try
        {
            return new McpConsentResult(await oauth.Decide(user, decision?.Request, decision?.Approve == true, decision?.Groups));
        }
        catch (CoflnetException e)
        {
            return NotFound(new ErrorResponse { Slug = e.Slug, Message = e.Message });
        }
    }

    /// <summary>Token endpoint, form encoded as OAuth requires.</summary>
    [HttpPost("oauth/token")]
    [Consumes("application/x-www-form-urlencoded")]
    [ApiExplorerSettings(IgnoreApi = true)]
    public async Task<IActionResult> Token()
    {
        var form = (await Request.ReadFormAsync()).ToDictionary(f => f.Key, f => f.Value.ToString());
        try
        {
            return Json(await oauth.Token(form));
        }
        catch (McpOAuthException e)
        {
            return OAuthError(e);
        }
    }

    private IActionResult OAuthError(McpOAuthException e)
        => StatusCode(e.StatusCode, new Dictionary<string, string> { ["error"] = e.Error, ["error_description"] = e.Message });

    private static JsonResult Json(object value) => new(value) { ContentType = "application/json" };
}

/// <summary>Body of a dynamic client registration, only the fields this server uses.</summary>
public class McpRegistrationRequest
{
    /// <summary>Name the app shows itself as.</summary>
    [JsonProperty("client_name")]
    public string ClientName { get; set; }
    /// <summary>Where the app receives the login.</summary>
    [JsonProperty("redirect_uris")]
    public List<string> RedirectUris { get; set; }
}

/// <summary>A login request on the consent page.</summary>
/// <param name="ClientName">Name the app registered with, anyone can choose any name</param>
/// <param name="RedirectHost">Host the app receives the login at, this identifies the app</param>
/// <param name="RedirectUri">Full address the login is sent to</param>
/// <param name="ExpiresAt">When the request expires</param>
/// <param name="Groups">Permission groups the user can give</param>
public record McpConsentRequest(string ClientName, string RedirectHost, string RedirectUri, System.DateTime ExpiresAt, IReadOnlyList<McpGroupInfo> Groups);

/// <summary>The user's answer on the consent page.</summary>
public class McpConsentDecision
{
    /// <summary>Request id from the consent page url.</summary>
    public string Request { get; set; }
    /// <summary>Whether the user allowed the app.</summary>
    public bool Approve { get; set; }
    /// <summary>Optional groups the user turned on, the always-on ones are added anyway.</summary>
    public List<string> Groups { get; set; }
}

/// <summary>Where to send the browser after the consent page.</summary>
/// <param name="RedirectUrl">Address of the app with the code or error</param>
public record McpConsentResult(string RedirectUrl);
