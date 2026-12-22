using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using IndexerAcceptance = Coflnet.Sky.Indexer.Client.Model.TermsAcceptance;
using IndexerUserApi = Coflnet.Sky.Indexer.Client.Api.IUserApi;
using static Coflnet.Sky.Api.Services.LegalManifestServiceTests;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
[NonParallelizable]
public class LegalAgreementRaceTests
{
    private const int UserId = 7;
    private const string RequestId = "08a595f8-0fe4-48f1-8a37-e596cae89287";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T00:00:00Z");
    private LoopDriver driver;
    private LegalManifestService service;
    private LegalManifestSnapshot original;
    private GoogletokenService tokens;

    [SetUp]
    public async Task SetUp()
    {
        driver = new LoopDriver();
        var handler = new ManifestHandler(new Fixture("v1", Now.AddDays(-2)));
        service = CreateService(handler, () => Now, driver.Delay, lookupAcceptance: RotateDuringAcceptanceLookup);
        await service.StartAsync(CancellationToken.None);
        await driver.Settled();
        original = service.Current;
        Assert.That(original, Is.Not.Null);

        var tokenService = new Mock<GoogletokenService>(null, NullLogger<GoogletokenService>.Instance, null);
        tokenService.Setup(t => t.GetUserWithToken("buyer", It.IsAny<bool>()))
            .ReturnsAsync(new GoogleUser { Id = UserId });
        tokens = tokenService.Object;
        handler.Fixture = new Fixture("v2", Now.AddDays(-1), declarationVersion: "premium-v2");
    }

    [TearDown]
    public async Task TearDown()
    {
        await service.StopAsync(CancellationToken.None);
        service.Dispose();
        driver.Dispose();
    }

    private async Task<AgreementAcceptanceRecord> RotateDuringAcceptanceLookup(int userId, string id, string hash)
    {
        Assert.That((userId, id, hash), Is.EqualTo((UserId, original.Agreement.Id, original.Agreement.Hash)));
        await driver.Tick();
        return new AgreementAcceptanceRecord(userId, id, new TermsAcceptance(
            original.Agreement.Version, hash, Now.UtcDateTime, "web-premium-en"));
    }

    [Test]
    public async Task DeclaredPurchaseStampsTheAgreementCheckedBeforeRefresh()
    {
        var payments = PaymentsReturning<object>(null);
        var userApi = new UserApi(Mock.Of<ISynchronousClient>(), payments.Object, new Configuration());

        var result = await Premium(userApi: userApi, enforce: false).PurchaseService(new PurchaseArgs
        {
            slug = "premium",
            reference = "declared-purchase",
            declarationRequestId = RequestId,
            declarationVersion = original.PremiumEarlyStart.Version,
            legalLocale = "en",
            immediatePerformanceRequested = true,
            withdrawalConsequenceAcknowledged = true
        });

        Assert.That(result, Is.TypeOf<OkResult>());
        var request = (ServicePurchaseRequest)PostedBody(payments);
        AssertStamp(request.AgreementId, request.AgreementHash, request.WithdrawalVersion, request.WithdrawalSha256,
            (request.DeclarationVersion, request.DeclarationText, request.DeclarationSha256));
    }

    [Test]
    public void DeclaredPurchaseRejectsStaleDeclarationWithTheReloadSlug()
    {
        var error = Assert.ThrowsAsync<CoflnetException>(() => Premium().PurchaseService(new PurchaseArgs
        {
            slug = "premium",
            declarationRequestId = RequestId,
            declarationVersion = "stale",
            legalLocale = "en",
            immediatePerformanceRequested = true,
            withdrawalConsequenceAcknowledged = true
        }));

        Assert.That(error.Slug, Is.EqualTo("invalid_service_performance_declaration"));
        Assert.That(error.Message, Is.EqualTo("The Premium declaration changed. Review it and try again."));
    }

    [Test]
    public void SubscribeRejectsStaleDeclarationWithTheReloadSlug()
    {
        var declaration = Declaration();
        declaration.declarationVersion = "stale";

        var error = Assert.ThrowsAsync<CoflnetException>(() =>
            Premium().PurchaseServiceSubscription("premium", provider: "stripe", declaration: declaration));

        Assert.That(error.Slug, Is.EqualTo("invalid_service_performance_declaration"));
        Assert.That(error.Message, Is.EqualTo("The Premium declaration changed. Review it and try again."));
    }

    [Test]
    public async Task SubscribeStampsTheAgreementCheckedBeforeRefresh()
    {
        var payments = PaymentsReturning(new TopUpIdResponse(id: "checkout"));
        var topUpApi = new TopUpApi(Mock.Of<ISynchronousClient>(), payments.Object, new Configuration());

        await Premium(topUpApi: topUpApi).PurchaseServiceSubscription("premium", provider: "stripe", declaration: Declaration());

        AssertDeclaration(((TopUpOptions)PostedBody(payments)).ServicePerformanceDeclaration);
    }

    [Test]
    public async Task ExtensionStampsTheAgreementCheckedBeforeRefresh()
    {
        var payments = new Mock<ISubscriptionApi>(MockBehavior.Strict);
        payments.Setup(api => api.ApiSubscriptionUUserIdSubscriptionIdExtendPostAsync(
                "7", "sub", It.IsAny<SubscriptionExtensionRequest>(), 0, default))
            .ReturnsAsync(new SubscriptionExtensionResult(true, null, Now.UtcDateTime, Now.UtcDateTime));

        await Premium(subscriptionApi: payments.Object).ExtendSubscription("sub", Declaration());

        AssertDeclaration(((SubscriptionExtensionRequest)payments.Invocations.Single().Arguments[2]).Declaration);
    }

