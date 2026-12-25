using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using System;
using System.Linq;
using System.Net.Http.Headers;

namespace Coflnet.Sky.Api.Helper
{
    /// <summary>
    /// Custom authentication scheme options
    /// </summary>
    public class CustomAuthenticationSchemeOptions : AuthenticationSchemeOptions
    {
    }

    /// <summary>
    /// Custom authentication handler that integrates with the existing Google token system
    /// </summary>
    public class CustomAuthenticationHandler : AuthenticationHandler<CustomAuthenticationSchemeOptions>
    {
        private readonly PremiumTierService premiumTierService;

        /// <summary>
        /// Initializes a new instance of the CustomAuthenticationHandler
        /// </summary>
        public CustomAuthenticationHandler(IOptionsMonitor<CustomAuthenticationSchemeOptions> options,
            ILoggerFactory logger, UrlEncoder encoder,
            PremiumTierService premiumTierService)
            : base(options, logger, encoder)
        {
            this.premiumTierService = premiumTierService;
        }

        /// <summary>
        /// Handles the authentication
        /// </summary>
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Controller.PremiumController.IsPlaySubscriptionCompletion(Context.GetEndpoint()))
                return AuthenticateResult.NoResult();

            var isMcp = Context.GetEndpoint()?.Metadata.GetMetadata<McpEndpoint>() != null;

            // Check for Authorization header with Bearer token or GoogleToken header
            var authorizationHeader = Request.Headers["Authorization"].FirstOrDefault();
            var googleTokenHeader = Request.Headers["GoogleToken"].FirstOrDefault();

            string token = null;
            if (isMcp)
            {
                if (!AuthenticationHeaderValue.TryParse(authorizationHeader, out var bearer)
                    || !bearer.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                    || bearer.Parameter?.StartsWith(OAuthTokens.Prefix, StringComparison.Ordinal) != true)
                    return AuthenticateResult.NoResult();
                token = bearer.Parameter;
            }
            else if (!string.IsNullOrEmpty(authorizationHeader) && authorizationHeader.StartsWith("Bearer "))
            {
                token = authorizationHeader.Substring("Bearer ".Length).Trim();
            }
            else if (!string.IsNullOrEmpty(googleTokenHeader))
            {
                token = googleTokenHeader;
            }

            if (string.IsNullOrEmpty(token))
            {
                return AuthenticateResult.NoResult();
            }

            try
            {
                // Use the existing GoogleTokenService to validate the token
                var action = Context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
                // A delegated grant or a renewable website session must never authorize a new grant.
                var approval = action?.ControllerTypeInfo.AsType() == typeof(Controller.OAuthController);
                var user = isMcp
                    ? await GetMcpUser(token)
                    : await Context.RequestServices.GetRequiredService<GoogletokenService>().GetUserWithToken(token, highSecurity: approval);

                if (user == null)
                {
                    return AuthenticateResult.Fail("Invalid token");
                }
                if (!Request.Path.Equals(
                        new Microsoft.AspNetCore.Http.PathString("/api/user/terms"),
                        StringComparison.OrdinalIgnoreCase)
                    && !await UserService.Instance.CanSignInUnderPriorAgreement(user))
                    return AuthenticateResult.Fail("terms_acceptance_required");

                // Create claims for the authenticated user
                var claims = new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                    new Claim(ClaimTypes.Email, user.Email ?? ""),
                    new Claim("GoogleId", user.GoogleId ?? ""),
                };

                var identity = new ClaimsIdentity(claims, Scheme.Name);
                var principal = new ClaimsPrincipal(identity);
                var ticket = new AuthenticationTicket(principal, Scheme.Name);

                return AuthenticateResult.Success(ticket);
            }
            catch (CoflnetException ex) when (ex.Slug == "invalid_token")
            {
                return AuthenticateResult.Fail("Invalid token");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error validating token");
                return AuthenticateResult.Fail("Token validation failed");
            }
        }

        private async Task<GoogleUser> GetMcpUser(string token)
        {
            var services = Context.RequestServices;
            if (await services.GetRequiredService<OAuthTokens>().ResolveMcp(token) is not int id)
                return null;
            return await services.GetRequiredService<HypixelContext>().Users.FindAsync([id], Context.RequestAborted);
        }
    }
}
