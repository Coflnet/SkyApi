using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Linq;

namespace Coflnet.Sky.Api.Helper
{
    /// <summary>
    /// Documents the security schemes accepted by each protected endpoint.
    /// </summary>
    public class AuthorizeCheckOperationFilter : IOperationFilter
    {
        /// <inheritdoc/>
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            var controller = context.MethodInfo.DeclaringType;
            var hasAuthorize = controller?.GetCustomAttributes(true).OfType<AuthorizeAttribute>().Any() == true
                             || context.MethodInfo.GetCustomAttributes(true).OfType<AuthorizeAttribute>().Any();
            var hasApiKey = controller == typeof(ModBridgeController)
                || context.MethodInfo.GetParameters().Any(parameter => parameter.ParameterType == typeof(ApiKeyService));
            var hasAccountToken = hasAuthorize || controller == typeof(ModBridgeController)
                || (controller == typeof(FlipController) && context.MethodInfo.Name == nameof(FlipController.PostBazaarPlanTrackItem))
                || (controller == typeof(AuctionsController) && context.MethodInfo.Name == nameof(AuctionsController.GetLowSupply));

            if (hasAccountToken)
            {
                // Add a detailed 401 response body explaining how to provide tokens
                var instructionText = "Missing or invalid token. Provide a valid token in one of the headers:\n" +
                                      "- Authorization: Bearer {token}\n" +
                                      "- GoogleToken: {token}\n\n" +
                                      "See https://sky.coflnet.com/api for documentation.";

                operation.Responses.TryAdd("401", new OpenApiResponse
                {
                    Description = "Unauthorized",
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/json"] = new OpenApiMediaType
                        {
                            Schema = new OpenApiSchema { Type = JsonSchemaType.Object, Properties = new Dictionary<string, IOpenApiSchema>
                                {
                                    ["message"] = new OpenApiSchema { Type = JsonSchemaType.String }
                                }
                            },
                            Example = JsonNode.Parse("{\"message\": \"" + instructionText.Replace("\n", "\\n") + "\"}")
                        },
                        ["text/plain"] = new OpenApiMediaType
                        {
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                            Example = JsonValue.Create(instructionText)
                        }
                    }
                });

                operation.Responses.TryAdd("403", new OpenApiResponse { Description = "Forbidden" });

                operation.Security = new List<OpenApiSecurityRequirement>
                {
                    new OpenApiSecurityRequirement
                    {
                        [
                            new OpenApiSecuritySchemeReference("Bearer", context.Document)
                        ] = new List<string>()
                    },
                    new OpenApiSecurityRequirement
                    {
                        [
                            new OpenApiSecuritySchemeReference("GoogleToken", context.Document)
                        ] = new List<string>()
                    }
                };
            }

            if (hasApiKey)
            {
                (operation.Security ??= []).Add(new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference("ApiKey", context.Document)] = []
                });
                if (operation.Parameters != null)
                {
                    foreach (var parameter in operation.Parameters.OfType<OpenApiParameter>())
                    {
                        if (parameter.In == ParameterLocation.Query && parameter.Name == "apiKey")
                        {
                            parameter.Deprecated = true;
                            parameter.Description = "Legacy query parameter. Prefer the X-Api-Key authorization header.";
                        }
                    }
                }
            }
        }
    }
}
