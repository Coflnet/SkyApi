using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Payments.Client.Model;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class PremiumPaypalStatusTests
{
    private const string Path = "/TopUp/paypal/{orderId}/status";
    private Mock<IAsynchronousClient> client;
    private RequestOptions? lastOptions;

    [SetUp]
    public void SetUp()
    {
        client = new Mock<IAsynchronousClient>();
        lastOptions = null;
    }

    private PremiumController Controller()
    {
        var api = new TopUpApi(new Mock<ISynchronousClient>().Object, client.Object, new Configuration());
        return new PremiumController(null, api, null, null, null, null, null, null, null);
    }

    private void Reply(ApiResponse<PayPalOrderStatus> response)
        => client.Setup(c => c.GetAsync<PayPalOrderStatus>(Path, It.IsAny<RequestOptions>(), It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<string, RequestOptions, IReadableConfiguration, CancellationToken>((_, o, _, _) => lastOptions = o)
            .ReturnsAsync(response);

    [Test]
    public async Task ReturnsTheRejectionForTheLoggedInUser()
    {
        var status = new PayPalOrderStatus(state: "REJECTED", reason: "country_not_supported", message: "msg", country: "PE");
        Reply(new ApiResponse<PayPalOrderStatus>(HttpStatusCode.OK, status));

        var result = await Controller().PaypalOrderStatusOf("42", "ORDER");

        var body = (PayPalOrderStatus)((OkObjectResult)result.Result!).Value!;
        Assert.That(body.Reason, Is.EqualTo("country_not_supported"));
        Assert.That(body.Country, Is.EqualTo("PE"));
        Assert.That(lastOptions!.PathParameters["orderId"], Is.EqualTo("ORDER"));
        Assert.That(lastOptions.QueryParameters["userId"], Is.EqualTo(new[] { "42" }));
    }

    [Test]
    public async Task PassesNotFoundThrough()
    {
        client.Setup(c => c.GetAsync<PayPalOrderStatus>(Path, It.IsAny<RequestOptions>(), It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(404, "not found"));

        var result = await Controller().PaypalOrderStatusOf("42", "ORDER");

        Assert.That(result.Result, Is.TypeOf<NotFoundResult>());
    }
}
