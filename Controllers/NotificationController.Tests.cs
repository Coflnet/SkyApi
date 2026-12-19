using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.EventBroker.Client.Api;
using Coflnet.Sky.EventBroker.Client.Client;
using Coflnet.Sky.EventBroker.Client.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

public class NotificationControllerTests
{
    [TestCase(false, false, 3)]
    [TestCase(true, false, 10)]
    [TestCase(true, true, null)]
    public async Task CreateSendsAccountLimitToTheBroker(bool starter, bool premium, int? limit)
    {
        var request = new PublicSubscription();
        var broker = new Mock<ISubscriptionsApi>(MockBehavior.Strict);
        var stored = new PublicSubscription(id: 1);
        broker.Setup(api => api.SubscriptionsPostAsync("42", limit, request, 0, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var controller = Controller(broker.Object);

        Assert.That(await controller.AddSubscription(request, Tier(controller, starter, premium)), Is.SameAs(stored));
    }

    [TestCase(false, 3, "(starter) Premium")]
    [TestCase(true, 10, "Premium")]
    public void CreatePreservesThePublicSubscriptionLimitError(bool starter, int limit, string upgrade)
    {
        var request = new PublicSubscription();
        var broker = new Mock<ISubscriptionsApi>(MockBehavior.Strict);
        broker.Setup(api => api.SubscriptionsPostAsync("42", limit, request, 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(StatusCodes.Status409Conflict, "Conflict"));
        var controller = Controller(broker.Object);

        var error = Assert.ThrowsAsync<CoflnetException>(() => controller.AddSubscription(request, Tier(controller, starter, false)));
        Assert.That(error.Slug, Is.EqualTo("subscription_limit_reached"));
        Assert.That(error.Message, Does.Contain($"limit of {limit}").And.Contain($"upgrade to {upgrade}"));
    }

    private static NotificationController Controller(ISubscriptionsApi broker)
    {
        var tokenService = new Mock<GoogletokenService>(null, NullLogger<GoogletokenService>.Instance, null);
        tokenService.Setup(t => t.GetUserWithToken("buyer", false)).ReturnsAsync(new GoogleUser { Id = 42 });
        var context = new DefaultHttpContext();
        context.Request.Headers["GoogleToken"] = "buyer";
        return new NotificationController(NullLogger<NotificationController>.Instance, tokenService.Object, broker, null, null, null)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static PremiumTierService Tier(NotificationController controller, bool starter, bool premium)
    {
        var tier = new Mock<PremiumTierService>(null, null);
        tier.Setup(s => s.HasStarterPremium(controller)).ReturnsAsync(starter);
        tier.Setup(s => s.HasPremium(controller)).ReturnsAsync(premium);
        return tier.Object;
    }
}
