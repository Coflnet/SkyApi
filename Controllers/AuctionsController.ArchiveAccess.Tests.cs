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

    protected static AuctionsController CreateController(string tier, DateTimeOffset? now = null)
    {
        var controller = (AuctionsController)RuntimeHelpers.GetUninitializedObject(typeof(AuctionsController));
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        SetField(controller, "premiumTierService", new SingleProductTierService(tier));
        SetField(controller, "time", new FakeTimeProvider(now ?? Now));
        return controller;
    }

    protected static void SetField(AuctionsController controller, string name, object value)
        => typeof(AuctionsController).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(controller, value);

    /// <summary>Owns exactly one product, null is not logged in.</summary>
    protected sealed class SingleProductTierService(string product) : PremiumTierService(null, null)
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
    private HypixelContext context;

    [SetUp]
    public void Setup()
    {
        cache = new MemoryCache(new MemoryCacheOptions());
        cached = new ArchiveResponse();
        context = new HypixelContext(new DbContextOptionsBuilder<HypixelContext>()
            .UseInMemoryDatabase(nameof(ArchiveSearchAccessTests) + Guid.NewGuid()).Options);
    }

    [TearDown]
    public void TearDown()
    {
        cache.Dispose();
        context.Dispose();
    }

    [TestCase("premium", 11)]
    [TestCase("premium", 19_999)]
    [TestCase("premium_plus", 20_000)]
    public async Task Allowed_page_is_returned_from_the_cache(string tier, int page)
        => await AssertAllowed(tier, Page(Query(1 * Day), page));

    /// <summary>Also when premium plus already loaded the page into the cache.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task First_page_after_the_premium_limit_is_rejected(bool isCached)
    {
        var query = Page(Query(1 * Day), 20_000);
        if (isCached)
            await AssertAllowed("premium_plus", query);

        var error = Assert.ThrowsAsync<CoflnetException>(() => CreateController("premium").GetArchived(Tag, query, cache));

        Assert.That(error.Slug, Is.EqualTo("max_page_exceeded"));
        Assert.That(error.Message, Does.Contain("only allowed to query 20000 pages"));
    }

    /// <summary>
    /// Pages 10 and 11 split 17 auctions that end in the same second, the highest id comes first.
    /// Every check is a request to the payments service, so loading the page must not check again.
    /// </summary>
    [TestCase("premium", 11, "124,123,122,121,120")]
    [TestCase("premium", 10, "136,135,134,133,132,131,130,129,128,127,126,125")]
    [TestCase("premium", 19_999, "")]
    [TestCase("premium_plus", 11, "124,123,122,121,120")]
    [TestCase("premium_plus", 20_000, "")]
    public async Task Allowed_page_is_loaded_if_it_is_not_cached(string tier, int page, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        await AddPagedAuctions(now);
        var controller = CreateDatabaseController(tier, now);
        var tierService = new SingleProductTierService(tier);
        SetField(controller, "premiumTierService", tierService);

        var result = await controller.GetArchived(Tag, Page(RealQuery(now), page), cache);

        Assert.That(string.Join(",", result.Auctions.Select(a => a.Uuid)), Is.EqualTo(expected));
        Assert.That(tierService.PremiumPlusChecks, Is.EqualTo(1));
    }

    [TestCase("recent")]
    [TestCase("active")]
    public async Task Other_searches_still_need_premium_plus_for_page_11(string search)
    {
        var now = DateTimeOffset.UtcNow;
        await AddPagedAuctions(search == "active" ? now.AddDays(1) : now);
        Task<List<ItemPrices.AuctionPreview>> Search(int page)
        {
            var controller = CreateDatabaseController("premium", now);
            return search == "active" ? controller.GetActive(Tag, Page([], page)) : controller.GetRecent(Tag, Page([], page), null);
        }

        Assert.That(await Search(10), Has.Count.EqualTo(12));
        var error = Assert.ThrowsAsync<CoflnetException>(() => Search(11));
        Assert.That(error.Slug, Is.EqualTo("max_page_exceeded"));
        Assert.That(error.Message, Does.Contain("only allowed to query 10 pages"));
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
        context.Auctions.Add(Auction(1, "recent", now.AddDays(-20)));
        context.Auctions.Add(Auction(2, "old", now.AddDays(-60)));
        await context.SaveChangesAsync();
        var controller = CreateDatabaseController("premium", now);

        var result = await controller.GetArchived(Tag, RealQuery(now));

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

    private AuctionsController CreateDatabaseController(string tier, DateTimeOffset now)
    {
        var items = new ItemDetails(null);
        items.TagLookup[Tag] = 5;
        var names = new Mock<IPlayerNameApi> { DefaultValue = DefaultValue.Empty };
        var controller = CreateController(tier, now);
        SetField(controller, "context", context);
        SetField(controller, "itemDetails", items);
        SetField(controller, "fe", new FilterEngine(Mock.Of<INBT>()));
        SetField(controller, "playerNameService", new Coflnet.Sky.PlayerName.PlayerNameService(names.Object, null));
        return controller;
    }

    /// <summary>11 full pages and 5 auctions on page 11, always 20 end in the same second. Uuid is the insertion position.</summary>
    private async Task AddPagedAuctions(DateTimeOffset newest)
    {
        context.Auctions.AddRange(Enumerable.Range(0, 11 * 12 + 5)
            .Select(i => Auction(i + 1, i.ToString(), newest.AddHours(-1 - i / 20))));
        await context.SaveChangesAsync();
    }

    private static Dictionary<string, string> RealQuery(DateTimeOffset now) => new()
    {
        ["EndAfter"] = now.AddDays(-29).ToUnixTimeSeconds().ToString(),
        ["EndBefore"] = now.ToUnixTimeSeconds().ToString()
    };

    private static Dictionary<string, string> Page(Dictionary<string, string> query, int page)
        => new(query) { ["page"] = page.ToString() };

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
        return await controller.RequestExport(Tag, new ExportRequestCreate { Filters = query });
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
