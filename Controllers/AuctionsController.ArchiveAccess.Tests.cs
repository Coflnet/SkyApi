using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Auctions.Client.Api;
using Coflnet.Sky.Core;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Filter;
using Coflnet.Sky.PlayerName.Client.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using NUnit.Framework;
using ClientExportRequest = Coflnet.Sky.Auctions.Client.Model.ExportRequest;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
/// <summary>Premium may search and export the last 30 days of the archive, premium plus everything, others nothing.</summary>
public abstract class ArchiveAccessTests
{
    protected const string Tag = "ITEM";
    protected const long Day = 24 * 60 * 60;
    private const long Hour = 60 * 60;
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Calls the endpoint. Every rejection has to happen before the cache, database and export service are used.</summary>
    protected abstract Task<object> Call(string tier, Dictionary<string, string> query);

    protected abstract void AssertResult(object result, Dictionary<string, string> query);

    protected abstract void AssertNothingLoaded();

    [TestCase(1 * Day)]
    [TestCase(30 * Day)]
    [TestCase(30 * Day + Hour)]
    public async Task Premium_is_allowed_within_the_limit_and_tolerance(long age)
        => await AssertAllowed("premium", Query(age));

    [TestCase(30 * Day + Hour + 1)]
    [TestCase(400 * Day)]
    public void Premium_is_told_about_the_limit_for_older_data(long age)
    {
        var error = AssertRejected("premium", Query(age), "premplus_required");
        Assert.That(error.Message, Does.Contain("last 30 days").And.Contain("premium plus"));
    }

    /// <summary>The fake only owns premium_plus, HasPremium is false for it.</summary>
    [Test]
    public async Task Premium_plus_without_the_premium_product_has_no_limit()
        => await AssertAllowed("premium_plus", Query(1000 * Day));

    [TestCase("starter_premium")]
    [TestCase("free")]
    [TestCase(null)]
    public void Others_are_denied_before_validation_even_if_the_result_is_cached(string tier)
    {
        AssertRejected(tier, Query(1 * Day), "premplus_required");
        AssertRejected(tier, new(), "premplus_required");
    }

    [TestCase("premium")]
    [TestCase("premium_plus")]
    public void Missing_invalid_and_reversed_dates_keep_their_errors(string tier)
    {
        AssertRejected(tier, new() { ["EndAfter"] = At(Day) }, "missing_params");
        AssertRejected(tier, new() { ["EndBefore"] = At(0) }, "missing_params");
        AssertRejected(tier, new() { ["EndAfter"] = At(0), ["EndBefore"] = At(Day) }, "invalid_params");
        foreach (var invalid in new[] { "", "abc", $"{At(Day)},{At(90 * Day)}", $"{At(90 * Day)}-{At(0)}", $">{At(90 * Day)}" })
            AssertRejected(tier, new() { ["EndAfter"] = invalid, ["EndBefore"] = At(0) }, "invalid_params");
    }

    [TestCase("endAfter")]
    [TestCase("ENDAFTER")]
    [TestCase(" EndAfter ")]
    [TestCase("endbefore")]
    public void Premium_can_not_add_a_date_in_another_spelling(string key)
    {
        var query = Query(1 * Day);
        query[key] = At(90 * Day);
        AssertRejected("premium", query, "invalid_params");
    }

    protected static string At(long age) => (Now.ToUnixTimeSeconds() - age).ToString();

    protected static Dictionary<string, string> Query(long age) => new() { ["EndAfter"] = At(age), ["EndBefore"] = At(0) };

    protected async Task AssertAllowed(string tier, Dictionary<string, string> query)
        => AssertResult(await Call(tier, query), query);

    protected CoflnetException AssertRejected(string tier, Dictionary<string, string> query, string slug)
    {
        var error = Assert.ThrowsAsync<CoflnetException>(() => Call(tier, query));
        Assert.That(error.Slug, Is.EqualTo(slug));
        AssertNothingLoaded();
        return error;
    }

    internal static AuctionsController CreateController(string tier, DateTimeOffset? now = null)
    {
        var controller = (AuctionsController)RuntimeHelpers.GetUninitializedObject(typeof(AuctionsController));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        SetField(controller, "premiumTierService", new SingleProductTierService(tier));
        SetField(controller, "time", new FakeTimeProvider(now ?? Now));
        return controller;
    }

    internal static void SetField(AuctionsController controller, string name, object value)
        => typeof(AuctionsController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(controller, value);

    /// <summary>Owns exactly one product, null is not logged in.</summary>
    internal sealed class SingleProductTierService(string product) : PremiumTierService(null, null)
    {
        public override Task<bool> HasPremium(ControllerBase controllerInstance) => Task.FromResult(product == "premium");

        public int PremiumPlusChecks { get; private set; }

        public override Task<bool> HasPremiumPlus(ControllerBase controllerInstance)
        {
            PremiumPlusChecks++;
            return Task.FromResult(product == "premium_plus");
        }

        public override Task<bool> HasStarterPremium(ControllerBase controllerInstance) => Task.FromResult(product == "starter_premium");

        public override Task<GoogleUser> GetUserOrDefault(ControllerBase controllerInstance)
            => Task.FromResult(product == null ? null : new GoogleUser { Email = "user@example.com" });
    }
}

public class ArchiveSearchAccessTests : ArchiveAccessTests
{
    private MemoryCache cache;
    private ArchiveResponse cached;

