using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Coflnet.Payments.Client.Client;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;
using System.Linq;
using System.Threading.Tasks;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class PremiumControllerTests
{
    [TestCase("linkvertise", "linkvertise")]
    [TestCase("LinkVertise", "linkvertise")]
    [TestCase(" lootlabs ", "lootlabs")]
    public void AdProvider_IsExplicitlyAllowlisted(string provider, string expected)
    {
        Assert.That(
            PremiumController.TryNormalizeAdProvider(provider, out var normalized),
            Is.True);
        Assert.That(normalized, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("other")]
    public void AdProvider_RejectsUnsupportedValues(string provider)
    {
        Assert.That(
            PremiumController.TryNormalizeAdProvider(provider, out _),
            Is.False);
    }

    [TestCase("TRUE", true)]
    [TestCase(" true\n", true)]
    [TestCase("FALSE", false)]
    [TestCase("not true", false)]
    [TestCase("{\"completed\":true}", false)]
    [TestCase("{\"status\":true}", true)]
    [TestCase("{\"status\":false}", false)]
    [TestCase("{\"status\":\"Invalid token.\"}", false)]
    [TestCase("{\"status\":\"true\"}", false)]
    [TestCase("{\"status\":1}", false)]
    [TestCase("{\"status\":null}", false)]
    [TestCase("{\"status\":true", false)]
    [TestCase(null, false)]
    [TestCase("", false)]
    public void LinkvertiseResponse_RequiresExplicitSuccess(string response, bool expected)
    {
        Assert.That(
            PremiumController.IsSuccessfulLinkvertiseResponse(response),
            Is.EqualTo(expected));
    }

    [Test]
    public void LinkvertiseRedirect_UsesEncryptedVersionTwoPayload()
    {
        const string state = "0123456789abcdef0123456789abcdef";
        const string callback = "https://sky.coflnet.com/api/linkvertise?provider=linkvertise&state=" + state;

        var redirect = PremiumController.CreateLinkvertiseRedirect(callback, state);
        var payload = redirect[
            $"https://link-to.net/1216620/{state}/dynamic/?r=".Length..
            ^"&v=2".Length];

        Assert.Multiple(() =>
        {
            Assert.That(redirect, Does.StartWith(
                $"https://link-to.net/1216620/{state}/dynamic/?r="));
            Assert.That(redirect, Does.EndWith("&v=2"));
            Assert.That(Convert.FromBase64String(payload[..344]), Has.Length.EqualTo(256));
            Assert.That(payload[344..], Is.EqualTo(state));
            Assert.That(payload, Does.Not.Contain(callback));
        });
    }

    [Test]
    public void AdCompletionToken_Requires64Characters()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                PremiumController.IsValidAdCompletionToken(new string('a', 64)),
                Is.True);
            Assert.That(
                PremiumController.IsValidAdCompletionToken(new string('a', 63)),
                Is.False);
            Assert.That(
                PremiumController.IsValidAdCompletionToken(new string('a', 65)),
                Is.False);
        });
    }

    [Test]
    public void AdState_Requires32Characters()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PremiumController.IsValidAdState(new string('a', 32)), Is.True);
            Assert.That(PremiumController.IsValidAdState(new string('a', 31)), Is.False);
            Assert.That(PremiumController.IsValidAdState(new string('a', 33)), Is.False);
        });
    }

    [Test]
    public async Task LootlabsEncryptionRequest_UsesBearerAuthenticationWithoutLeakingToken()
    {
        const string apiToken = "secret-api-token";
        const string destination = "https://sky.coflnet.com/api/linkvertise?provider=lootlabs&state=test";
        using var request = PremiumController.CreateLootlabsEncryptionRequest(destination, apiToken);
        var body = await request.Content.ReadAsStringAsync();
        var bodyDestination = System.Text.Json.JsonDocument.Parse(body)
            .RootElement.GetProperty("destination_url").GetString();

        Assert.Multiple(() =>
        {
            Assert.That(request.Method.Method, Is.EqualTo("POST"));
            Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Bearer"));
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(apiToken));
            Assert.That(request.RequestUri?.ToString(), Does.Not.Contain(apiToken));
            Assert.That(bodyDestination, Is.EqualTo(destination));
            Assert.That(body, Does.Not.Contain(apiToken));
        });
    }

    [TestCase("compensation", "ad-hash", -49, true)]
    [TestCase("starter_premium-hour", "ad-hash", -49, true)]
    [TestCase("starter_premium-hour", "ap-hash", -49, true)]
    [TestCase("other", "ad-hash", -49, false)]
    [TestCase("starter_premium-hour", "other", -49, false)]
    [TestCase("starter_premium-hour", "ad-hash", -50, false)]
    public void RecentAdReward_CoversLegacyAndDirectGrants(
        string productId,
        string reference,
        int ageMinutes,
        bool expected)
    {
        var now = new DateTime(2026, 8, 15, 12, 0, 0, DateTimeKind.Utc);

        Assert.That(
            PremiumController.IsRecentAdReward(
                productId,
                reference,
                now.AddMinutes(ageMinutes),
                now),
            Is.EqualTo(expected));
    }

    [Test]
    public async Task RecentAdRewardIsFoundAmongTheNewestTransactions()
    {
        var now = new DateTime(2026, 12, 12, 16, 8, 11, DateTimeKind.Utc);
        var newest = new List<ExternalTransaction>
        {
            new() { ProductId = "starter_premium-hour", Reference = "ap-abc", TimeStamp = now.AddMinutes(-2) },
            new() { ProductId = "compensation", Reference = "ad-abc", TimeStamp = now.AddMinutes(-2) },
        };
        var transactionApi = new Mock<ITransactionApi>();
        transactionApi
            .Setup(a => a.TransactionUUserIdGetAsync("5", 0, It.IsAny<int?>(), It.IsAny<int>(), default))
            .ReturnsAsync(newest);

        var found = await PremiumController.HasRecentAdReward(transactionApi.Object, "5", now);

        Assert.That(found, Is.True);
    }

    [TestCase("linkvertise")]
    [TestCase("lootlabs")]
    public async Task UnconfirmedProviderCallbackNeverCredits(string provider)
    {
        var database = new Mock<IDatabase>(MockBehavior.Strict);
        var grantCalls = 0;

        var completed = await PremiumController.TryCompleteAdSession(
            false,
            database.Object,
            provider,
            new string('a', 32),
            new string('b', 64),
            _ =>
            {
                grantCalls++;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(grantCalls, Is.Zero);
        });
        database.VerifyNoOtherCalls();
    }

    [Test]
    public async Task LootlabsBrowserReturnWaitsForASlowPostbackGrant()
    {
        // Regression: the browser return only polled 5s, but the postback marks success after
        // granting the reward (2-8s of Payments calls), so legit users landed on reason=unconfirmed.
        var database = new Mock<IDatabase>();
        var resultKey = PremiumController.GetAdResultKey("lootlabs", new string('c', 32));
        var waited = System.TimeSpan.Zero;
        database
            .Setup(d => d.StringGetAsync(resultKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => waited >= System.TimeSpan.FromSeconds(8) ? "success" : RedisValue.Null);

        var confirmed = await PremiumController.WaitForAdResult(
            database.Object,
            resultKey,
            delay =>
            {
                waited += delay;
                return Task.CompletedTask;
            });

        Assert.That(confirmed, Is.EqualTo("success"));
    }

    [Test]
    public async Task LootlabsBrowserReturnStopsPollingOnCooldownResult()
    {
        var database = new Mock<IDatabase>();
        var resultKey = PremiumController.GetAdResultKey("lootlabs", new string('c', 32));
        database
            .Setup(d => d.StringGetAsync(resultKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync("cooldown");
        var delays = 0;

        var result = await PremiumController.WaitForAdResult(
            database.Object,
            resultKey,
            _ =>
            {
                delays++;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("cooldown"));
            Assert.That(delays, Is.Zero);
        });
    }

    [Test]
    public async Task LootlabsBrowserReturnStopsPollingWhenTheClientDisconnects()
    {
        var database = new Mock<IDatabase>();
        var resultKey = PremiumController.GetAdResultKey("lootlabs", new string('c', 32));
        database
            .Setup(d => d.StringGetAsync(resultKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisValue.Null);
        using var cts = new System.Threading.CancellationTokenSource();
        var delays = 0;

        var result = await PremiumController.WaitForAdResult(
            database.Object,
            resultKey,
            _ =>
            {
                delays++;
                cts.Cancel();
                return Task.FromCanceled(cts.Token);
            },
            cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.Null);
            Assert.That(delays, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task CooldownGrantRedirectsToTheCooldownFailPageOnLinkvertise()
    {
        var database = new Mock<IDatabase>();
        var stateKey = PremiumController.GetAdStateKey("linkvertise", new string('d', 32));
        var transaction = new Mock<ITransaction>();
        transaction.Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>())).ReturnsAsync(true);
        database.Setup(d => d.StringGetAsync(stateKey, It.IsAny<CommandFlags>())).ReturnsAsync("user1");
        database.Setup(d => d.CreateTransaction(It.IsAny<object>())).Returns(transaction.Object);
        var credited = true;

        var claimed = await PremiumController.TryCompleteAdSession(
            true,
            database.Object,
            "linkvertise",
            new string('d', 32),
            "hash",
            userId =>
            {
                credited = false; // GrantAdReward returned false: recent ad reward
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(claimed, Is.True);
            Assert.That(
                PremiumController.GetAdCallbackRedirectUrl(true, claimed, credited),
                Is.EqualTo("https://sky.coflnet.com/linkvertise/fail?reason=cooldown"));
            Assert.That(
                PremiumController.GetAdCallbackRedirectUrl(true, true, true),
                Is.EqualTo("https://sky.coflnet.com/linkvertise/success"));
        });
    }

    [Test]
    public async Task LootlabsBrowserReturnGivesUpAfterTheWaitTime()
    {
        var database = new Mock<IDatabase>();
        var resultKey = PremiumController.GetAdResultKey("lootlabs", new string('c', 32));
        database
            .Setup(d => d.StringGetAsync(resultKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisValue.Null);
        var waited = System.TimeSpan.Zero;

        var confirmed = await PremiumController.WaitForAdResult(
            database.Object,
            resultKey,
            delay =>
            {
                waited += delay;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(confirmed, Is.Null);
            Assert.That(waited, Is.EqualTo(PremiumController.AdResultWaitTime));
        });
    }

    [Test]
    public void LinkvertiseResponseIsLoggedOnOneShortLine()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PremiumController.TruncateForLog(null), Is.EqualTo(""));
            Assert.That(PremiumController.TruncateForLog("{\"status\":\nfalse}"), Is.EqualTo("{\"status\": false}"));
            Assert.That(PremiumController.TruncateForLog(new string('x', 300)), Has.Length.EqualTo(203));
        });
    }

    [Test]
    public async Task ForgedLootlabsPostbackNeverCredits()
    {
        var database = new Mock<IDatabase>(MockBehavior.Strict);
        var grantCalls = 0;

        var completed = await PremiumController.TryCompleteLootlabsPostback(
            new string('a', 32),
            new string('b', 32),
            database.Object,
            new string('c', 32),
            "provider-completion",
            (_, _) =>
            {
                grantCalls++;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.False);
            Assert.That(grantCalls, Is.Zero);
        });
        database.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ConfirmedLootlabsPostbackCreditsOnlySessionOwner()
    {
        const string sessionOwner = "session-owner";
        var state = new string('c', 32);
        var token = new string('a', 32);
        var database = new Mock<IDatabase>();
        var transaction = new Mock<ITransaction>();
        database
            .Setup(d => d.StringGetAsync(
                PremiumController.GetAdStateKey("lootlabs", state),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync(sessionOwner);
        database
            .Setup(d => d.CreateTransaction(It.IsAny<object>()))
            .Returns(transaction.Object);
        transaction
            .Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        string creditedUser = null;
        string completionHash = null;

        var completed = await PremiumController.TryCompleteLootlabsPostback(
            token,
            token,
            database.Object,
            state,
            "provider-completion",
            (userId, hash) =>
            {
                creditedUser = userId;
                completionHash = hash;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.True);
            Assert.That(creditedUser, Is.EqualTo(sessionOwner));
            Assert.That(completionHash, Has.Length.EqualTo(64));
        });
    }

    [Test]
    public async Task ReplayedLootlabsPostbackCannotCreditTwice()
    {
        var state = new string('c', 32);
        var token = new string('a', 32);
        var database = new Mock<IDatabase>();
        var transaction = new Mock<ITransaction>();
        database
            .Setup(d => d.StringGetAsync(
                PremiumController.GetAdStateKey("lootlabs", state),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync("session-owner");
        database
            .Setup(d => d.CreateTransaction(It.IsAny<object>()))
            .Returns(transaction.Object);
        transaction
            .SetupSequence(t => t.ExecuteAsync(It.IsAny<CommandFlags>()))
            .ReturnsAsync(true)
            .ReturnsAsync(false);
        var grantCalls = 0;

        for (var attempt = 0; attempt < 2; attempt++)
            await PremiumController.TryCompleteLootlabsPostback(
                token,
                token,
                database.Object,
                state,
                "provider-completion",
                (_, _) =>
                {
                    grantCalls++;
                    return Task.CompletedTask;
                });

        Assert.That(grantCalls, Is.EqualTo(1));
    }

    [TestCase("linkvertise")]
    [TestCase("lootlabs")]
    public async Task ConfirmedCallbackCreditsOnlyUserStoredInSession(string provider)
    {
        const string sessionOwner = "session-owner";
        var state = new string('a', 32);
        var database = new Mock<IDatabase>();
        var transaction = new Mock<ITransaction>();
        database
            .Setup(d => d.StringGetAsync(
                PremiumController.GetAdStateKey(provider, state),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync(sessionOwner);
        database
            .Setup(d => d.CreateTransaction(It.IsAny<object>()))
            .Returns(transaction.Object);
        transaction
            .Setup(t => t.ExecuteAsync(It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        string creditedUser = null;

        var completed = await PremiumController.TryCompleteAdSession(
            true,
            database.Object,
            provider,
            state,
            new string('b', 64),
            userId =>
            {
                creditedUser = userId;
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(completed, Is.True);
            Assert.That(creditedUser, Is.EqualTo(sessionOwner));
        });
    }

    [TestCase("linkvertise")]
    [TestCase("lootlabs")]
    public async Task ReplayedConfirmationCannotCreditTwice(string provider)
    {
        var state = new string('a', 32);
        var database = new Mock<IDatabase>();
        var transaction = new Mock<ITransaction>();
        database
            .Setup(d => d.StringGetAsync(
                PremiumController.GetAdStateKey(provider, state),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync("session-owner");
        database
            .Setup(d => d.CreateTransaction(It.IsAny<object>()))
            .Returns(transaction.Object);
        transaction
            .SetupSequence(t => t.ExecuteAsync(It.IsAny<CommandFlags>()))
            .ReturnsAsync(true)
            .ReturnsAsync(false);
        var grantCalls = 0;

        for (var attempt = 0; attempt < 2; attempt++)
            await PremiumController.TryCompleteAdSession(
                true,
                database.Object,
                provider,
                state,
                new string('b', 64),
                _ =>
                {
                    grantCalls++;
                    return Task.CompletedTask;
                });

        Assert.That(grantCalls, Is.EqualTo(1));
    }

    [Test]
    public void AdCallbackDoesNotAcceptAnAccountIdentifier()
    {
        var parameters = typeof(PremiumController)
            .GetMethod(nameof(PremiumController.Linkvertise))
            .GetParameters();

        Assert.Multiple(() =>
        {
            Assert.That(parameters.Any(p => p.Name == "state"), Is.True);
            Assert.That(parameters.Any(p => p.Name is "email" or "userId"), Is.False);
        });
    }

    [Test]
    public void AdLinkResponseIsDeclaredAsPlainText()
    {
        var declared = typeof(PremiumController)
            .GetMethod(nameof(PremiumController.Linkvertise))
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute), inherit: false)
            .Cast<Microsoft.AspNetCore.Mvc.ProducesResponseTypeAttribute>()
            .Where(a => a.StatusCode == 200)
            .ToList();

        Assert.That(declared, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(declared[0].Type, Is.EqualTo(typeof(string)));
            var contentTypes = new Microsoft.AspNetCore.Mvc.Formatters.MediaTypeCollection();
            ((Microsoft.AspNetCore.Mvc.ApiExplorer.IApiResponseMetadataProvider)declared[0]).SetContentTypes(contentTypes);
            Assert.That(contentTypes, Does.Contain("text/plain"));
        });
    }

    [Test]
    public void ForwardPaymentErrors_ForwardsUpstreamMessage()
    {
        var upstream = new ApiException(
            400,
            "Error calling TopUpStripePost",
            """{"Message":"We could not verify your country from your IP address. Stripe payments are unavailable."}""");

        var error = Assert.Throws<CoflnetException>(() => PremiumController.ForwardPaymentErrors(upstream));

        Assert.That(error.Slug, Is.EqualTo("payment_error"));
        Assert.That(error.Message, Is.EqualTo(
            "We could not verify your country from your IP address. Stripe payments are unavailable."));
    }

    [Test]
    public void PaymentErrorMessage_UsesUpstreamMessageForSubscriptionCheckouts()
    {
        var upstream = new ApiException(
            400,
            "Error calling TopUpPaypalSubscribePost: {\"Message\":\"Your selected country (DE) does not match your IP country (NL).\"}",
            """{"Message":"Your selected country (DE) does not match your IP country (NL)."}""");

        Assert.That(PremiumController.PaymentErrorMessage(upstream),
            Is.EqualTo("Your selected country (DE) does not match your IP country (NL)."));
    }

    [TestCase("Bad Gateway")]
    [TestCase("\"just a string\"")]
    [TestCase("{}")]
    [TestCase("""{"message":"internal-service","trace":"pod-123.trace"}""")]
    public void PaymentErrorMessage_HidesUpstreamFailureDetails(string body)
    {
        var upstream = new ApiException(502, "Error calling TopUpStripeSubscribePost", body);

        Assert.That(PremiumController.PaymentErrorMessage(upstream), Does.Not.Contain("TopUpStripe").And.Not.Contain("internal-service"));
        Assert.DoesNotThrow(() => PremiumController.ForwardPaymentErrors(upstream));
    }

    [Test]
    public async Task PaymentsWithoutTheEndpointGivesTheFallback()
    {
        var result = await PremiumController.FallbackWhenPaymentsLacksEndpoint<string>(
            () => throw new ApiException(404, "Error calling TopUpDiscountAutoGet: Not Found"), "fallback");

        Assert.That(result, Is.EqualTo("fallback"));
    }

    [Test]
    public void OtherPaymentsErrorsStillFail()
    {
        Assert.ThrowsAsync<ApiException>(() => PremiumController.FallbackWhenPaymentsLacksEndpoint<string>(
            () => throw new ApiException(500, "Error calling TopUpDiscountAutoGet"), "fallback"));
    }

    // without a country Payments lists every direct provider, showing promotion prices to Lemon Squeezy-only buyers
    [TestCase("de", "BR", "DE")]
    [TestCase(null, "BR", "BR")]
    [TestCase("", "br", "BR")]
    [TestCase("Germany", "US", "US")]
    [TestCase(null, "T1", null)]
    [TestCase(null, "", null)]
    public void BuyerCountry_FallsBackToTheIpCountry(string country, string ipCountry, string expected)
    {
        Assert.That(PremiumController.BuyerCountry(country, ipCountry), Is.EqualTo(expected));
    }

    [TestCase("CA", "CA")]
    [TestCase(" ny ", "NY")]
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("US-CA", null)]
    [TestCase("California", null)]
    [TestCase("34", "34")]
    [TestCase("C!", null)]
    public void NormalizeRegion_AcceptsOnlyShortAlphanumericCodes(string header, string expected)
    {
        Assert.That(PremiumController.NormalizeRegion(header), Is.EqualTo(expected));
    }

    [TestCase(null, "US", "CA", "CA")]
    [TestCase("us", "US", " ny ", "NY")]
    [TestCase("DE", "US", "CA", null)]
    [TestCase(null, "XX", "CA", "CA")]
    [TestCase(null, "", "CA", null)]
    public void BuyerRegion_OnlyForTheIpCountry(string country, string ipCountry, string region, string expected)
    {
        Assert.That(PremiumController.BuyerRegion(country, ipCountry, region), Is.EqualTo(expected));
    }

    [Test]
    public void AutoDiscountCacheKey_IncludesTheRegion()
    {
        Assert.That(PremiumController.AutoDiscountCacheKey("US", "CA"), Is.Not.EqualTo(PremiumController.AutoDiscountCacheKey("US", "NY")));
        Assert.That(PremiumController.AutoDiscountCacheKey("US", null), Is.Not.EqualTo(PremiumController.AutoDiscountCacheKey("US", "CA")));
    }

    private sealed class RecordingHandler
    {
        public System.Collections.Generic.List<string> Queries { get; } = new();
        public IAsynchronousClient Client { get; }

        public RecordingHandler()
        {
            var mock = new Mock<IAsynchronousClient>();
            mock.Setup(c => c.GetAsync<It.IsAnyType>(It.IsAny<string>(), It.IsAny<RequestOptions>(), It.IsAny<IReadableConfiguration>(), It.IsAny<System.Threading.CancellationToken>()))
                .Returns(new InvocationFunc(Record));
            Client = mock.Object;
        }

        private object Record(IInvocation invocation)
        {
            var options = (RequestOptions)invocation.Arguments[1];
            Queries.Add(string.Join("&", options.QueryParameters.Select(q => q.Key + "=" + string.Join(",", q.Value))));
            throw new ApiException(404, "not found");
        }
    }

    private static PremiumController ControllerWith(RecordingHandler handler, string ipCountry, string region)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["cf-ipcountry"] = ipCountry;
        context.Request.Headers["cf-region-code"] = region;
        var api = new TopUpApi(new Mock<ISynchronousClient>().Object, handler.Client, new Configuration());
        return new PremiumController(null, api, null, null, null, null, null, null, null)
        { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Test]
    public async Task Providers_ForwardTheIpRegion()
    {
        var handler = new RecordingHandler();

        await ControllerWith(handler, "US", "ca").GetSubscriptionProviders(null, "premium");

        Assert.That(handler.Queries.Single(), Does.Contain("region=CA"));
    }

    [Test]
    public async Task NorthernIrelandOnlyChangesGbRoutingAndCachesItsOfferSeparately()
    {
        var handler = new RecordingHandler();
        var controller = ControllerWith(handler, "US", "CA");
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        await controller.GetSubscriptionProviders("GB", "premium", northernIreland: true);
        await controller.GetAutoDiscount("GB", cache, northernIreland: true);
        await controller.GetAutoDiscount("GB", cache);

        Assert.That(handler.Queries, Has.Count.EqualTo(3));
        Assert.That(handler.Queries[0], Does.Contain("region=NIR"));
        Assert.That(handler.Queries[1], Does.Contain("region=NIR"));
        Assert.That(handler.Queries[2], Does.Not.Contain("region"));
        Assert.That(controller.RequestBuyerRegion("US", northernIreland: true), Is.EqualTo("CA"));
    }

    [Test]
    public async Task Providers_DropTheRegionForAnotherSelectedCountry()
    {
        var handler = new RecordingHandler();

        await ControllerWith(handler, "US", "CA").GetSubscriptionProviders("DE", "premium");

        Assert.That(handler.Queries.Single(), Does.Not.Contain("region"));
    }

    [Test]
    public async Task AutoDiscount_ForwardsTheRegionAndCachesPerRegion()
    {
        var handler = new RecordingHandler();
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());

        await ControllerWith(handler, "US", "CA").GetAutoDiscount(null, cache);
        await ControllerWith(handler, "US", "NY").GetAutoDiscount(null, cache);
        await ControllerWith(handler, "US", "CA").GetAutoDiscount(null, cache);

        Assert.That(handler.Queries, Has.Count.EqualTo(2));
        Assert.That(handler.Queries[0], Does.Contain("region=CA"));
        Assert.That(handler.Queries[1], Does.Contain("region=NY"));
    }

    [Test]
    public void CheckoutOptions_CarryTheRegionOfTheIpCountry()
    {
        var controller = ControllerWith(new RecordingHandler(), "US", "ca");

        Assert.That(controller.RequestBuyerRegion("us"), Is.EqualTo("CA"));
        Assert.That(controller.RequestBuyerRegion("DE"), Is.Null);
    }
}
#pragma warning restore CS1591
