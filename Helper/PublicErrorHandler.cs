using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Helper;

/// <summary>Expose only a recorded trace reference for internal failures, including upstream errors.</summary>
public sealed class PublicErrorHandler(ActivitySource source, ILogger<PublicErrorHandler> logger) : IExceptionHandler
{
    // Same names and help text as the shared ErrorHandler: prometheus-net returns the existing
    // instance, so the canary's sky_api_error gate keeps counting what it counted before this handler.
    private static readonly Prometheus.Counter ErrorCount =
        Prometheus.Metrics.CreateCounter("sky_api_error", "Counts the amount of error responses handed out");
    private static readonly Prometheus.Counter ForwardCount =
        Prometheus.Metrics.CreateCounter("sky_api_error_forward", "Counts the responses for invalid requests");

    /// <inheritdoc/>
    public async ValueTask<bool> TryHandleAsync(HttpContext context, System.Exception error, CancellationToken cancellationToken)
    {
        if (error is CoflnetException)
            return false; // The shared handler formats user-facing validation errors.

        CountError(error);
        Activity.Current?.SetStatus(ActivityStatusCode.Error);
        using var span = source.StartActivity("error", ActivityKind.Producer);
        span?.SetStatus(ActivityStatusCode.Error);
        span?.AddEvent(new ActivityEvent("error", tags: new ActivityTagsCollection
        {
            { "type", error.GetType().FullName }, { "path", context.Request.Path.Value }
        }));
        var trace = span?.TraceId.ToString() ?? Activity.Current?.TraceId.ToString();
        logger.LogError(error, "Request failed. Trace {TraceId}", trace);
        context.Response.StatusCode = error is Payments.Client.Client.ApiException { ErrorCode: >= 500 and <= 599 } upstream
            ? upstream.ErrorCode : StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(new ErrorResponse
        {
            Slug = "internal_error",
            Message = "An unexpected error occurred. Please include the trace ID when contacting support.",
            Trace = trace
        }, cancellationToken);
        return true;
    }

    /// <summary>Mirrors the shared handler: forwarded upstream errors are counted separately from internal ones.</summary>
    private static void CountError(System.Exception error)
    {
        var forwarded = error.Message.StartsWith("Error calling ") && error.Message.Contains("trace\":");
        (forwarded ? ForwardCount : ErrorCount).Inc();
    }
}
