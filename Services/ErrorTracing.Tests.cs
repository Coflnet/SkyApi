using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Coflnet.Sky.Api;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Api.Helper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using OpenTelemetry;
using OpenTelemetry.Trace;

using Coflnet.Sky.Core;

namespace SkyApi.Services;

/// <summary>Support references must identify a recorded error even for unsampled requests.</summary>
public class ErrorTracingTests
{
    /// <summary>Malformed requests should not disclose the internal item type.</summary>
    [Test]
    public async Task InvalidPricingInputHidesFormatterDetails()
    {
        using var host = FlipControllerCacheTests.CreateHost(out _, builder => builder.ConfigureTestServices(services =>
        {
            services.AddControllers().AddControllersAsServices();
            services.AddSingleton(new ModController(null, null, null, null, null, null, null, null, null, null));
        }));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-ClientId", "cache-regression-test");
        using var response = await client.PostAsync("/api/mod/pricing/breakdown", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Not.Contain("ItemRepresent").And.Not.Contain("Coflnet.Sky"));
    }

    /// <summary>Uses the original routed action after exception handling clears the current endpoint.</summary>
    [TestCase("/api/premium/subscription/premium/playstore/complete", false)]
    [TestCase("/API/PREMIUM/SUBSCRIPTION/premium/PLAYSTORE/COMPLETE", false)]
    [TestCase("/api/premium/subscription/premium/playstore/complete/", false)]
    [TestCase("/api/premium/subscription/premium/playstore", true)]
    [TestCase("/api/topup/playstore/complete", true)]
    [TestCase("/api/topup/rates", true)]
    [TestCase("/api/oauth/token", false)]
    public async Task RequestBodyCaptureUsesOriginalRoutedAction(string path, bool capture)
    {
        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(services => services.AddControllers().AddApplicationPart(typeof(PremiumController).Assembly))
            .Configure(app =>
            {
                app.UseExceptionHandler(errors => errors.Run(context =>
                {
                    Assert.That(context.GetEndpoint(), Is.Null);
                    Assert.That(context.Features.Get<IExceptionHandlerFeature>()?.Endpoint?.Metadata
                        .GetMetadata<ControllerActionDescriptor>(), Is.Not.Null);
                    return context.Response.WriteAsync(Startup.ShouldCaptureRequestBody(context).ToString());
                }));
                app.UseRouting();
                app.Use(_ => context => throw new InvalidOperationException("test failure"));
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();

        using var response = await host.GetTestClient().PostAsync(path, null);

        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo(capture.ToString()));
    }

    /// <summary>Requests without an original action retain the shared handler's default capture behavior.</summary>
    [Test]
    public void RequestBodyCaptureDefaultsToEnabledWithoutExceptionEndpoint() =>
        Assert.That(Startup.ShouldCaptureRequestBody(new DefaultHttpContext()), Is.True);

    /// <summary>Exercises the error response and completed spans with local and remote parents.</summary>
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ReturnedTraceIdIdentifiesRecordedError(bool remoteParent, bool sampledParent)
    {
        using var source = new ActivitySource($"error-test-{Guid.NewGuid()}");
        // ASP.NET keeps a request activity for propagation even when tracing drops it.
        using var requestListener = new ActivityListener
        {
            ShouldListenTo = candidate => candidate == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Name == "request" ? ActivitySamplingResult.PropagationData : ActivitySamplingResult.None
        };
        ActivitySource.AddActivityListener(requestListener);
        var spans = new List<Activity>();
        using var provider = Sdk.CreateTracerProviderBuilder()
            .AddSource(source.Name)
            .SetSampler(new JaegerSercieExtention.ErrorPreservingSampler(new AlwaysOffSampler()))
            .AddProcessor(new CaptureProcessor(spans))
            .Build();
        var handler = new PublicErrorHandler(source, NullLogger<PublicErrorHandler>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Path = "/failed-request";
        context.Response.Body = new MemoryStream();
        var parent = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(),
            sampledParent ? ActivityTraceFlags.Recorded : ActivityTraceFlags.None, isRemote: remoteParent);
        using var request = source.StartActivity("request", ActivityKind.Server, parent);
        Assert.That(request, Is.Not.Null);
        Assert.That(request.Recorded, Is.EqualTo(sampledParent));
        using (var ordinary = source.StartActivity("ordinary"))
            Assert.That(ordinary?.Recorded ?? false, Is.EqualTo(sampledParent));

        var failure = new InvalidOperationException("Error calling internal-service: {\"trace\":\"internal-host\"}");
        Assert.That(await handler.TryHandleAsync(context, failure, default), Is.True);

        var error = spans.Find(span => span.OperationName == "error");
        Assert.That(error, Is.Not.Null, "The error must reach the processor even under an unsampled request.");
        Assert.That(error.Recorded, Is.True);
        Assert.That(error.Status, Is.EqualTo(ActivityStatusCode.Error));
        Assert.That(request.Status, Is.EqualTo(ActivityStatusCode.Error));
        Assert.That(error.TraceId, Is.EqualTo(request.TraceId));
        Assert.That(error.ParentSpanId, Is.EqualTo(request.SpanId));
        Assert.That(error.Events, Has.Some.Property("Name").EqualTo("error"));
        context.Response.Body.Position = 0;
        var response = JObject.Parse(await new StreamReader(context.Response.Body).ReadToEndAsync());
        Assert.That(context.Response.StatusCode, Is.EqualTo(500));
        Assert.That(response["trace"].Value<string>(), Is.EqualTo(error.TraceId.ToString()));
        Assert.That(response["message"].Value<string>(), Does.Not.Contain("internal-host"));
        Assert.That(response["slug"].Value<string>(), Is.EqualTo("internal_error"));
    }

    /// <summary>
    /// The registered exception handler runs before the shared handler's pipeline, so it must keep
    /// incrementing the sky_api_error counter that the sky-api canary analysis gates on.
    /// </summary>
    [Test]
    public async Task UnhandledExceptionThroughStartupPipelineIncrementsErrorCounter()
    {
        using var host = FlipControllerCacheTests.CreateHost(out _);
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-ClientId", "cache-regression-test"); // skips the redis rate limit
        var errors = ErrorCounter();
        var before = errors.Value;

        using var response = await client.GetAsync("/api/errorprobe/unhandled");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body["slug"].Value<string>(), Is.EqualTo("internal_error"));
        Assert.That(errors.Value, Is.EqualTo(before + 1));
    }