    [Test]
    public async Task TermSwitchStampsTheAgreementCheckedBeforeRefresh()
    {
        var payments = new Mock<ISubscriptionApi>(MockBehavior.Strict);
        payments.Setup(api => api.ApiSubscriptionUUserIdSubscriptionIdTermPostAsync(
                "7", "sub", It.IsAny<SubscriptionTermSwitchRequest>(), 0, default))
            .ReturnsAsync(new SubscriptionTermSwitchResult(switched: true, status: "completed", weeks: 52));

        await Premium(subscriptionApi: payments.Object).SwitchSubscriptionTerm("sub", new SubscriptionTermSwitchArgs
        {
            Weeks = 52,
            ExpectedChargedNow = 12.5m,
            Declaration = Declaration()
        });

        AssertDeclaration(((SubscriptionTermSwitchRequest)payments.Invocations.Single().Arguments[2]).Declaration);
    }

    [Test]
    public async Task TermsStatusDescribesTheAgreementCheckedBeforeRefresh()
    {
        var response = await User().GetTermsStatus();

        var status = AssertAcceptedTerms(response);
        Assert.That(status.AcceptedAtUtc, Is.EqualTo(Now.UtcDateTime));
    }

    [Test]
    public async Task AcceptTermsRecordsAndDescribesTheAgreementCheckedBeforeRefresh()
    {
        var indexer = new Mock<IndexerUserApi>();

        var response = await User().AcceptTerms(new AcceptTermsRequest(original.Agreement.Hash), indexer.Object);

        var status = AssertAcceptedTerms(response);
        indexer.Verify(api => api.UserUserIdAgreementsAgreementPostAsync(UserId, original.Agreement.Id,
            It.Is<IndexerAcceptance>(p => p.Hash == original.Agreement.Hash
                && p.VarVersion == original.Agreement.Version && p.AcceptedAtUtc == status.AcceptedAtUtc), 0, default), Times.Once);
    }

    private TermsStatus AssertAcceptedTerms(ActionResult<TermsStatus> response)
    {
        Assert.That(service.Current.Agreement.Version, Is.EqualTo("v2"));
        Assert.That(response.Result, Is.TypeOf<OkObjectResult>());
        var status = (TermsStatus)((OkObjectResult)response.Result).Value;
        Assert.That((status.AgreementHash, status.PremiumPurchaseDeclaration.Version, status.Required, status.CanStartNewContract),
            Is.EqualTo((original.Agreement.Hash, original.PremiumEarlyStart.Version, false, true)));
        return status;
    }

    private PremiumController Premium(UserApi userApi = null, TopUpApi topUpApi = null,
        ISubscriptionApi subscriptionApi = null, bool enforce = true) =>
        new(null, topUpApi, userApi, tokens, null, null, subscriptionApi,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string>
            {
                ["LEGAL:ENFORCE_CURRENT_TERMS"] = enforce.ToString()
            }).Build(), service)
        { ControllerContext = RequestContext() };

    private UserController User() => new(tokens, null, null, service) { ControllerContext = RequestContext() };

    private static ControllerContext RequestContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "buyer";
        context.Request.Headers["CF-Connecting-IP"] = "192.0.2.1";
        return new ControllerContext { HttpContext = context };
    }

    private SubscriptionDeclarationArgs Declaration() => new()
    {
        declarationRequestId = RequestId,
        declarationVersion = original.PremiumEarlyStart.Version,
        legalLocale = "en",
        immediatePerformanceRequested = true,
        withdrawalConsequenceAcknowledged = true
    };

    private void AssertDeclaration(SubscriptionDeclaration declaration) =>
        AssertStamp(declaration.AgreementId, declaration.AgreementHash,
            declaration.WithdrawalVersion, declaration.WithdrawalSha256,
            (declaration.DeclarationVersion, declaration.DeclarationText, declaration.DeclarationSha256));

    private void AssertStamp(string id, string hash, string withdrawalVersion, string withdrawalHash,
        (string Version, string Text, string Sha256) declaration)
    {
        Assert.That(service.Current.Agreement.Version, Is.EqualTo("v2"));
        Assert.That(service.Current.PremiumEarlyStart.Version, Is.EqualTo("premium-v2"));
        var expected = original.PremiumEarlyStart;
        Assert.That(declaration, Is.EqualTo((expected.Version, expected.Locales["en"], expected.Sha256["en"])));
        Assert.That((id, hash, withdrawalVersion, withdrawalHash), Is.EqualTo((original.Agreement.Id,
            original.Agreement.Hash, original.Withdrawal.Version, original.Withdrawal.Sha256["en"])));
    }

    private static Mock<IAsynchronousClient> PaymentsReturning<T>(T response)
    {
        var payments = new Mock<IAsynchronousClient>(MockBehavior.Strict);
        payments.Setup(api => api.PostAsync<T>(It.IsAny<string>(), It.IsAny<RequestOptions>(),
                It.IsAny<IReadableConfiguration>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResponse<T>(HttpStatusCode.OK, response, ""));
        return payments;
    }

    private static object PostedBody(Mock<IAsynchronousClient> payments) =>
        ((RequestOptions)payments.Invocations.Single().Arguments[1]).Data;
}
