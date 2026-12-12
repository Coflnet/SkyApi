using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mcp;

#pragma warning disable CS1591
public class McpCatalogTests
{
    private static readonly GoogleUser User = new() { Id = 7, Email = "flipper@example.com" };

    [Test]
    public async Task The_real_catalog_boots_in_the_sandbox()
    {
        var sandbox = new McpSandbox(new McpCatalog(), Options.Create(new MvcNewtonsoftJsonOptions()), NullLogger<McpSandbox>.Instance);
        var call = new McpCall(new McpPrincipal(User, "premium", "test", new HashSet<string> { McpGroups.Account }),
            new ServiceCollection().BuildServiceProvider(), "token", CancellationToken.None);

        var result = await sandbox.Run(call, "return [typeof items.search, typeof filters.options, typeof filters.explain, typeof me.account];");

        Assert.That(result.Error, Is.Null);
        Assert.That(result.Output, Is.EqualTo("[\"function\",\"function\",\"function\",\"function\"]"));
    }

    [Test]
    public void Account_data_is_only_in_the_account_group()
    {
        var catalog = new McpCatalog();
        var account = catalog.All.Where(f => f.Group == McpGroups.Account).Select(f => f.Name).ToList();

        Assert.That(catalog.All.Where(f => f.Name.StartsWith("me.")).Select(f => f.Group), Is.All.EqualTo(McpGroups.Account));
        Assert.That(account, Does.Contain("filters.get").And.Contain("filters.blocked").And.Contain("filters.explain"));
        Assert.That(catalog.Get("filters.options")!.Group, Is.EqualTo(McpGroups.Market));
        Assert.That(catalog.All.Select(f => f.Group), Is.All.AnyOf(McpGroups.Market, McpGroups.Account, McpGroups.Notifications, McpGroups.Goals, McpGroups.Filter));
    }

    [Test]
    public void Every_signature_starts_with_its_name()
    {
        foreach (var function in new McpCatalog().All)
            Assert.That(function.Signature, Does.StartWith(function.Name + "("), function.Name);
    }

    [Test]
    public void Error_results_of_controllers_keep_their_slug()
    {
        var forbidden = new ObjectResult(new { slug = "no_premium", message = "Premium required" }) { StatusCode = 403 };
        var error = Assert.Throws<CoflnetException>(() => McpSandbox.Unwrap(forbidden))!;
        Assert.That(error.Slug, Is.EqualTo("no_premium"));
        Assert.That(error.Message, Is.EqualTo("Premium required"));

        var unavailable = Assert.Throws<CoflnetException>(() => McpSandbox.Unwrap(new ObjectResult("minion prices are unavailable") { StatusCode = 503 }))!;
        Assert.That(unavailable.Slug, Is.EqualTo("unavailable"));

        var notReady = Assert.Throws<CoflnetException>(() => McpSandbox.Unwrap(new ObjectResult(new { error = "not_ready" }) { StatusCode = 503 }))!;
        Assert.That(notReady.Slug, Is.EqualTo("not_ready"));

        Assert.That(Assert.Throws<CoflnetException>(() => McpSandbox.Unwrap(new UnauthorizedResult()))!.Slug, Is.EqualTo("unauthorized"));
    }

    [Test]
    public void A_bought_config_only_shows_main_settings_and_list_sizes()
    {
        var settings = Settings(blockExport: true);

        var described = McpCatalog.Describe(settings);

        Assert.That(described.Value<bool>("protected"), Is.True);
        Assert.That(described.Value<long>("minProfit"), Is.EqualTo(1_000_000));
        Assert.That(described.Value<int>("blacklistCount"), Is.EqualTo(2));
        Assert.That(described["blacklist"], Is.Null);
        Assert.That(described["whitelist"], Is.Null);
        Assert.That(described["filters"], Is.Null);
        Assert.That(described.ToString(), Does.Not.Contain("SECRET_ITEM"));
    }

    [Test]
    public void An_own_config_shows_its_entries_with_their_index()
    {
        var described = McpCatalog.Describe(Settings(blockExport: false));

        Assert.That(described.Value<bool>("protected"), Is.False);
        var blacklist = (JArray)described["blacklist"]!;
        Assert.That(blacklist.Count, Is.EqualTo(2));
        Assert.That(blacklist[1].Value<int>("index"), Is.EqualTo(1));
        Assert.That(blacklist[1].Value<string>("tag"), Is.EqualTo("SECRET_ITEM"));
    }

    [Test]
    public void Only_one_protected_entry_per_execute_call()
    {
        var call = new McpCall(new McpPrincipal(User, "premium_plus", "test", new HashSet<string>()),
            new ServiceCollection().BuildServiceProvider(), "token", CancellationToken.None);

        Assert.That(call.TryRevealProtectedEntry(), Is.True);
        Assert.That(call.TryRevealProtectedEntry(), Is.False);
        Assert.That(call.TryRevealProtectedEntry(), Is.False);
    }

    private static FlipSettings Settings(bool blockExport) => new()
    {
        MinProfit = 1_000_000,
        BlockExport = blockExport,
        Filters = new() { ["Volume"] = ">2" },
        BlackList = new()
        {
            new ListEntry { ItemTag = "HYPERION" },
            new ListEntry { ItemTag = "SECRET_ITEM", filter = new() { ["Rarity"] = "MYTHIC" } },
        },
        WhiteList = new() { new ListEntry { ItemTag = "SECRET_ITEM" } },
    };
}
