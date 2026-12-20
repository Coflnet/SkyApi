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
    private static readonly GoogleUser AuthenticatedUser = new() { Id = 42 };

    [TestCase("logged_in", 3)]
    [TestCase("starter_premium", 10)]
    [TestCase("premium", null)]
    [TestCase("premium_plus", null)]
    public async Task CreateSendsAccountLimitToTheBroker(string accountTier, int? limit)
    {
        var request = new PublicSubscription();
        var broker = new Mock<ISubscriptionsApi>(MockBehavior.Strict);
        var stored = new PublicSubscription(id: 1);
        broker.Setup(api => api.SubscriptionsPostAsync("42", limit, request, 0, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        var controller = Controller(broker.Object);

        var tier = Tier(accountTier);
        Assert.That(await controller.AddSubscription(request, tier.Object), Is.SameAs(stored));
        tier.Verify(s => s.GetTier(AuthenticatedUser), Times.Once);
    }

    [TestCase("logged_in", 3, "(starter) Premium")]
    [TestCase("starter_premium", 10, "Premium")]
    public void CreatePreservesThePublicSubscriptionLimitError(string accountTier, int limit, string upgrade)
    {
        var request = new PublicSubscription();
        var broker = new Mock<ISubscriptionsApi>(MockBehavior.Strict);
        broker.Setup(api => api.SubscriptionsPostAsync("42", limit, request, 0, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ApiException(StatusCodes.Status409Conflict, "Conflict"));
        var controller = Controller(broker.Object);

        var error = Assert.ThrowsAsync<CoflnetException>(() => controller.AddSubscription(request, Tier(accountTier).Object));
        Assert.That(error.Slug, Is.EqualTo("subscription_limit_reached"));
        Assert.That(error.Message, Does.Contain($"limit of {limit}").And.Contain($"upgrade to {upgrade}"));
    }

    private static NotificationController Controller(ISubscriptionsApi broker)
    {
        var tokenService = new Mock<GoogletokenService>(null, NullLogger<GoogletokenService>.Instance, null);
        tokenService.Setup(t => t.GetUserWithToken("buyer", false)).ReturnsAsync(AuthenticatedUser);
        var context = new DefaultHttpContext();
        context.Request.Headers["GoogleToken"] = "buyer";
        return new NotificationController(NullLogger<NotificationController>.Instance, tokenService.Object, broker, null, null, null)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
    }

    private static Mock<PremiumTierService> Tier(string accountTier)
    {
        var tier = new Mock<PremiumTierService>(MockBehavior.Strict, null, null);
        tier.Setup(s => s.GetTier(AuthenticatedUser)).ReturnsAsync(accountTier);
        return tier;
    }
}
