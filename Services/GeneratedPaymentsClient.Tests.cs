using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class GeneratedPaymentsClientTests
{
    private WebApplication app;
    private UserApi users;
    private ITierSlotsApi slots;
    private ISubscriptionApi subscriptions;
    private string response, legacyResponse, path, body, query, method;
    private int calls;
    private HttpStatusCode status;

    [SetUp]
    public async Task Setup()
    {
        response = "";
        legacyResponse = null;
        calls = 0;
        status = HttpStatusCode.OK;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        app = builder.Build();
        app.Run(async context =>
        {
            calls++;
            path = context.Request.Path;
            method = context.Request.Method;
            query = context.Request.QueryString.Value;
            body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            context.Response.StatusCode = (int)status;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(path.EndsWith("/owns/entries", StringComparison.Ordinal) ? legacyResponse ?? response : response);
        });
        await app.StartAsync();
        var config = new Configuration { BasePath = app.Urls.Single(), Timeout = TimeSpan.FromSeconds(10) };
        users = new UserApi(config);
        slots = new TierSlotsApi(config);
        subscriptions = new SubscriptionApi(config);
    }

    [TearDown]
    public async Task Teardown() => await app.DisposeAsync();

    [TestCase("pre_api", 2099, AccountTier.SUPER_PREMIUM)]
    [TestCase("premium_plus", 2099, AccountTier.PREMIUM_PLUS)]
    [TestCase("premium", 2099, AccountTier.PREMIUM)]
    [TestCase("test-premium", 2099, AccountTier.PREMIUM)]
    [TestCase("pre_api", 2020, AccountTier.NONE)]
    [TestCase("premium", 2020, AccountTier.NONE)]
    [TestCase("starter_premium", 2099, AccountTier.NONE)]
    public async Task AdvisorChecksActiveAccessForTheVerifiedAccount(string product, int year, AccountTier expected)
    {
        const string uuid = "123456781234123412341234567890ab";
        response = new JObject { [product] = $"{year}-01-01T00:00:00Z" }.ToString();
        // Premium+ is the highest split, so it never has to look up legacy licenses.
        var settings = expected >= AccountTier.PREMIUM_PLUS
            ? new SettingsService(new ConfigurationBuilder().Build(), Mock.Of<ILogger<SettingsService>>(), Mock.Of<ISettingsApi>(MockBehavior.Strict))
            : null;
        var tier = new PremiumTierService(null, users, settings);
        Assert.That(await tier.GetAdvisorTier(new Core.GoogleUser { Id = 42 }, uuid), Is.EqualTo(expected));
        Assert.That(path, Is.EqualTo("/User/42/owns/until"));
        Assert.That(query, Does.Contain("minecraftUuid=" + uuid));
        Assert.That(JArray.Parse(body).ToObject<string[]>(), Is.EquivalentTo(new[] { "premium", "test-premium", "premium_plus", "pre_api" }));
    }

    [TestCase("premium_plus", 2099, null, true, AccountTier.PREMIUM_PLUS)]
    [TestCase("pre_api", 2099, null, true, AccountTier.SUPER_PREMIUM)]
    [TestCase("premium_plus", 2020, null, true, AccountTier.NONE)]
    [TestCase("premium", 2099, null, true, AccountTier.PREMIUM)]
    [TestCase("premium_plus", 2099, 17L, true, AccountTier.NONE)]
    [TestCase("premium_plus", 2099, null, false, AccountTier.NONE)]
    [TestCase("premium_plus", 2099, null, true, AccountTier.PREMIUM_PLUS, "premium")]
    [TestCase("premium_plus", 2099, null, false, AccountTier.PREMIUM, "premium")]
    public async Task AdvisorChecksVirtualOwnershipOnlyForTheVerifiedAssignment(string product, int year, long? slotId,
        bool matchingAssignment, AccountTier expected, string ownProduct = null)
    {
        const string uuid = "123456781234123412341234567890ab";
        var assignedUuid = matchingAssignment ? uuid : "923456781234123412341234567890ab";
        var cachedYear = expected > AccountTier.NONE ? 2020 : 2099;
        var settingsApi = new Mock<ISettingsApi>(MockBehavior.Strict);
        settingsApi.Setup(s => s.GetSettingWithHttpInfoAsync("42", "licenses", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, $$"""
                {"Licenses":[{"VirtualId":2,"UseOnAccount":"aaaa56781234123412341234567890ab"},
                {"VirtualId":7,"UseOnAccount":"{{assignedUuid}}","Expires":"{{cachedYear}}-01-01T00:00:00Z","Tier":4}]}
                """));
        var settings = new SettingsService(new ConfigurationBuilder().Build(), Mock.Of<ILogger<SettingsService>>(), settingsApi.Object);
        var tier = new PremiumTierService(null, users, settings);
        response = ownProduct == null ? "{}" : new JObject { [ownProduct] = "2099-01-01T00:00:00Z" }.ToString();
        legacyResponse = $$"""
            [{"productSlug":"{{product}}","expiresAt":"{{year}}-01-01T00:00:00Z","ownerId":"42#7","slotId":{{slotId?.ToString() ?? "null"}}}]
            """;

        Assert.That(await tier.GetAdvisorTier(new Core.GoogleUser { Id = 42 }, uuid), Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(matchingAssignment ? 2 : 1));
        Assert.That(path, Is.EqualTo(matchingAssignment ? "/User/42%237/owns/entries" : "/User/42/owns/until"));
        Assert.That(JArray.Parse(body).ToObject<string[]>(), Is.EquivalentTo(new[] { "premium", "test-premium", "premium_plus", "pre_api" }));
    }

    [TestCase("premium", AccountTier.PREMIUM)]
    [TestCase(null, null)]
    public async Task AdvisorKeepsConfirmedPremiumWhenTheLicenseLookupFails(string ownProduct, AccountTier? expected)
    {
        const string uuid = "123456781234123412341234567890ab";
        var settingsApi = new Mock<ISettingsApi>();
        settingsApi.Setup(s => s.GetSettingWithHttpInfoAsync("42", "licenses", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK,
                $$"""{"Licenses":[{"VirtualId":7,"UseOnAccount":"{{uuid}}"}]}"""));
        var tier = new PremiumTierService(null, users,
            new SettingsService(new ConfigurationBuilder().Build(), Mock.Of<ILogger<SettingsService>>(), settingsApi.Object));
        response = ownProduct == null ? "{}" : new JObject { [ownProduct] = "2099-01-01T00:00:00Z" }.ToString();
        legacyResponse = "not json";

        Task<AccountTier> Check() => tier.GetAdvisorTier(new Core.GoogleUser { Id = 42 }, uuid);
        if (expected == null)
            Assert.That(Check, Throws.Exception); // unknown access must not read as "no Premium"
        else
            Assert.That(await Check(), Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task CombinedOwnershipRoundTripPreservesProvenanceInOneRequest()
    {
        response = """
            {"premium_plus":{"productSlug":"premium_plus","expiresAt":"2099-01-01T00:00:00Z",
            "ownerId":"payer","slotId":42,"canManage":false}}
            """;
        var access = await users.UserUserIdOwnsDetailsPostAsync("friend", requestBody: ["premium_plus", "premium"]);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(path, Is.EqualTo("/User/friend/owns/details"));
        Assert.That(access["premium_plus"].CanManage, Is.False);
        Assert.That(access["premium_plus"].OwnerId, Is.EqualTo("payer"));
        Assert.That(access["premium_plus"].SlotId, Is.EqualTo(42));
    }

    [Test]
    public async Task ExtensionSendsSlotIdsWithExistingDeclarationToPurchasersCheckout()
    {
        await users.UserUserIdServicePurchaseDeclaredProductSlugPostAsync("payer", "premium_plus-slots-3",
            new ServicePurchaseRequest(reference: "unique-purchase", requestId: "declaration-id", slotIds: [1, 2, 3],
                locale: "en", declarationVersion: "1",
                immediatePerformanceRequested: true, withdrawalConsequenceAcknowledged: true));
        var json = JObject.Parse(body);
        Assert.That(path, Is.EqualTo("/User/payer/service/purchase-declared/premium_plus-slots-3"));
        Assert.That(json["slotIds"].ToObject<long[]>(), Is.EqualTo(new long[] { 1, 2, 3 }));
        Assert.That(json["requestId"].Value<string>(), Is.EqualTo("declaration-id"));
        Assert.That(json["immediatePerformanceRequested"].Value<bool>(), Is.True);
    }

    [Test]
    public async Task EntriesSendMinecraftScopeAndTierListInOneRequest()
    {
        response = "[]";
        await users.UserUserIdOwnsEntriesPostAsync("friend", "123456781234123412341234567890ab", ["premium_plus"]);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(path, Is.EqualTo("/User/friend/owns/entries"));
        Assert.That(query, Does.Contain("minecraftUuid=123456781234123412341234567890ab"));
        Assert.That(JArray.Parse(body).ToObject<string[]>(), Is.EqualTo(new[] { "premium_plus" }));
    }

    [Test]
    public async Task ReleasePreservesOptimisticConcurrencyVersion()
    {
        await slots.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync("payer", 42, new TierSlotAssignment(varVersion: 7));
        var json = JObject.Parse(body);
        Assert.That(path, Is.EqualTo("/api/tier-slots/owner/payer/42/assignment"));
        Assert.That(json["version"].Value<long>(), Is.EqualTo(7));
        Assert.That(json.Value<string>("userId"), Is.Null);
        Assert.That(json.Value<string>("minecraftUuid"), Is.Null);
    }

    [Test]
    public void UnavailablePaymentsCannotBecomeAnAccessGrant()
    {
        response = "unavailable";
        status = HttpStatusCode.ServiceUnavailable;
        var error = Assert.ThrowsAsync<ApiException>(() => users.UserUserIdOwnsDetailsPostAsync("friend", requestBody: ["premium_plus"]));
        Assert.That(error.ErrorCode, Is.EqualTo(503));
    }

    [Test]
    public async Task OwnedSlotsPreserveSubscriptionIdentityAndLargeIds()
    {
        response = """
            [{"id":9007199254740993,"tier":"premium","expires":"2099-01-01T00:00:00Z",
              "assignedUserId":"friend","version":7,"subscriptionId":"single-subscription"},
             {"id":9007199254740994,"tier":"premium_plus","version":2}]
            """;
        var result = await slots.ApiTierSlotsOwnerOwnerIdGetWithHttpInfoAsync("owner&x");
        var owned = TierSlotsController.ParseOwnedSlots(result.RawContent);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(path, Is.EqualTo("/api/tier-slots/owner/owner&x"));
        Assert.That(owned[0].Id, Is.EqualTo("9007199254740993"));
        Assert.That(owned[0].Version, Is.EqualTo(7));
        Assert.That(owned[0].Assigned, Is.True);
        Assert.That(owned[0].AssignedUserId, Is.Null);
        Assert.That(owned[1].Assigned, Is.False);
        Assert.That(owned[0].SubscriptionId, Is.EqualTo("single-subscription"));
        Assert.That(owned[1].SubscriptionId, Is.Null);
    }

    [Test]
    public async Task CancellationTargetsOnlyTheRequestedSubscriptionAndOwner()
    {
        await subscriptions.ApiSubscriptionCancelSubscriptionIdDeleteAsync("single-subscription", "owner&x");
        Assert.That(method, Is.EqualTo("DELETE"));
        Assert.That(path, Is.EqualTo("/api/Subscription/cancel/single-subscription"));
        Assert.That(query, Is.EqualTo("?userId=owner%26x"));
    }

    [Test]
    public async Task SubscriptionPlansPreserveOwnerAndTypedPlanDetails()
    {
        response = """
            [{"productSlug":"l_prem_plus-slots-4","title":"Premium+ bundle","price":99.69,
              "currencyCode":"EUR","ownershipSeconds":2419200,"slotCount":4,"isUpgrade":true}]
            """;
        var available = await PremiumController.ForwardSubscriptionResponse(
            subscriptions.ApiSubscriptionSubscriptionIdPlansGetAsync("42", userId: "owner&x"));
        Assert.That(method, Is.EqualTo("GET"));
        Assert.That(path, Is.EqualTo("/api/Subscription/42/plans"));
        Assert.That(query, Is.EqualTo("?userId=owner%26x"));
        var plan = available.Value.Single();
        Assert.That(plan.ProductSlug, Is.EqualTo("l_prem_plus-slots-4"));
        Assert.That(plan.SlotCount, Is.EqualTo(4));
        Assert.That(plan.Price, Is.EqualTo(99.69));
        Assert.That(plan.CurrencyCode, Is.EqualTo("EUR"));
        Assert.That(plan.OwnershipSeconds, Is.EqualTo(2419200));
        Assert.That(plan.IsUpgrade, Is.True);
    }

    [TestCase("completed")]
    [TestCase("pending")]
    [TestCase("redirect")]
    public async Task SubscriptionChangePreservesOwnerTargetAndProviderResult(string expectedStatus)
    {
        const string redirectUrl = "https://app.lemonsqueezy.com/my-orders/provider-test";
        response = new JObject { ["status"] = expectedStatus, ["redirectUrl"] = redirectUrl }.ToString();
        var changed = await PremiumController.ForwardSubscriptionResponse(
            subscriptions.ApiSubscriptionSubscriptionIdSwitchPutAsync("42", userId: "owner&x", targetProductSlug: "l_prem_plus-slots-4"));
        Assert.That(method, Is.EqualTo("PUT"));
        Assert.That(path, Is.EqualTo("/api/Subscription/42/switch"));
        Assert.That(query, Is.EqualTo("?userId=owner%26x&targetProductSlug=l_prem_plus-slots-4"));
        var json = JObject.FromObject(changed.Value);
        Assert.That(json.Value<string>("status"), Is.EqualTo(expectedStatus));
        Assert.That(json.Value<string>("redirectUrl"), Is.EqualTo(redirectUrl));
    }

    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.Conflict)]
    public async Task SubscriptionValidationErrorsPreserveUpstreamStatusAndBody(HttpStatusCode upstreamStatus)
    {
        status = upstreamStatus;
        response = """{"message":"The subscription could not be updated."}""";
        var changed = await PremiumController.ForwardSubscriptionResponse(
            subscriptions.ApiSubscriptionSubscriptionIdSwitchPutAsync("42", userId: "owner", targetProductSlug: "l_prem_plus-slots-4"));
        var error = (ContentResult)changed.Result;
        Assert.That(error.StatusCode, Is.EqualTo((int)upstreamStatus));
        Assert.That(error.ContentType, Is.EqualTo("application/json"));
        Assert.That(error.Content, Is.EqualTo(response));
    }

    [Test]
    public async Task SubscriptionFailurePreservesStatusWithLocalTrace()
    {
        status = HttpStatusCode.ServiceUnavailable;
        response = """{"message":"internal-service unavailable","trace":"internal-host.trace"}""";
        var exception = Assert.ThrowsAsync<ApiException>(() => PremiumController.ForwardSubscriptionResponse(
            subscriptions.ApiSubscriptionSubscriptionIdSwitchPutAsync("42", userId: "owner", targetProductSlug: "l_prem_plus-slots-4")));
        using var request = new System.Diagnostics.Activity("request").Start();
        using var source = new System.Diagnostics.ActivitySource("subscription-test");
        var handler = new Helper.PublicErrorHandler(source, Mock.Of<ILogger<Helper.PublicErrorHandler>>());
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await handler.TryHandleAsync(context, exception, default);
        Assert.That(context.Response.StatusCode, Is.EqualTo(503));
        context.Response.Body.Position = 0;
        var json = await new StreamReader(context.Response.Body).ReadToEndAsync();
        Assert.That(json, Does.Not.Contain("internal-service").And.Not.Contain("internal-host"));
        Assert.That(JObject.Parse(json).Value<string>("trace"), Is.EqualTo(request.TraceId.ToString()));
    }
}
