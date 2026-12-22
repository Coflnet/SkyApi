using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Services;

/// <summary>Short-lived, single-use authorization codes and non-renewable SkyApi grants.</summary>
public class OAuthTokens(IConnectionMultiplexer redis, IHttpContextAccessor context)
{
    internal const string Prefix = "sky_oat_";
    internal const int LifetimeSeconds = 86400;
    private static string RandomValue() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    private static string Hash(string value) => WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Bind all inputs before GETDEL so a mismatched client or verifier cannot consume the grant.
    private static RedisKey CodeKey(string code, string client, string redirect, string challenge) =>
        "sky:oauth:code:" + Hash($"{code}\n{client}\n{redirect}\n{challenge}");

    internal async Task<string> IssueCode(int userId, string client, string redirect, string challenge, string scope)
    {
        var code = RandomValue();
        await redis.GetDatabase().StringSetAsync(CodeKey(code, client, redirect, challenge), $"{userId}:{scope}", TimeSpan.FromMinutes(5), When.Always);
        return code;
    }

    internal async Task<(string Token, string Scope)?> Exchange(string code, string client, string redirect, string verifier)
    {
        var db = redis.GetDatabase();
        var grant = await db.StringGetDeleteAsync(CodeKey(code, client, redirect, Hash(verifier)));
        if (grant.IsNull)
            return null;
        var token = Prefix + RandomValue();
        await db.StringSetAsync("sky:oauth:access:" + Hash(token), grant, TimeSpan.FromSeconds(LifetimeSeconds), When.Always);
        return (token, grant.ToString().Split(':')[1]);
    }

    internal Task<int?> Resolve(string token) =>
        Resolve(token, context.HttpContext?.Request.Method is "GET" or "HEAD");

    // MCP uses POST for read-only tool calls.
    internal Task<int?> ResolveMcp(string token) => Resolve(token, canRead: true);

    private async Task<int?> Resolve(string token, bool canRead)
    {
        var grant = await redis.GetDatabase().StringGetAsync("sky:oauth:access:" + Hash(token));
        if (grant.IsNull)
            return null;
        var parts = grant.ToString().Split(':');
        if (parts[1] == "read write" || (parts[1] == "read" && canRead))
            return int.Parse(parts[0]);
        return null;
    }
}