    [SetUp]
    public void Setup()
    {
        cache = new MemoryCache(new MemoryCacheOptions());
        cached = new ArchiveResponse();
    }

    [TearDown]
    public void TearDown() => cache.Dispose();

    /// <summary>Pages above 10 stay premium plus only, also when premium plus already loaded the page into the cache.</summary>
    [Test]
    public async Task Cached_deep_page_is_only_for_premium_plus()
    {
        var query = Query(1 * Day);
        query["page"] = "11";

        await AssertAllowed("premium_plus", query);
        AssertRejected("premium", query, "max_page_exceeded");
    }

    /// <summary>Every check is a request to the payments service.</summary>
    [Test]
    public async Task Cached_deep_page_checks_premium_plus_once()
    {
        var query = Query(1 * Day);
        query["page"] = "11";
        cache.Set(SharedResultCache.Key("archive-overview", query, Tag), cached);
        var tier = new SingleProductTierService("premium_plus");
        var controller = CreateController("premium_plus");
        SetField(controller, "premiumTierService", tier);

        await controller.GetArchived(Tag, query, cache);

        Assert.That(tier.PremiumPlusChecks, Is.EqualTo(1));
    }

    /// <summary>Uses the real filters and the system time, they don't take a clock.</summary>
    [Test]
    public async Task Premium_search_only_returns_auctions_after_the_checked_date()
    {
        var now = DateTimeOffset.UtcNow;
        var options = new DbContextOptionsBuilder<HypixelContext>().UseInMemoryDatabase(nameof(ArchiveSearchAccessTests) + Guid.NewGuid()).Options;
        using var context = new HypixelContext(options);
        context.Auctions.Add(Auction(1, "recent", now.AddDays(-20)));
        context.Auctions.Add(Auction(2, "old", now.AddDays(-60)));
        await context.SaveChangesAsync();
        var items = new ItemDetails(null);
        items.TagLookup[Tag] = 5;
        var names = new Mock<IPlayerNameApi> { DefaultValue = DefaultValue.Empty };
        var controller = CreateController("premium", now);
        SetField(controller, "context", context);
        SetField(controller, "itemDetails", items);
        SetField(controller, "fe", new FilterEngine(Mock.Of<INBT>()));
        SetField(controller, "playerNameService", new Coflnet.Sky.PlayerName.PlayerNameService(names.Object, null));

        var result = await controller.GetArchived(Tag, new Dictionary<string, string>
        {
            ["EndAfter"] = now.AddDays(-29).ToUnixTimeSeconds().ToString(),
            ["EndBefore"] = now.ToUnixTimeSeconds().ToString()
        });

        Assert.That(result.Auctions.Select(a => a.Uuid), Is.EqualTo(new[] { "recent" }));
    }

    /// <summary>The query string ignores case and keeps all values, whatever gets bound has to be what is checked and searched.</summary>
    [TestCase("EndAfter={0}&EndAfter={1}", "recent")]
    [TestCase("EndAfter={1}&EndAfter={0}", "premplus_required")]
    [TestCase("endAfter={0}&EndAfter={1}", "recent")]
    [TestCase("endAfter={1}&EndAfter={0}", "premplus_required")]
    [TestCase("EndAfter={0}&endAfter={1}", "missing_params")]
    [TestCase("query[EndAfter]={0}&query[EndBefore]={2}&EndAfter={1}", "recent")]
    public async Task Repeated_date_in_the_url_is_searched_with_the_checked_value(string dates, string expected)
    {
        var activator = new Mock<IControllerActivator>();
        activator.Setup(a => a.Create(It.IsAny<ControllerContext>())).Returns(() => CreateController("premium"));
        using var host = FlipControllerCacheTests.CreateHost(out _, builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(activator.Object)));
        var recent = Query(1 * Day);
        var old = Query(90 * Day);
        var hostCache = host.Services.GetRequiredService<IMemoryCache>();
        hostCache.Set(SharedResultCache.Key("archive-overview", recent, Tag), Response("recent"));
        hostCache.Set(SharedResultCache.Key("archive-overview", old, Tag), Response("old"));
        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-ClientId", "cache-regression-test");
        var filters = string.Format(dates, recent["EndAfter"], old["EndAfter"], At(0));

        var body = await (await client.GetAsync($"/api/auctions/tag/{Tag}/archive/overview?{filters}&EndBefore={At(0)}"))
            .Content.ReadAsStringAsync();

        Assert.That(body, Does.Contain($"\"{expected}\"").And.Not.Contain("\"old\""));
    }

    private static ArchiveResponse Response(string uuid) => new() { Auctions = [new ItemPrices.AuctionPreview { Uuid = uuid }] };

