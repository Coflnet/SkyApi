using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class PremiumPaymentAttemptsTests
{
    private const string ListPath = "/TopUp/attempts/u/{userId}";
    private const string OnePath = ListPath + "/{reference}";
    private Mock<IAsynchronousClient> client;
    private RequestOptions lastOptions;

    [SetUp]
    public void SetUp()
    {
        client = new Mock<IAsynchronousClient>(MockBehavior.Strict);
        lastOptions = null;
    }

    private void ConfigureServices(IServiceCollection services)
    {
        services.AddControllers().AddApplicationPart(typeof(PremiumController).Assembly)
            .AddNewtonsoftJson().AddControllersAsServices();
        var api = new TopUpApi(Mock.Of<ISynchronousClient>(), client.Object, new Configuration());
        services.AddTransient(_ => new PremiumController(null, api, null, null, null, null, null, null, null));
        services.AddSingleton(new PremiumTierService(null, null));
        services.AddAuthentication("CustomScheme")
            .AddScheme<CustomAuthenticationSchemeOptions, CustomAuthenticationHandler>("CustomScheme", _ => { });
        services.AddAuthorization();
    }

    private async Task<HttpResponseMessage> Get(string suffix, string userId = "42")
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        ConfigureServices(builder.Services);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.Use((context, next) =>
        {
            if (userId != null)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId)], "test"));
            return next(context);
        });
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        using var http = app.GetTestClient();
        return await http.GetAsync("/api/premium/payments" + suffix);
    }

    private void Reply<T>(string path, T body, HttpStatusCode status = HttpStatusCode.OK, string error = null)
        => client.Setup(c => c.GetAsync<T>(path, It.IsAny<RequestOptions>(), It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<string, RequestOptions, IReadableConfiguration, CancellationToken>((_, o, _, _) => lastOptions = o)
            .ReturnsAsync(new ApiResponse<T>(status, body, error));

    [TestCase(PaymentAttemptState.Failed, "Failed")]
    [TestCase(PaymentAttemptState.Refunded, "Refunded")]
    public async Task DetailUsesOnlyTheSignedInUserAndReturnsBuyerFacingStatus(PaymentAttemptState state, string wireState)
    {
        Reply(OnePath, new PaymentAttemptStatus(reference: "ORDER-1", kind: PaymentAttemptKind.TopUp,
            state: state, reason: PaymentFailureReason.Declined));

        using var response = await Get("/ORDER-1?userId=99");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.CacheControl.NoStore, Is.True);
        Assert.That(lastOptions.PathParameters["userId"], Is.EqualTo("42"));
        Assert.That(lastOptions.PathParameters["reference"], Is.EqualTo("ORDER-1"));
        var body = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.Value<string>("reference"), Is.EqualTo("ORDER-1"));
        Assert.That(body.Value<string>("kind"), Is.EqualTo("TopUp"));
        Assert.That(body.Value<string>("state"), Is.EqualTo(wireState));
        Assert.That(body.Value<string>("reason"), Is.EqualTo("Declined"));
    }

    [Test]
    public async Task AnotherUsersReferenceStaysNotFound()
    {
        Reply<PaymentAttemptStatus>(OnePath, null, HttpStatusCode.NotFound);

        using var response = await Get("/ORDER-1?userId=42", userId: "99");

        Assert.That(lastOptions.PathParameters["userId"], Is.EqualTo("99"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task DetailAcceptsLemonSqueezyFallbackWithAnOffset()
    {
        const string reference = "134684@2026-12-05T12:23:00.0000000+01:00";
        Reply(OnePath, new PaymentAttemptStatus(reference: reference));

        using var response = await Get("/" + System.Uri.EscapeDataString(reference));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(lastOptions.PathParameters["reference"], Is.EqualTo(reference));
    }

    private static readonly string[] InvalidReferences =
        ["abc", "has%20space", "..%2F..%2Fx", "a%2Fb%2Fc%2Fd%2Fe", "ORDER-1%0A", new string('a', 129)];

    [TestCaseSource(nameof(InvalidReferences))]
    public async Task InvalidReferenceIsBadRequestWithoutCallingPayments(string reference)
    {
        using var response = await Get("/" + reference);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        client.VerifyNoOtherCalls();
    }

    [TestCase("?userId=42", null)]
    [TestCase("/ORDER-1?userId=42", null)]
    [TestCase("/abc", null)]
    [TestCase("/ORDER-1?userId=42", "invalid")]
    public async Task WithoutAValidIdentityPaymentsIsNeverCalled(string suffix, string userId)
    {
        using var response = await Get(suffix, userId);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        client.VerifyNoOtherCalls();
    }

    [TestCase("", "10")]
    [TestCase("&limit=5", "5")]
    [TestCase("&limit=0", "1")]
    [TestCase("&limit=-3", "1")]
    [TestCase("&limit=100", "20")]
    [TestCase("&limit=20", "20")]
    public async Task ListUsesTheSignedInUserAndBoundsTheLimit(string query, string forwarded)
    {
        Reply(ListPath, new List<PaymentAttemptStatus> { new(reference: "ORDER-1") });

        using var response = await Get("?userId=99" + query);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Headers.CacheControl.NoStore, Is.True);
        Assert.That(lastOptions.PathParameters["userId"], Is.EqualTo("42"));
        Assert.That(lastOptions.QueryParameters["limit"], Is.EqualTo(new[] { forwarded }));
        var body = JArray.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body[0].Value<string>("reference"), Is.EqualTo("ORDER-1"));
    }

    [Test]
    public void PaymentErrorsUseTheExistingErrorHandler()
    {
        Reply<PaymentAttemptStatus>(OnePath, null, HttpStatusCode.BadRequest, """{"message":"Try again"}""");

        var error = Assert.ThrowsAsync<CoflnetException>(() => Get("/ORDER-1"));

        Assert.That(error.Message, Is.EqualTo("Try again"));
    }

    [Test]
    public void MissingListRouteIsAnUpstreamFailure()
    {
        Reply<List<PaymentAttemptStatus>>(ListPath, null, HttpStatusCode.NotFound, """{"message":"Not Found"}""");

        var error = Assert.ThrowsAsync<ApiException>(() => Get(""));

        Assert.That(error.ErrorCode, Is.EqualTo(404));
    }

    [Test]
    public void UnexpectedFailuresAreNotReportedAsMissingAttempts()
    {
        Reply<PaymentAttemptStatus>(OnePath, null, HttpStatusCode.ServiceUnavailable);

        var error = Assert.ThrowsAsync<ApiException>(() => Get("/ORDER-1"));

        Assert.That(error.ErrorCode, Is.EqualTo(503));
    }
}
#pragma warning restore CS1591
