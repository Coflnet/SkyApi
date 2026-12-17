using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AutoMapper;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.EventBroker.Client.Api;
using Coflnet.Sky.Settings.Client.Api;
using Coflnet.Sky.Subscriptions.Client.Api;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services.Mcp;

#pragma warning disable CS1591
public class McpWritesTests
{
    private static readonly GoogleUser User = new() { Id = 7, Email = "flipper@example.com" };
    private Dictionary<string, string> stored;
    private SettingsService settings;
    private MemoryMcpKeyValueStore values;

    [SetUp]
    public void Setup()
    {
        stored = new();
        values = new MemoryMcpKeyValueStore();
        var api = new Mock<ISettingsApi>();
        api.Setup(s => s.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string user, string key, int _, CancellationToken _) => stored.TryGetValue(user + key, out var value)
                ? new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.OK, value)
                : new Settings.Client.Client.ApiResponse<string>(HttpStatusCode.NoContent, null));
        api.Setup(s => s.UpdateSettingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string user, string key, string value, int _, CancellationToken _) => stored[user + key] = value)
            .Returns(Task.CompletedTask);
        settings = new SettingsService(new Mock<IConfiguration>().Object, NullLogger<SettingsService>.Instance, api.Object);
    }

    [Test]
    public void Write_functions_are_only_in_write_groups()
    {
        var catalog = new McpCatalog();
        Assert.That(new[] { "notifications.add", "notifications.remove" }.Select(n => catalog.Get(n)!.Group), Is.All.EqualTo(McpGroups.Notifications));
        Assert.That(new[] { "goals.add", "goals.remove", "goals.focus", "plan.trackItem" }.Select(n => catalog.Get(n)!.Group), Is.All.EqualTo(McpGroups.Goals));
        Assert.That(new[] { "filters.preview", "filters.apply", "filters.undo" }.Select(n => catalog.Get(n)!.Group), Is.All.EqualTo(McpGroups.Filter));
        Assert.That(McpGroups.All.Where(g => !g.AlwaysOn).Select(g => g.Id), Is.EquivalentTo(new[] { McpGroups.Account, McpGroups.Notifications, McpGroups.Goals, McpGroups.Filter }));
    }

    [Test]
    public async Task Changing_the_filter_needs_the_filter_permission()
    {
        Store(new FlipSettings { MinProfit = 1_000_000 });
        var result = await Run("return typeof filters.apply", McpGroups.Account);
        Assert.That(result.Output, Is.EqualTo("\"undefined\""));

        // the bridge checks again, a script can't reach a function it wasn't given
        var bypass = await Run("return __call('filters.apply', JSON.stringify([{ set: { minProfit: 5 } }]))", McpGroups.Account);
        Assert.That(bypass.Output, Does.Contain("permission_missing"));
        Assert.That(Load().MinProfit, Is.EqualTo(1_000_000));
    }

    [TestCase("blockExport", "false")]
    [TestCase("basedConfig", "'other'")]
    [TestCase("modFormat", "'x'")]
    [TestCase("finders", "'SNIPER'")]
    [TestCase("privacyAutoStart", "true")]
    public void Only_filter_settings_can_be_changed(string key, string value)
    {
        var error = Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings { BlockExport = true }, JObject.Parse($"{{ set: {{ {key}: {value} }} }}")))!;
        Assert.That(error.Slug, Is.EqualTo("setting_not_changeable"));
    }

    [Test]
    public void Every_allowed_setting_can_be_changed()
    {
        var settings = new FlipSettings();
        var result = McpCatalog.ApplyChanges(settings, JObject.Parse(
            "{ set: { minProfit: 2000000, minProfitPercent: 10, minVolume: 3.5, maxCost: 900000000, onlyBin: true, lbin: true, whitelistAftermain: true, blockHighCompetition: false } }"));

        Assert.That(((JArray)result["changes"]!).Count, Is.EqualTo(McpCatalog.ChangeableSettings.Count));
        Assert.That((settings.MinProfit, settings.MinProfitPercent, settings.MinVolume, settings.MaxCost), Is.EqualTo((2_000_000L, 10, 3.5, 900_000_000L)));
        Assert.That((settings.OnlyBin, settings.BasedOnLBin, settings.WhitelistAfterMain, settings.BlockHighCompetitionFlips), Is.EqualTo((true, true, true, false)));
    }

    [Test]
    public void Invalid_and_empty_entries_are_refused()
    {
        var invalid = Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings(),
            JObject.Parse("{ blacklistAdd: [{ tag: 'HYPERION', filter: { ThisFilterDoesNotExist: '1' } }] }")))!;
        Assert.That(invalid.Slug, Is.EqualTo("invalid_filter"));
        var empty = Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings(), JObject.Parse("{ blacklistAdd: [{ }] }")))!;
        Assert.That(empty.Slug, Is.EqualTo("invalid_argument"));
        Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings(), new JObject()), "an empty change would replace the last undo");
        var topLevel = Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings(), JObject.Parse("{ filters: { Seller: 'x' } }")))!;
        Assert.That(topLevel.Slug, Is.EqualTo("invalid_argument"));
        var outOfRange = Assert.Throws<CoflnetException>(() => McpCatalog.ApplyChanges(new FlipSettings(), JObject.Parse("{ blacklistRemove: [0] }")))!;
        Assert.That(outOfRange.Slug, Is.EqualTo("invalid_argument"));
    }

    [Test]
    public async Task Preview_does_not_save()
    {
        Store(new FlipSettings { MinProfit = 1_000_000 });
        var result = await Run("return filters.preview({ set: { minProfit: 3000000 }, blacklistAdd: [{ tag: 'HYPERION' }] })");

        Assert.That(result.Error, Is.Null, result.Error);
        var changes = (JArray)JObject.Parse(result.Output)["changes"]!;
        Assert.That(changes[0]!["to"]!.Value<long>(), Is.EqualTo(3_000_000));
        Assert.That(changes[1]!["entry"]!["tag"]!.Value<string>(), Is.EqualTo("HYPERION"));
        Assert.That(Load().MinProfit, Is.EqualTo(1_000_000));
    }

    [Test]
    public async Task Apply_and_undo_of_a_bought_config_never_show_its_entries()
    {
        Store(Protected());

        var applied = await Run("return filters.apply({ set: { minProfit: 5000000 }, blacklistRemove: [1], blacklistAdd: [{ tag: 'MY_OWN_ITEM' }] })");
        Assert.That(applied.Error, Is.Null, applied.Error);
        Assert.That(applied.Output, Does.Not.Contain("SECRET"));
        Assert.That(applied.Output, Does.Contain("MY_OWN_ITEM"));
        var saved = Load();
        Assert.That(saved.MinProfit, Is.EqualTo(5_000_000));
        Assert.That(saved.BlackList.Select(e => e.ItemTag), Is.EqualTo(new[] { "SECRET_0", "SECRET_2", "MY_OWN_ITEM" }));
        Assert.That(saved.BlockExport, Is.True);
        Assert.That(saved.LastChanged, Is.EqualTo(McpCatalog.ChangedBy));

        var undone = await Run("return filters.undo()");
        Assert.That(undone.Error, Is.Null, undone.Error);
        Assert.That(undone.Output, Does.Not.Contain("SECRET"));
        var restored = Load();
        Assert.That(McpCatalog.Fingerprint(restored), Is.EqualTo(McpCatalog.Fingerprint(Protected())));
        Assert.That(restored.MinProfit, Is.EqualTo(1_000_000));
        Assert.That(restored.BlackList.Select(e => e.ItemTag), Is.EqualTo(new[] { "SECRET_0", "SECRET_1", "SECRET_2" }));

        var again = await Run("return filters.undo()");
        Assert.That(again.Error, Does.Contain("changed_since"));
    }

    [Test]
    public async Task Undo_is_refused_after_another_change()
    {
        Store(Protected());
        var applied = await Run("return filters.apply({ set: { minProfit: 2000000 } })");
        Assert.That(applied.Error, Is.Null, applied.Error);

        // the user changes a display setting in game afterwards, undo would revert it too
        var changed = Load();
        changed.ModSettings.DisplayJustProfit = false;
        Store(changed);

        var undone = await Run("return filters.undo()");
        Assert.That(undone.Error, Does.Contain("changed_since"));
        Assert.That(Load().MinProfit, Is.EqualTo(2_000_000));
    }

    [Test]
    public async Task A_notifier_over_the_limit_is_rolled_back_like_on_the_website()
    {
        var tokens = new Mock<GoogletokenService>(null!, null!);
        tokens.Setup(t => t.GetUserWithToken(It.IsAny<ControllerBase>(), It.IsAny<bool>())).ReturnsAsync(User);
        var tiers = new Mock<PremiumTierService>(null!, null!);
        tiers.Setup(t => t.HasPremium(It.IsAny<ControllerBase>())).ReturnsAsync(false);
        tiers.Setup(t => t.HasStarterPremium(It.IsAny<ControllerBase>())).ReturnsAsync(false);
        var targets = new Mock<ITargetsApi>();
        targets.Setup(t => t.TargetsUserIdGetAsync("7", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<EventBroker.Client.Model.NotificationTarget> { new() { Id = 3, Name = "phone" } });
        var subscriptions = new Mock<ISubscriptionsApi>();
        subscriptions.Setup(s => s.SubscriptionsGetAsync("7", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 3).Select(_ => new EventBroker.Client.Model.PublicSubscription()).ToList());
        var listeners = new Mock<ISubscriptionApi>();
        listeners.Setup(l => l.SubscriptionUserIdSubPostAsync("7", It.IsAny<Subscriptions.Client.Model.Subscription>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, Subscriptions.Client.Model.Subscription s, int _, CancellationToken _) => { s.Id = 11; return s; });

        var services = new ServiceCollection()
            .AddSingleton(tokens.Object).AddSingleton(tiers.Object).AddSingleton(targets.Object).AddSingleton(subscriptions.Object).AddSingleton(listeners.Object)
            .AddSingleton<IMapper>(new MapperConfiguration(c => c.AddProfile<OrganizationProfile>(), NullLoggerFactory.Instance).CreateMapper())
            .AddSingleton<ILogger<NotificationController>>(NullLogger<NotificationController>.Instance);
        var result = await Run("return notifications.add({ topic: 'HYPERION', types: ['PriceLowerThan'], price: 500000000 })", McpGroups.Notifications, services);

        Assert.That(result.Error, Does.Contain("subscription_limit_reached"));
        listeners.Verify(l => l.SubscriptionUserIdSubDeleteAsync("7", It.Is<Subscriptions.Client.Model.Subscription>(s => s.Id == 11), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static FlipSettings Protected() => new()
    {
        MinProfit = 1_000_000,
        BlockExport = true,
        BlackList = Enumerable.Range(0, 3).Select(i => new ListEntry { ItemTag = "SECRET_" + i, filter = new() { ["Rarity"] = "LEGENDARY" } }).ToList(),
        WhiteList = [new ListEntry { ItemTag = "SECRET_WHITE" }],
        Filters = new() { ["Seller"] = "SECRET_FILTER" },
        ModSettings = new ModSettings { DisplayJustProfit = true },
        Visibility = new VisibilitySettings { Cost = true }
    };

    private void Store(FlipSettings value) => stored["7flipSettings"] = JsonConvert.SerializeObject(JsonConvert.SerializeObject(value));

    private FlipSettings Load() => settings.GetCurrentValue<FlipSettings>("7", "flipSettings", () => null).Result;

    private async Task<McpExecuteResult> Run(string script, string group = McpGroups.Filter, IServiceCollection services = null)
    {
        services ??= new ServiceCollection();
        services.AddSingleton(settings).AddSingleton<IMcpKeyValueStore>(values);
        var sandbox = new McpSandbox(new McpCatalog(), Options.Create(new MvcNewtonsoftJsonOptions()), NullLogger<McpSandbox>.Instance);
        var call = new McpCall(new McpPrincipal(User, "premium", "test", new HashSet<string> { McpGroups.Account, group }),
            services.BuildServiceProvider(), "token", CancellationToken.None);
        return await sandbox.Run(call, script);
    }
}
