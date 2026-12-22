using System;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Coflnet.Sky.Api.Controller;

/// <summary>Authorization code flow for public clients using S256 PKCE.</summary>
[ApiController, Route("api/oauth"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class OAuthController(OAuthTokens tokens) : ControllerBase
{
    // Intentional open enrollment, including local MCP clients. A client_id is not proof of identity.
    // The user approves the actual destination and scope on our site. Bind that exact URI and PKCE
    // challenge to one short-lived code. Never present a caller-supplied app name as verified.
    private static bool ValidClient(string id, string redirect)
    {
        if (id?.Any(char.IsControl) == true || !Uri.TryCreate(redirect, UriKind.Absolute, out var uri)
            || !uri.IsWellFormedOriginalString() || uri.Host.Length == 0 || uri.UserInfo.Length != 0
            || uri.Fragment.Length != 0 || redirect.Contains('\\') || redirect.Any(char.IsControl))
            return false;
        if (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.Host is "127.0.0.1" or "[::1]" or "localhost"))
            return false;
        var query = QueryHelpers.ParseQuery(uri.Query);
        return !query.ContainsKey("code") && !query.ContainsKey("state") && !query.ContainsKey("error");
    }

    /// <summary>Validate the request before showing the app and callback on the SkyCofl consent page.</summary>
    [HttpPost("client")]
    public IActionResult Preview([FromForm] ConsentRequest request)
    {
        if (!request.Valid)
            return BadRequest(new { error = "invalid_request" });
        return Ok(new { request.redirect_uri, request.scope });
    }

    /// <summary>Approve on the SkyCofl website with a fresh Google sign-in for that site.</summary>
    [Authorize, HttpPost("authorize")]
    public async Task<IActionResult> Approve([FromForm] ConsentRequest request)
    {
        if (Request.Headers.Origin != "https://sky.coflnet.com" || !request.approved)
            return Forbid();
        if (!request.Valid)
            return BadRequest(new { error = "invalid_request" });

        var code = await tokens.IssueCode(int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)),
            request.client_id, request.redirect_uri, request.code_challenge, request.scope);
        var callback = QueryHelpers.AddQueryString(request.redirect_uri, "code", code);
        return Ok(new { redirect_uri = QueryHelpers.AddQueryString(callback, "state", request.state) });
    }

    /// <summary>Exchange the authorization code once for a 24-hour bearer token.</summary>
    [HttpPost("token"), Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Exchange([FromForm] string grant_type, [FromForm] string client_id,
        [FromForm] string redirect_uri, [FromForm] string code, [FromForm] string code_verifier)
    {
        if (grant_type != "authorization_code")
            return BadRequest(new { error = "unsupported_grant_type" });
        if (!ValidClient(client_id, redirect_uri) || !Regex.IsMatch(code ?? "", @"\A[A-Za-z0-9_-]{43}\z")
            || !Regex.IsMatch(code_verifier ?? "", @"\A[A-Za-z0-9._~-]{43,128}\z"))
            return BadRequest(new { error = "invalid_grant" });
        var grant = await tokens.Exchange(code, client_id, redirect_uri, code_verifier);
        if (grant == null)
            return BadRequest(new { error = "invalid_grant" });
        return Ok(new { access_token = grant.Value.Token, scope = grant.Value.Scope, token_type = "Bearer", expires_in = OAuthTokens.LifetimeSeconds });
    }

#pragma warning disable CS1591
    public class ConsentRequest
    {
        public string response_type { get; set; }
        public string client_id { get; set; }
        public string redirect_uri { get; set; }
        public string state { get; set; }
        public string code_challenge_method { get; set; }
        public string code_challenge { get; set; }
        public string scope { get; set; } = "read";
        public bool approved { get; set; }

        internal bool Valid => ValidClient(client_id, redirect_uri) && scope is "read" or "read write"
            && response_type == "code" && code_challenge_method == "S256"
            && !string.IsNullOrWhiteSpace(state) && state.Length <= 1024
            && Regex.IsMatch(code_challenge ?? "", @"\A[A-Za-z0-9_-]{43}\z");
    }
}
