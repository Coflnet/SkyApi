using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>The authenticated user of an MCP request and what the connected client may do.</summary>
/// <param name="User">Coflnet user</param>
/// <param name="Tier">Tier from <see cref="PremiumTierService.GetTier"/></param>
/// <param name="ClientId">Which connected client sent the request, e.g. api-key:ab12cd34</param>
/// <param name="Groups">Permission groups this client has, see <see cref="McpGroups"/></param>
public record McpPrincipal(GoogleUser User, string Tier, string ClientId, IReadOnlySet<string> Groups)
{
    /// <summary>Key of <see cref="HttpContext.Items"/> the principal is stored under.</summary>
    public const string ItemKey = "mcp.principal";

    /// <summary>Whether the client may use functions of the group.</summary>
    public bool Allows(string group) => McpGroups.AlwaysOn.Contains(group) || Groups.Contains(group);
}

/// <summary>State of one execute call, shared by all function calls of the script.</summary>
public class McpCall
{
    /// <summary>Most function calls one script may make.</summary>
    public const int MaxCalls = 50;

    /// <summary>Creates a new instance.</summary>
    /// <param name="principal">The calling user</param>
    /// <param name="services">Scoped services of this call</param>
    /// <param name="userToken">Short lived token of the user, passed to controllers so their own checks run</param>
    /// <param name="cancellationToken">Cancelled when the script times out or the request is aborted</param>
    public McpCall(McpPrincipal principal, IServiceProvider services, string userToken, CancellationToken cancellationToken)
    {
        Principal = principal;
        Services = services;
        UserToken = userToken;
        CancellationToken = cancellationToken;
    }

    /// <summary>The calling user.</summary>
    public McpPrincipal Principal { get; }
    /// <summary>Scoped services of this call.</summary>
    public IServiceProvider Services { get; }
    /// <summary>Token of the user that controllers receive in the GoogleToken header.</summary>
    public string UserToken { get; }
    /// <summary>Cancelled when the script times out or the request is aborted.</summary>
    public CancellationToken CancellationToken { get; }
    /// <summary>Names of the functions called so far, in order.</summary>
    public List<string> CalledFunctions { get; } = new();

    private int protectedEntriesShown;

    /// <summary>
    /// Takes the one entry of a protected (bought) config this execute call may reveal.
    /// Only one execute runs per user at a time, so this caps reveals at the speed of looking them up by hand.
    /// </summary>
    /// <returns>false if this call already revealed one</returns>
    public bool TryRevealProtectedEntry() => Interlocked.Exchange(ref protectedEntriesShown, 1) == 0;

    /// <summary>
    /// Creates a controller the way ASP.NET would for a request of this user, so its premium checks
    /// (<c>HasPremium(this)</c> etc.) see the same user and the paywalls stay exactly as on the website.
    /// </summary>
    public T Controller<T>() where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(Services);
        var context = new DefaultHttpContext { RequestServices = Services };
        context.Request.Headers["GoogleToken"] = UserToken;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, Principal.User.Id.ToString()),
            new Claim(ClaimTypes.Email, Principal.User.Email ?? ""),
        }, "mcp"));
        context.RequestAborted = CancellationToken;
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    /// <summary>A required service.</summary>
    public T Service<T>() where T : notnull => Services.GetRequiredService<T>();
}
