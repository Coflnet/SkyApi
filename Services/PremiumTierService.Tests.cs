using System;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Sky.Core;
using Coflnet.Sky.McConnect.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;

public class PremiumTierServiceTests
{
    private const string Verified = "123456781234123412341234567890ab";
    private const string Unverified = "ffffffffffffffffffffffffffffffff";
    private const string Active = "2099-01-01T00:00:00Z";

    private WebApplication app;
    private PremiumTierService service;
    private MemoryCache cache;
    private string ownUntil, sharedUntil, ownDetails, sharedDetails;
    private int connectCalls, connectStatus, paymentsCalls, unverifiedCalls;

    [SetUp]
    public async Task Setup()
    {
        ownUntil = ownDetails = sharedUntil = sharedDetails = "{}";
        connectCalls = paymentsCalls = unverifiedCalls = 0;
        connectStatus = 200;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        app = builder.Build();
        app.Run(async context =>
        {
            context.Response.ContentType = "application/json";
            if (context.Request.Path.StartsWithSegments("/Connect"))
            {
                connectCalls++;
                context.Response.StatusCode = connectStatus;
                await context.Response.WriteAsync($$"""
                    {"externalId":"5","accounts":[
                        {"accountUuid":"{{Verified}}","verified":true},
                        {"accountUuid":"{{Unverified}}","verified":false}]}
                    """);
                return;
            }
            paymentsCalls++;
            var uuid = context.Request.Query["minecraftUuid"].ToString();
            if (uuid == Unverified)
                unverifiedCalls++;
            var details = context.Request.Path.Value.EndsWith("/details");
            await context.Response.WriteAsync(uuid == Verified
                ? details ? sharedDetails : sharedUntil
                : details ? ownDetails : ownUntil);
        });
        await app.StartAsync();
        var url = app.Urls.Single();
        cache = new MemoryCache(new MemoryCacheOptions());
        service = new PremiumTierService(null, new UserApi(url), new ConnectApi(url), cache);
    }

    [TearDown]
    public async Task Teardown()
    {
        cache.Dispose();
        await app.DisposeAsync();
    }

    [Test]
    public async Task PremiumSharedWithVerifiedAccountCountsOnWebsite()
    {
        sharedUntil = $$"""{"premium_plus":"{{Active}}"}""";

        Assert.That(await service.GetTier(new GoogleUser { Id = 5 }), Is.EqualTo("premium_plus"));
        Assert.That(unverifiedCalls, Is.Zero);
    }

    [Test]
    public async Task OwnershipDetailsContainTheSharedSlot()
    {
        sharedDetails = $$"""
            {"premium":{"productSlug":"premium","expiresAt":"{{Active}}","ownerId":"payer","slotId":42,"canManage":false} }
            """;

        var access = await service.OwnsDetails("5", ["premium"]);

        Assert.That(access["premium"].SlotId, Is.EqualTo(42));
        Assert.That(access["premium"].OwnerId, Is.EqualTo("payer"));
    }

    [Test]
    public async Task PaymentsIsAskedOncePerVerifiedAccount()
    {
        sharedUntil = $$"""{"premium":"{{Active}}"}""";

        Assert.That(await service.GetTier(new GoogleUser { Id = 5 }), Is.EqualTo("premium"));
        Assert.That(paymentsCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task UnavailableConnectServiceKeepsOwnPremium()
    {
        connectStatus = 503;
        sharedUntil = $$"""{"premium_plus":"{{Active}}"}""";
        ownUntil = $$"""{"premium":"{{Active}}"}""";

        Assert.That(await service.GetTier(new GoogleUser { Id = 5 }), Is.EqualTo("premium"));
    }

    [Test]
    public async Task VerifiedAccountsAreCached()
    {
        await service.GetTier(new GoogleUser { Id = 5 });
        await service.GetTier(new GoogleUser { Id = 5 });

        Assert.That(connectCalls, Is.EqualTo(1));
    }
}
