using Prometheus;
using Coflnet.Sky.Core;
using Google.Apis.Auth;
using Coflnet.Sky.Commands.Shared;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using RestSharp;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api;
/// <summary>
/// 
/// </summary>
public class GoogletokenService
{
    private Counter GoogleWebSignaturesValidatedSuccessfully = Metrics.CreateCounter("sky_api_google_web_signatures_validated_successfully", "The number of google web signatures validated successfully");

    private Counter GoogleWebSignaturesValidationFailed = Metrics.CreateCounter("sky_api_google_web_signatures_validations_failed", "The number of exceptions while validating google web signatures");

    TokenService tokenService;
    ILogger<GoogletokenService> logger;

    /// <summary>Initializes a new instance of the <see cref="GoogletokenService"/> class.</summary>
    public GoogletokenService(TokenService tokenService, ILogger<GoogletokenService> logger)
    {
        this.tokenService = tokenService;
        this.logger = logger;
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="token"></param>
    /// <param name="highSecurity"></param>
    /// <returns></returns>
    public virtual async Task<GoogleUser> GetUserWithToken(string token, bool highSecurity = false)
    {
        token = token.Replace("Bearer ", "");
        // high security mode is currently requiring a google login
        if (!highSecurity && tokenService.TryGetEmailFromToken(token, out var email))
        {
            return await UserService.Instance.GetUserByEmail(email);
        }
        var tokenData = await ValidateToken(token);
        try
        {
            return UserService.Instance.GetOrCreateUser(tokenData.Subject, tokenData.Email);
        }
        catch (Exception e)
        {
            logger.LogError(e, "user get with token: ");
            var request = new RestRequest("user", Method.Post).AddJsonBody(new GoogleUser() { GoogleId = tokenData.Subject, Email = tokenData.Email });
            var response = await IndexerClient.Client.ExecuteAsync<GoogleUser>(request);
            var user = response.Data;
            logger.LogInformation("created new user {userId}", user.Id);
            return user;
        }
    }

    /// <summary>
    /// 
    /// </summary>
    /// <param name="controllerInstance"></param>
    /// <param name="highSecurity"></param>
    /// <returns></returns>
    /// <exception cref="CoflnetException"></exception>
    public async Task<GoogleUser> GetUserWithToken(ControllerBase controllerInstance, bool highSecurity = false)
    {
        if (!controllerInstance.Request.Headers.TryGetValue("Authorization", out StringValues value)
                && !controllerInstance.Request.Headers.TryGetValue("GoogleToken", out value))
            throw new CoflnetException("missing_authorization_header", "The authorization header is missing");
        return await GetUserWithToken(value, highSecurity);
    }

    /// <summary>Gets user id.</summary>
    public async Task<string> GetUserId(ControllerBase controllerInstance, bool highSecurity = false)
    {
        return (await GetUserWithToken(controllerInstance, highSecurity)).Id.ToString();
    }

    /// <summary>
    /// Validates and extracts the token content
    /// </summary>
    /// <param name="token"></param>
    /// <returns></returns>
    /// <exception cref="CoflnetException">Token is invalid</exception>
    public async Task<GoogleJsonWebSignature.Payload> ValidateToken(string token)
    {
        try
        {
            // GET /api/premium/transactions intentionally accepts tokens issued to third-party spending apps.
            // Callers that authorize purchases, account linking, or other writes must enforce their own client restrictions.
            var tokenData = await GoogleJsonWebSignature.ValidateAsync(token);

            GoogleWebSignaturesValidatedSuccessfully.Inc();
            return tokenData;
        }
        catch (InvalidJwtException)
        {
            GoogleWebSignaturesValidationFailed.Inc();
            throw new CoflnetException("invalid_token", "The provided credential token could not be validated by google, try logging out and in again");
        }
        catch (Exception e)
        {
            logger.LogError("Google token validation failed with {ErrorType}", e.GetType().Name);
            throw new CoflnetException("invalid_token", "The provided credential token could not be validated by google, try logging out and in again");
        }
    }
}
