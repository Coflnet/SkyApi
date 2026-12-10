using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mcp;

#pragma warning disable CS1591
/// <summary>Runs the whole OAuth login of an MCP client over http, only the Google login, tiers and storage are faked.</summary>
public class McpOAuthTests
{
    private const string Redirect = "https://claude.ai/api/mcp/auth_callback";
    private const string Resource = "https://sky.coflnet.com/api/mcp";
    private WebApplication app;
    private HttpClient client;

    [OneTimeSetUp]
    public async Task Start()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string> { ["JWT_SECRET"] = "test-secret-test-secret-test-secret" });
        builder.Services.AddControllers().AddNewtonsoftJson().AddApplicationPart(typeof(McpOAuthController).Assembly);
        builder.Services.AddSkyMcp();
        builder.Services.AddSingleton<TokenService>();
        builder.Services.AddSingleton<IMcpKeyValueStore, MemoryMcpKeyValueStore>();
        builder.Services.AddSingleton<McpSettingsStore, MemorySettings>();
        builder.Services.AddScoped<McpAuthenticator, TestAuthenticator>();
        builder.Services.AddSingleton<GoogletokenService, FakeGoogleLogin>();
        builder.Services.AddSingleton<McpGuard>(new NoLimits());
        builder.Services.AddSingleton(new McpCatalog(new[]
        {
            new McpFunction("prices.summary", McpGroups.Market, "prices.summary(tag: string)", "price", "{ tag }", null,
                (_, a) => Task.FromResult<object>(new { tag = a.String(0, "tag") })),
            new McpFunction("me.account", McpGroups.Account, "me.account()", "account", "{ id }", null,
                (call, _) => Task.FromResult<object>(new { id = call.Principal.User.Id })),
        }));
        app = builder.Build();
        app.UseRouting();
        app.UseSkyMcpAuthentication();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            endpoints.MapSkyMcp();
        });
        await app.StartAsync();
        client = app.GetTestClient();
    }

    [OneTimeTearDown]
    public async Task Stop()
    {
        client.Dispose();
        await app.DisposeAsync();
    }

    [Test]
    public async Task Metadata_is_public_and_points_to_this_server()
    {
        var resource = await GetJson("/api/mcp/.well-known/oauth-protected-resource");
        Assert.That(resource.Value<string>("resource"), Is.EqualTo(Resource));
        var issuer = resource["authorization_servers"]![0]!.Value<string>();

        foreach (var path in new[] { "/api/mcp/.well-known/oauth-authorization-server", "/.well-known/oauth-authorization-server/api/mcp", "/api/mcp/.well-known/openid-configuration" })
        {
            var server = await GetJson(path);
            Assert.That(server.Value<string>("issuer"), Is.EqualTo(issuer), path);
            Assert.That(server["code_challenge_methods_supported"]!.Values<string>(), Is.EqualTo(new[] { "S256" }));
            Assert.That(server.Value<string>("token_endpoint"), Is.EqualTo(Resource + "/oauth/token"));
            Assert.That(server.Value<string>("registration_endpoint"), Is.EqualTo(Resource + "/oauth/register"));
        }
        Assert.That((await GetJson("/.well-known/oauth-protected-resource/api/mcp")).Value<string>("resource"), Is.EqualTo(Resource));
    }

    [Test]
    public async Task The_endpoint_tells_clients_where_to_log_in()
    {
        using var response = await Mcp(null, "tools/list");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(response.Headers.WwwAuthenticate.ToString(),
            Is.EqualTo("Bearer resource_metadata=\"https://sky.coflnet.com/api/mcp/.well-known/oauth-protected-resource\""));
    }

    [Test]
    public async Task Full_login_refresh_and_revoke()
    {
        var clientId = await Register();
        var (verifier, challenge) = Pkce();

        // the app sends the browser to authorize, which parks the request for the consent page
        using var authorize = await client.GetAsync(QueryHelpers.AddQueryString("/api/mcp/oauth/authorize", new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = Redirect,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = "s1",
            ["resource"] = Resource,
        }));
        Assert.That(authorize.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        var consentPage = authorize.Headers.Location!.ToString();
        Assert.That(consentPage, Does.StartWith("https://sky.coflnet.com/mcp/authorize?request="));
        var requestId = QueryHelpers.ParseQuery(new Uri(consentPage).Query)["request"].ToString();

        var shown = await GetJson($"/api/mcp/oauth/request/{requestId}");
        Assert.That(shown.Value<string>("clientName"), Is.EqualTo("Claude"));
        Assert.That(shown.Value<string>("redirectHost"), Is.EqualTo("claude.ai"));

        // the user logs in on the website and turns on account data
        var back = await Consent(requestId, "user-42", true, McpGroups.Account);
        var callback = QueryHelpers.ParseQuery(new Uri(back).Query);
        Assert.That(back, Does.StartWith(Redirect));
        Assert.That(callback["state"].ToString(), Is.EqualTo("s1"));
        Assert.That(callback["iss"].ToString(), Is.EqualTo(Resource));
        var code = callback["code"].ToString();

        var tokens = await Token(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = Redirect, ["code_verifier"] = verifier });
        Assert.That(tokens.Value<string>("token_type"), Is.EqualTo("Bearer"));
        var access = tokens.Value<string>("access_token");

        // a code works once
        var again = await TokenError(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = Redirect, ["code_verifier"] = verifier });
        Assert.That(again, Is.EqualTo("invalid_grant"));

        // the token works and the client sees the groups the user picked
        Assert.That(await ExecuteDescription(access), Does.Contain("me.account()"));

        // refreshing replaces the refresh token
        var refreshed = await Token(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.Value<string>("refresh_token"), ["client_id"] = clientId });
        var reused = await TokenError(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = tokens.Value<string>("refresh_token"), ["client_id"] = clientId });
        Assert.That(reused, Is.EqualTo("invalid_grant"));
        var newAccess = refreshed.Value<string>("access_token");
        Assert.That(await ExecuteDescription(newAccess), Does.Contain("me.account()"));

        // the settings page lists the app and can take account data away again
        var settings = await Send(HttpMethod.Get, "/api/mcp/settings", "user-42");
        var listed = settings["clients"]!.Single(c => c.Value<string>("id") == "oauth:" + clientId);
        Assert.That(listed.Value<string>("host"), Is.EqualTo("claude.ai"));
        Assert.That(listed["groups"]!.Values<string>(), Is.EqualTo(new[] { McpGroups.Account }));
        Assert.That(settings["blocked"]!.Type, Is.EqualTo(JTokenType.Null));
        await Send(HttpMethod.Put, $"/api/mcp/settings/clients/oauth:{clientId}", "user-42", new JObject { ["groups"] = new JArray() });
        Assert.That(await ExecuteDescription(newAccess), Does.Not.Contain("me.account()"));

        // disconnecting stops the token and the refresh token at once
        await Send(HttpMethod.Put, $"/api/mcp/settings/clients/oauth:{clientId}", "user-42", new JObject { ["revoked"] = true });
        using var revoked = await Mcp(newAccess, "tools/list");
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(revoked.Headers.WwwAuthenticate.ToString(), Does.Contain("error=\"invalid_token\""));
        var afterRevoke = await TokenError(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshed.Value<string>("refresh_token"), ["client_id"] = clientId });
        Assert.That(afterRevoke, Is.EqualTo("invalid_grant"));
    }

    [Test]
    public async Task A_wrong_verifier_gets_no_token()
    {
        var clientId = await Register();
        var (_, challenge) = Pkce();
        var code = await LoginCode(clientId, challenge, "user-43");
        var (otherVerifier, _) = Pkce();

        var error = await TokenError(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["client_id"] = clientId, ["redirect_uri"] = Redirect, ["code_verifier"] = otherVerifier });
        Assert.That(error, Is.EqualTo("invalid_grant"));
    }

    [Test]
    public async Task Unregistered_redirects_are_never_followed()
    {
        var clientId = await Register();
        var (_, challenge) = Pkce();
        using var response = await client.GetAsync($"/api/mcp/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri=https%3A%2F%2Fevil.example%2Fcb&code_challenge={challenge}&code_challenge_method=S256");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(response.Headers.Location!.ToString(), Does.StartWith("https://sky.coflnet.com/mcp/authorize?error=invalid_request"));
    }

    [Test]
    public async Task Missing_pkce_is_sent_back_to_the_app()
    {
        var clientId = await Register();
        using var response = await client.GetAsync($"/api/mcp/oauth/authorize?response_type=code&client_id={clientId}&state=x");

        var location = response.Headers.Location!.ToString();
        Assert.That(location, Does.StartWith(Redirect + "?error=invalid_request"));
        Assert.That(location, Does.Contain("state=x"));
    }

    [Test]
    public async Task Script_urls_can_not_be_registered()
    {
        using var response = await client.PostAsync("/api/mcp/oauth/register", Json(new JObject
        {
            ["client_name"] = "Evil",
            ["redirect_uris"] = new JArray("javascript:alert(1)")
        }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(JObject.Parse(await response.Content.ReadAsStringAsync()).Value<string>("error"), Is.EqualTo("invalid_redirect_uri"));
        Assert.That(McpOAuthService.IsAllowedRedirect("http://127.0.0.1:3334/callback"), Is.True);
        Assert.That(McpOAuthService.IsAllowedRedirect("http://example.com/callback"), Is.False);
        Assert.That(McpOAuthService.IsAllowedRedirect("cursor://anysphere.cursor-retrieval/oauth/callback"), Is.True);
    }

    [Test]
    public async Task Users_without_premium_can_not_approve()
    {
        var clientId = await Register();
        var (_, challenge) = Pkce();
        var requestId = await StartLogin(clientId, challenge);

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/api/mcp/oauth/consent", "user-99",
            new JObject { ["request"] = requestId, ["approve"] = true }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(JObject.Parse(await response.Content.ReadAsStringAsync()).Value<string>("slug"), Is.EqualTo("premium_required"));

        // the settings page still opens and says why it can't be used
        var settings = await Send(HttpMethod.Get, "/api/mcp/settings", "user-99");
        Assert.That(settings.Value<string>("blocked"), Is.EqualTo("premium_required"));
    }

    [Test]
    public async Task Denying_sends_access_denied_back()
    {
        var clientId = await Register();
        var (_, challenge) = Pkce();
        var requestId = await StartLogin(clientId, challenge);

        var back = await Consent(requestId, "user-99", false);
        Assert.That(back, Does.StartWith(Redirect + "?error=access_denied"));
    }

    [Test]
    public async Task Redirect_uri_can_be_left_out_when_the_app_has_only_one()
    {
        var clientId = await Register();
        var (verifier, challenge) = Pkce();
        using var authorize = await client.GetAsync($"/api/mcp/oauth/authorize?response_type=code&client_id={clientId}&code_challenge={challenge}&code_challenge_method=S256");
        var requestId = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["request"].ToString();
        var back = await Consent(requestId, "user-42", true);
        Assert.That(back, Does.StartWith(Redirect + "?code="));
        var code = QueryHelpers.ParseQuery(new Uri(back).Query)["code"].ToString();

        var tokens = await Token(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier, ["client_id"] = clientId });
        Assert.That(tokens.Value<string>("access_token"), Does.StartWith("mcp_at_"));
    }

    [Test]
    public async Task A_login_request_can_only_be_answered_once()
    {
        var clientId = await Register();
        var (_, challenge) = Pkce();
        var requestId = await StartLogin(clientId, challenge);
        await Consent(requestId, "user-42", true);

        using var again = await client.SendAsync(Request(HttpMethod.Post, "/api/mcp/oauth/consent", "user-42",
            new JObject { ["request"] = requestId, ["approve"] = true }));
        Assert.That(again.IsSuccessStatusCode, Is.False);
    }

    private async Task<string> Register()
    {
        using var response = await client.PostAsync("/api/mcp/oauth/register", Json(new JObject
        {
            ["client_name"] = "Claude",
            ["redirect_uris"] = new JArray(Redirect),
            ["token_endpoint_auth_method"] = "none"
        }));
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created), body);
        return JObject.Parse(body).Value<string>("client_id");
    }

    private async Task<string> StartLogin(string clientId, string challenge)
    {
        using var authorize = await client.GetAsync($"/api/mcp/oauth/authorize?response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={challenge}&code_challenge_method=S256");
        return QueryHelpers.ParseQuery(authorize.Headers.Location!.Query)["request"].ToString();
    }

    private async Task<string> LoginCode(string clientId, string challenge, string user)
    {
        var back = await Consent(await StartLogin(clientId, challenge), user, true);
        return QueryHelpers.ParseQuery(new Uri(back).Query)["code"].ToString();
    }

    private async Task<string> Consent(string requestId, string user, bool approve, params string[] groups)
    {
        var result = await Send(HttpMethod.Post, "/api/mcp/oauth/consent", user,
            new JObject { ["request"] = requestId, ["approve"] = approve, ["groups"] = new JArray(groups) });
        return result.Value<string>("redirectUrl");
    }

    private async Task<JObject> Token(Dictionary<string, string> form)
    {
        using var response = await client.PostAsync("/api/mcp/oauth/token", new FormUrlEncodedContent(form));
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, body);
        Assert.That(response.Headers.CacheControl?.NoStore, Is.True);
        return JObject.Parse(body);
    }

    private async Task<string> TokenError(Dictionary<string, string> form)
    {
        using var response = await client.PostAsync("/api/mcp/oauth/token", new FormUrlEncodedContent(form));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        return JObject.Parse(await response.Content.ReadAsStringAsync()).Value<string>("error");
    }

    private async Task<string> ExecuteDescription(string accessToken)
    {
        using var response = await Mcp(accessToken, "tools/list");
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, body);
        var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        return JObject.Parse(json)["result"]!["tools"]!.First(t => t.Value<string>("name") == "execute").Value<string>("description");
    }

    private Task<HttpResponseMessage> Mcp(string accessToken, string method)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, McpServerSetup.Path)
        {
            Content = Json(new JObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = new JObject() })
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (accessToken != null)
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        return client.SendAsync(request);
    }

    private async Task<JObject> GetJson(string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), path + " " + body);
        return JObject.Parse(body);
    }

    private async Task<JObject> Send(HttpMethod method, string path, string user, JObject body = null)
    {
        using var response = await client.SendAsync(Request(method, path, user, body));
        var text = await response.Content.ReadAsStringAsync();
        Assert.That(response.IsSuccessStatusCode, Is.True, path + " " + text);
        return JObject.Parse(text);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string user, JObject body)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("GoogleToken", user);
        if (body != null)
            request.Content = Json(body);
        return request;
    }

    private static StringContent Json(JObject body) => new(body.ToString(), Encoding.UTF8, "application/json");

    private static (string verifier, string challenge) Pkce()
    {
        var verifier = Base64UrlTextEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (verifier, Base64UrlTextEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>The GoogleToken header is "user-{id}".</summary>
    private sealed class FakeGoogleLogin() : GoogletokenService(null, null)
    {
        public override Task<GoogleUser> GetUserWithToken(ControllerBase controller, bool highSecurity = false)
        {
            var token = controller.Request.Headers["GoogleToken"].ToString();
            if (!token.StartsWith("user-"))
                throw new CoflnetException("missing_authorization_header", "no login");
            return Task.FromResult(new GoogleUser { Id = int.Parse(token["user-".Length..]), Email = "flipper@example.com" });
        }
    }

    /// <summary>User 99 has no premium, everyone else has.</summary>
    private sealed class TestAuthenticator(McpSettingsStore settings, McpOAuthService oauth) : McpAuthenticator(null, null, settings, oauth)
    {
        public override Task<string> CheckEligible(GoogleUser user)
            => user.Id == 99
                ? throw new McpAuthException(403, "premium_required", "needs premium")
                : Task.FromResult("premium");

        protected override bool TryGetUser(int userId, out GoogleUser user)
        {
            user = new GoogleUser { Id = userId, Email = "flipper@example.com" };
            return true;
        }
    }

    private sealed class MemorySettings(IMcpKeyValueStore values) : McpSettingsStore(null, values)
    {
        private readonly Dictionary<int, string> stored = new();

        public override Task<McpSettings> Get(int userId)
        {
            lock (stored)
                return Task.FromResult(stored.TryGetValue(userId, out var json)
                    ? Newtonsoft.Json.JsonConvert.DeserializeObject<McpSettings>(json) : new McpSettings());
        }

        public override Task Save(int userId, McpSettings value)
        {
            lock (stored)
                stored[userId] = Newtonsoft.Json.JsonConvert.SerializeObject(value);
            return Task.CompletedTask;
        }
    }

    private sealed class NoLimits() : McpGuard(null)
    {
        public override Task CountCall(int userId) => Task.CompletedTask;
        public override Task<IAsyncDisposable> LockExecute(int userId) => Task.FromResult<IAsyncDisposable>(new Nothing());
        public override Task Log(int userId, McpActivity activity) => Task.CompletedTask;

        private sealed class Nothing : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
