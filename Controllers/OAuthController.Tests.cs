using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class OAuthControllerTests
{
    private const string Callback = "https://app.example/callback?lang=en";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private readonly Dictionary<RedisKey, RedisValue> store = new();
    private readonly DefaultHttpContext apiRequest = new();
    private OAuthTokens tokens;
    private IHost host;
    private HttpClient client;

    [OneTimeSetUp]
    public async Task Start()
    {
        var db = new Mock<IDatabase>(MockBehavior.Strict);
        db.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), When.Always))
            .ReturnsAsync((RedisKey key, RedisValue value, TimeSpan? expiry, When _) =>
            {
                Assert.That(expiry, Is.EqualTo(key.ToString().Contains(":code:") ? TimeSpan.FromMinutes(5) : TimeSpan.FromDays(1)));
                store.Add(key, value);
                return true;
            });
        db.Setup(d => d.StringGetDeleteAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .ReturnsAsync((RedisKey key, CommandFlags _) => store.Remove(key, out var value) ? value : RedisValue.Null);
        db.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), CommandFlags.None))
            .ReturnsAsync((RedisKey key, CommandFlags _) => store.GetValueOrDefault(key));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.GetDatabase(-1, null)).Returns(db.Object);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.SetupGet(a => a.HttpContext).Returns(apiRequest);
        tokens = new OAuthTokens(redis.Object, accessor.Object);

        var google = new Mock<GoogletokenService>(null, NullLogger<GoogletokenService>.Instance, tokens);
        google.Setup(g => g.GetUserWithToken("site", true))
            .ReturnsAsync(new GoogleUser { Id = 42, GoogleId = "sub", Email = "me@example.org", CreatedAt = DateTime.UnixEpoch });
        host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddControllers().AddApplicationPart(typeof(OAuthController).Assembly).AddNewtonsoftJson();
                services.AddSingleton(google.Object);
                services.AddSingleton(tokens);
                services.AddSingleton(new PremiumTierService(null, null));
                services.AddAuthentication("test").AddScheme<CustomAuthenticationSchemeOptions, CustomAuthenticationHandler>("test", _ => { });
                services.AddAuthorization();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
        client = host.GetTestClient();
    }

    [OneTimeTearDown]
    public void Stop()
    {
        client?.Dispose();
        host?.Dispose();
    }

    [SetUp]
    public void Reset() => store.Clear();

    private async Task<HttpResponseMessage> Consent(string endpoint = "authorize", string login = "site",
        string redirect = Callback, string origin = "https://sky.coflnet.com", string approved = "true", string method = "S256",
        string scope = null, string clientId = "app")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/oauth/" + endpoint);
        request.Headers.Add("Origin", origin);
        if (login != null)
            request.Headers.Add("Authorization", "Bearer " + login);
        var fields = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["redirect_uri"] = redirect, ["state"] = "a&b",
            ["code_challenge"] = Challenge, ["code_challenge_method"] = method, ["approved"] = approved
        };
        if (scope != null) fields["scope"] = scope;
        if (clientId != null) fields["client_id"] = clientId;
        request.Content = new FormUrlEncodedContent(fields);
        return await client.SendAsync(request);
    }

    [Test]
    public async Task OnlyApprovedWebsiteLoginCanIssueACode()
    {
        Assert.That((await Consent("client", null)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await Consent(login: null)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Consent(login: "other")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Consent(approved: "false")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Consent(origin: "https://app.example")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await Consent(scope: "admin")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((await Consent(method: "plain")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(store, Is.Empty);
    }

    [TestCase("http://app.example/callback")]
    [TestCase("http://localhost.example:7000/")]
    [TestCase("https://user@app.example/")]
    [TestCase("https://app.example/#fragment")]
    [TestCase("https://app.example/?state=other")]
    [TestCase("file:///callback")]
    public async Task RejectsUnsafeCallbacks(string redirect)
    {
        Assert.That((await Consent(redirect: redirect)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(store, Is.Empty);
    }

    [TestCase("http://127.0.0.1:53687/oauth/callback")]
    [TestCase("http://[::1]:65123/callback")]
    [TestCase("http://localhost:5588/callback")]
    public async Task LoopbackWithoutRegistrationOrClientIdDefaultsToRead(string redirect)
    {
        using var preview = await Consent("client", null, redirect, clientId: null);
        var app = JObject.Parse(await preview.Content.ReadAsStringAsync());
        Assert.That(app.Value<string>("scope"), Is.EqualTo("read"));
        Assert.That(app.Value<string>("redirect_uri"), Is.EqualTo(redirect));
        using var approval = await Consent(redirect: redirect, clientId: null);
        var callback = JObject.Parse(await approval.Content.ReadAsStringAsync()).Value<string>("redirect_uri");
        var code = QueryHelpers.ParseQuery(new Uri(callback).Query)["code"].ToString();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["redirect_uri"] = redirect, ["code"] = code,
            ["code_verifier"] = Verifier, ["scope"] = "read write"
        });
        using var exchange = await client.PostAsync("/api/oauth/token", form);
        var grant = JObject.Parse(await exchange.Content.ReadAsStringAsync());
        Assert.That(grant.Value<string>("scope"), Is.EqualTo("read"));
        var token = grant.Value<string>("access_token");
        apiRequest.Request.Method = "GET";
        Assert.That(await tokens.Resolve(token), Is.EqualTo(42));
        apiRequest.Request.Method = "POST";
        Assert.That(await tokens.Resolve(token), Is.Null);
    }

    [Test]
    public async Task OneTimeCodeBindsClientRedirectAndVerifier()
    {
        using var approval = await Consent(scope: "read write");
        Assert.That(approval.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var callback = JObject.Parse(await approval.Content.ReadAsStringAsync()).Value<string>("redirect_uri");
        var query = QueryHelpers.ParseQuery(new Uri(callback).Query);
        Assert.That(query["lang"].ToString(), Is.EqualTo("en"));
        Assert.That(query["state"].ToString(), Is.EqualTo("a&b"));
        var code = query["code"].ToString();
        Assert.That(await tokens.Exchange(code, "other", Callback, Verifier), Is.Null);
        Assert.That(await tokens.Exchange(code, "app", Callback + "x", Verifier), Is.Null);
        Assert.That(await tokens.Exchange(code, "app", Callback, Verifier + "x"), Is.Null);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["client_id"] = "app", ["redirect_uri"] = Callback,
            ["code"] = code, ["code_verifier"] = Verifier
        });
        using var exchange = await client.PostAsync("/api/oauth/token", form);
        Assert.That(exchange.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(exchange.Headers.CacheControl.NoStore, Is.True);
        var grant = JObject.Parse(await exchange.Content.ReadAsStringAsync());
        Assert.That(grant.Value<int>("expires_in"), Is.EqualTo(86400));
        var token = grant.Value<string>("access_token");
        Assert.That(grant.Value<string>("scope"), Is.EqualTo("read write"));
        apiRequest.Request.Method = "POST";
        Assert.That(GoogletokenService.IsDelegated("Bearer " + token), Is.True);
        Assert.That(await tokens.Resolve(token), Is.EqualTo(42));
        Assert.That(await tokens.Exchange(code, "app", Callback, Verifier), Is.Null);
        Assert.That(store.Keys, Has.None.Matches<RedisKey>(k => k.ToString().Contains(token)));
        var google = new GoogletokenService(null, NullLogger<GoogletokenService>.Instance, tokens);
        Assert.ThrowsAsync<CoflnetException>(() => google.GetUserWithToken(token, highSecurity: true));
    }
}
