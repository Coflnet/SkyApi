using Coflnet.Sky.Api.Models;
using Coflnet.Payments.Client.Model;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
[NonParallelizable]
public class PremiumDeclarationCompatibilityTests
{
    [Test]
    public void MissingRequestIdKeepsLegacyPurchasePath()
    {
        var request = new PurchaseArgs();

        Assert.Multiple(() =>
        {
            Assert.That(
                PremiumController.UsesDeclaredPurchase(request),
                Is.False);
            Assert.That(request.immediatePerformanceRequested, Is.Null);
            Assert.That(
                request.withdrawalConsequenceAcknowledged,
                Is.Null);
        });
    }

    [Test]
    public void RequestIdSelectsDeclaredPurchasePath()
    {
        var request = new PurchaseArgs
        {
            declarationRequestId = "08a595f8-0fe4-48f1-8a37-e596cae89287"
        };

        Assert.That(
            PremiumController.UsesDeclaredPurchase(request),
            Is.True);
    }

    [Test]
    public void GeneratedDeclarationRequestAcceptsRequiredConstructorValues()
    {
        var request = new ServicePurchaseRequest(
            reference: "premium-request",
            locale: "en",
            requestId: "request-id");

        Assert.Multiple(() =>
        {
            Assert.That(request.Reference, Is.EqualTo("premium-request"));
            Assert.That(request.Locale, Is.EqualTo("en"));
            Assert.That(request.RequestId, Is.EqualTo("request-id"));
        });
    }

    [Test]
    public void TermsEnforcementIsOffByDefaultAndBlocksOnlyWhenEnabled()
    {
        var shadow = new ConfigurationBuilder().Build();
        var enforced = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["LEGAL:ENFORCE_CURRENT_TERMS"] = "true"
            })
            .Build();

        Assert.Multiple(() =>
        {
            Assert.That(PremiumController.RequiresAcceptance(shadow, declared: false), Is.False);
            Assert.That(PremiumController.RequiresAcceptance(shadow, declared: true), Is.True);
            Assert.That(PremiumController.RequiresAcceptance(enforced, declared: false), Is.True);
        });
    }
}
#pragma warning restore CS1591