    private static SaveAuction Auction(int id, string uuid, DateTimeOffset end)
        => new() { Id = id, Uuid = uuid, ItemId = 5, AuctioneerId = "seller", End = end.UtcDateTime };

    protected override async Task<object> Call(string tier, Dictionary<string, string> query)
    {
        cache.Set(SharedResultCache.Key("archive-overview", query, Tag), cached);
        return await CreateController(tier).GetArchived(Tag, query, cache);
    }

    protected override void AssertResult(object result, Dictionary<string, string> query)
        => Assert.That(result, Is.SameAs(cached));

    /// <summary>The result is always cached and there is no database, so a late check would return or fail differently.</summary>
    protected override void AssertNothingLoaded() { }
}

public class ArchiveExportAccessTests : ArchiveAccessTests
{
    private Mock<IExportApi> exportApi;

    [SetUp]
    public void Setup()
    {
        exportApi = new Mock<IExportApi>();
        exportApi.Setup(e => e.ExportPostAsync(It.IsAny<ClientExportRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClientExportRequest r, int _, CancellationToken _) => r);
    }

    [TestCase("premium")]
    [TestCase("premium_plus")]
    public void Missing_filters_are_missing_dates(string tier) => AssertRejected(tier, null, "missing_params");

    protected override async Task<object> Call(string tier, Dictionary<string, string> query)
    {
        var controller = CreateController(tier);
        var mapping = new MapperConfiguration(c => c.AddProfile<OrganizationProfile>(), NullLoggerFactory.Instance);
        SetField(controller, "mapper", mapping.CreateMapper());
        SetField(controller, "exportApi", exportApi.Object);
        ClientExportRequest sent = null;
        exportApi.Setup(e => e.ExportPostAsync(It.IsAny<ClientExportRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClientExportRequest r, int _, CancellationToken _) => sent = r);
        await controller.RequestExport(Tag, new ExportRequestCreate { Filters = query });
        return sent;
    }

    [Test]
    public async Task Full_auctions_are_sent_as_the_full_column_preset_and_the_response_has_no_private_fields()
    {
        var controller = CreateController("premium_plus");
        var mapping = new MapperConfiguration(c => c.AddProfile<OrganizationProfile>(), NullLoggerFactory.Instance);
        SetField(controller, "mapper", mapping.CreateMapper());
        SetField(controller, "exportApi", exportApi.Object);
        ClientExportRequest sent = null;
        exportApi.Setup(e => e.ExportPostAsync(It.IsAny<ClientExportRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ClientExportRequest r, int _, CancellationToken _) =>
            {
                sent = r;
                r.S3Key = "exports/x.csv";
                return r;
            });

        var summary = await controller.RequestExport(Tag, new ExportRequestCreate { Filters = Query(Day), FullAuctions = true, DiscordWebhookUrl = "https://discord.com/api/webhooks/1/secret" });

        Assert.That(sent.Columns, Is.EqualTo(new[] { "full" }));
        Assert.That(sent.ByEmail, Is.EqualTo("user@example.com"));
        Assert.That(summary.FullAuctions, Is.True);
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(summary);
        Assert.That(json, Does.Not.Contain("secret").And.Not.Contain("user@example.com").And.Not.Contain("exports/x.csv"));
    }

    [Test]
    public void Too_many_exports_reaches_the_user_as_a_bad_request()
    {
        var controller = CreateController("premium_plus");
        var mapping = new MapperConfiguration(c => c.AddProfile<OrganizationProfile>(), NullLoggerFactory.Instance);
        SetField(controller, "mapper", mapping.CreateMapper());
        SetField(controller, "exportApi", exportApi.Object);
        var body = "{\"slug\":\"too_many_exports\",\"message\":\"You already have 4 exports waiting or running\",\"trace\":null}";
        exportApi.Setup(e => e.ExportPostAsync(It.IsAny<ClientExportRequest>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Coflnet.Sky.Auctions.Client.Client.ApiException(400, "Error calling ExportPost: " + body, body));

        var error = Assert.ThrowsAsync<CoflnetException>(() => controller.RequestExport(Tag, new ExportRequestCreate { Filters = Query(Day) }));
        Assert.That(error.Slug, Is.EqualTo("too_many_exports"));
    }

    [Test]
    public async Task Without_full_auctions_no_columns_are_sent()
    {
        var sent = (ClientExportRequest)await Call("premium_plus", Query(Day));
        Assert.That(sent.Columns, Is.Null.Or.Empty);
    }

    protected override void AssertResult(object result, Dictionary<string, string> query)
    {
        var sent = (ClientExportRequest)result;
        Assert.That(sent.Filters, Is.EquivalentTo(query), "the checked filters are sent");
        Assert.That(sent.Start, Is.EqualTo(default(DateTime)), "SkyAuctions would prefer Start over EndAfter");
        Assert.That(sent.ItemTag, Is.EqualTo(Tag));
    }

    protected override void AssertNothingLoaded() => exportApi.VerifyNoOtherCalls();
}
