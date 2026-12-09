using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.ModCommands.Client.Api;
using Microsoft.AspNetCore.Mvc;

namespace Coflnet.Sky.Api.Services;

/// <summary>Provides api key operations.</summary>
public class ApiKeyService
{
    private IApiKeyApi keyApi;
    /// <summary>Initializes a new instance of the <see cref="ApiKeyService"/> class.</summary>
    public ApiKeyService(IApiKeyApi keyApi)
    {
        this.keyApi = keyApi;
    }
    /// <summary>Gets key info.</summary>
    public virtual async Task<ModCommands.Client.Model.ApiKeyInfoResponse> GetKeyInfo(ControllerBase controller)
    {
        var Request = controller.Request;
        var apiKey = Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues value) ? value.ToString() :
                                 Request.Headers.TryGetValue("x-api-key", out value) ? value.ToString() :
                                 Request.Query.ContainsKey("apiKey") ? Request.Query["apiKey"].ToString() :
                                 Request.Query.ContainsKey("apikey") ? Request.Query["apikey"].ToString() :
                                 Request.Query.ContainsKey("key") ? Request.Query["key"].ToString() :
                                 null;

        if (string.IsNullOrEmpty(apiKey))
            throw new CoflnetException("unauthorized", "API key not provided add x-api-key header or apiKey GET parameter containing api key avalable from `/cofl api new` in game");

        return await GetKeyInfo(apiKey);
    }

    /// <summary>Validates the given key, throws if it is unknown or inactive.</summary>
    public virtual async Task<ModCommands.Client.Model.ApiKeyInfoResponse> GetKeyInfo(string apiKey)
    {
        // validate key (throws/returns error when invalid depending on implementation)
        var keyResponse = await keyApi.ApiKeyValidateKeyGetAsync(apiKey);
        if (!keyResponse.TryOk(out var keyInfo))
            throw new CoflnetException("unauthorized", "Invalid API key");
        return keyInfo;
    }
}