    /// <summary>User-facing validation errors keep their 400 response and are not counted as errors.</summary>
    [Test]
    public async Task CoflnetExceptionThroughStartupPipelineIsBadRequestWithoutErrorCount()
    {
        using var host = FlipControllerCacheTests.CreateHost(out _);
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-ClientId", "cache-regression-test"); // skips the redis rate limit
        var errors = ErrorCounter();
        var before = errors.Value;

        using var response = await client.GetAsync("/api/errorprobe/validation");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body["slug"].Value<string>(), Is.EqualTo("probe_invalid"));
        Assert.That(errors.Value, Is.EqualTo(before));
    }

    // Registering the shared metric again returns the instance the shared ErrorHandler increments.
    private static Prometheus.Counter ErrorCounter() =>
        Prometheus.Metrics.CreateCounter("sky_api_error", "Counts the amount of error responses handed out");

    private sealed class CaptureProcessor(List<Activity> spans) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity activity) => spans.Add(activity);
    }
}

/// <summary>Throws on demand so the real Startup pipeline can be exercised.</summary>
[Microsoft.AspNetCore.Mvc.ApiController]
[Microsoft.AspNetCore.Mvc.Route("api/errorprobe")]
public class ErrorProbeController : Microsoft.AspNetCore.Mvc.ControllerBase
{
    /// <summary>Throws a non-Coflnet exception.</summary>
    [Microsoft.AspNetCore.Mvc.HttpGet("unhandled")]
    public string Unhandled() => throw new InvalidOperationException("probe failure");

    /// <summary>Throws a user-facing validation exception.</summary>
    [Microsoft.AspNetCore.Mvc.HttpGet("validation")]
    public string Validation() => throw new CoflnetException("probe_invalid", "probe message");
}
