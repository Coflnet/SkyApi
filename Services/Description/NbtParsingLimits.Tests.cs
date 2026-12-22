using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Api.Services.Description;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Coflnet.Sky.Crafts.Client.Api;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.PlayerName.Client.Client;
using Coflnet.Sky.Settings.Client.Api;
using fNbt;
using fNbt.Tags;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;

namespace SkyApi.Services.Description;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class NbtParsingLimitsTests
{
    private const string TreeMarker = "SECRET_TREE_MARKER";
    private ModDescriptionService service;
    private CapturingLogger logger;
    private ActivitySource source;
    private ActivityListener listener;
    private TextWriter originalOut;

    private sealed class CapturingLogger : ILogger<ModDescriptionService>
    {
        public List<(LogLevel Level, string Text, Exception Exception)> Entries { get; } = new();
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [SetUp]
    public void Setup()
    {
        var settingsService = new SettingsService(new Mock<IConfiguration>().Object, Mock.Of<ILogger<SettingsService>>(), new Mock<ISettingsApi>().Object);
        var playerNameApi = new PlayerNameApi(new Mock<ISynchronousClient>().Object, new Mock<IAsynchronousClient>().Object, new Mock<IReadableConfiguration>().Object);
        DiHandler.OverrideService<SettingsService, SettingsService>(settingsService);
        logger = new CapturingLogger();
        service = new ModDescriptionService(new Mock<ICraftsApi>().Object, settingsService, Mock.Of<IdConverter>(), Mock.Of<IServiceScopeFactory>(),
            Mock.Of<BazaarApi>(), new PlayerNameService(playerNameApi, Mock.Of<ILogger<PlayerNameService>>()), logger, Mock.Of<IConfiguration>(),
            new Mock<IStateUpdateService>().Object, new Mock<ISniperClient>().Object, new ItemSkinHandler(new Mock<IItemsApi>().Object), new(null, null, null),
            null, null, null, null, null, instanceSettings: new Mock<IInstanceSettingsClient>().Object);
        source = new ActivitySource("NbtParsingLimitsTests");
        listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "NbtParsingLimitsTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData
        };
        ActivitySource.AddActivityListener(listener);
        originalOut = Console.Out;
        Console.SetOut(TextWriter.Null);
    }

    [TearDown]
    public void TearDown()
    {
        Console.SetOut(originalOut);
        listener.Dispose();
        source.Dispose();
    }

    private static string Encode(params NbtCompound[] items)
    {
        var file = new NbtFile(new NbtCompound("") { new NbtList("i", items, NbtTagType.Compound) });
        return Convert.ToBase64String(file.SaveToBuffer(NbtCompression.GZip));
    }

    private static NbtCompound Item(string id, NbtCompound extraAttributes = null)
    {
        var extra = extraAttributes ?? new NbtCompound("ExtraAttributes");
        extra.Add(new NbtString("id", id));
        return new NbtCompound
        {
            new NbtString("id", "minecraft:stick"), new NbtByte("Count", 1),
            new NbtCompound("tag") { extra, new NbtCompound("display") { new NbtString("Name", "item") } }
        };
    }

    /// <summary>Has a name but no id, so parsing it throws.</summary>
    private static NbtCompound BrokenItem() => new()
    {
        new NbtCompound("tag") { new NbtCompound("display") { new NbtString("Name", "broken"), new NbtList("Lore", new[] { new NbtString(TreeMarker) }) } }
    };

    private static string EmptySlots(int count) => Encode(Enumerable.Range(0, count).Select(_ => new NbtCompound()).ToArray());

    [Test]
    public void ItemsAtTheLimitAreAcceptedAndOneMoreIsRejected()
    {
        service.GetAuctionsFromNbt(EmptySlots(NbtReadBudget.MaxItemsPerPayload)).Should().HaveCount(NbtReadBudget.MaxItemsPerPayload);

        var tooMany = () => service.GetAuctionsFromNbt(EmptySlots(NbtReadBudget.MaxItemsPerPayload + 1));

        tooMany.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void ItemSlotsAreChargedAcrossPayloads()
    {
        var budget = new NbtReadBudget(long.MaxValue / 4, long.MaxValue / 4, 20_000);
        var payload = EmptySlots(NbtReadBudget.MaxItemsPerPayload);
        for (var i = 0; i < 10; i++)
            service.GetAuctionsFromNbt(payload, budget);

        var over = () => service.GetAuctionsFromNbt(payload, budget);

        over.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void PayloadWithoutItemListIsInvalidNbt()
    {
        var file = new NbtFile(new NbtCompound("") { new NbtInt("x", 1) });
        var encoded = Convert.ToBase64String(file.SaveToBuffer(NbtCompression.GZip));

        var parse = () => service.GetAuctionsFromNbt(encoded);

        parse.Should().Throw<CoflnetException>().Which.Slug.Should().Be("invalid_nbt");
    }

    [Test]
    public void ManyFailingItemsProduceOneLogWithoutTheTree()
    {
        var items = Enumerable.Range(0, 1000).Select(_ => BrokenItem()).ToArray();

        var result = service.GetAuctionsFromNbt(Encode(items));

        result.Should().HaveCount(1000);
        result.Should().OnlyContain(r => r.auction == null && r.desc.Length == 0);
        var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        errors.Should().HaveCount(1);
        errors[0].Text.Should().Contain("1000 of 1000").And.Contain("index 0");
        errors[0].Text.Should().NotContain(TreeMarker);
        errors[0].Exception.Should().NotBeNull();
    }

    [Test]
    public void FailingItemsKeepTheirPositionInTheResult()
    {
        var result = service.GetAuctionsFromNbt(Encode(Item("STICK"), BrokenItem(), new NbtCompound(), BrokenItem(), Item("DIAMOND")));

        result.Should().HaveCount(5);
        result[0].auction.Tag.Should().Be("STICK");
        result[1].auction.Should().BeNull();
        result[2].auction.Should().BeNull();
        result[3].auction.Should().BeNull();
        result[4].auction.Tag.Should().Be("DIAMOND");
        logger.Entries.Single(e => e.Level == LogLevel.Error).Text.Should().Contain("2 of 5").And.Contain("index 1");
    }

    [Test]
    public void NativeDisplayNamesKeepInventorySlots()
    {
        var name = new NbtCompound("minecraft:custom_name") { new NbtString("text", "Test") };
        var item = new NbtCompound
        {
            new NbtString("id", "minecraft:stick"), new NbtInt("count", 2),
            new NbtCompound("components") { name, new NbtCompound("minecraft:custom_data") { new NbtString("id", "STICK") } }
        };
        var simple = (NbtCompound)item.Clone();
        var suffix = new NbtCompound { new NbtString("text", "!") };
        var child = new NbtCompound { new NbtString("text", " Stick"), new NbtList("extra", new[] { suffix }) };
        name.Add(new NbtList("extra", new[] { child }));

        var items = service.InventoryToItems(new() { FullInventoryNbt = Encode(simple, item) });

        items.Should().OnlyContain(i => i.Tag == "STICK" && i.Count == 2);
        items.Select(i => i.ItemName).Should().Equal(NBT.GetName(simple), NBT.GetName(item));
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Test]
    public async Task AuthoritativeShardIdSurvivesAttributeReductionForTextureOnlyUpdate()
    {
        const string tag = "SHARD_SKELETOR";
        var posted = new TaskCompletionSource();
        var api = new Mock<IItemsApi>();
        api.Setup(a => a.ItemItemTagTexturePostAsync(tag, It.IsNotNull<string>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => posted.TrySetResult()).Returns(Task.CompletedTask);
        var handler = new ItemSkinHandler(api.Object);
        handler.ApplyNoIconList([tag]);
        using var parser = new ModDescriptionService(null, null, null, null, null, null, logger, null,
            null, null, handler, null, null, null, null, null, null);
        var shard = Item(tag);
        shard.Get<NbtCompound>("tag").Remove("display");

        var item = parser.InventoryToItems(new() { FullInventoryNbt = Encode(shard) }).Single();

        item.Tag.Should().Be(tag);
        await posted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Test]
    public void SkinHandlerFailurePreservesParsedItem()
    {
        using var missingHandler = new ModDescriptionService(null, null, null, null, null, null, logger, null,
            null, null, itemSkinHandler: null, null, null, null, null, null, null);
        var stick = Item("STICK", new NbtCompound("ExtraAttributes") { new NbtString("marker", "kept") });

        var item = missingHandler.InventoryToItems(new() { FullInventoryNbt = Encode(stick) }).Single();

        item.Tag.Should().Be("STICK");
        item.ItemName.Should().Be("item");
        item.Count.Should().Be(1);
        item.ExtraAttributes["marker"].Should().Be("kept");
    }

    [Test]
    public void InventoryToItemsLogsOneSummaryAndKeepsThePositions()
    {
        // only one parsed description for four items: indexing it fails for the other three
        var data = new Coflnet.Sky.Api.Models.Mod.InventoryData { FullInventoryNbt = Encode(Item("A"), Item("B"), Item("C"), Item("D")), ChestName = "x" };
        var auctions = new List<(SaveAuction auction, string[] desc)> { (null, new string[0]) };

        var items = service.InventoryToItems(data, auctions);

        items.Should().HaveCount(4);
        items[0].Tag.Should().Be("A");
        items.Skip(1).Should().OnlyContain(i => i.Tag == null);
        var errors = logger.Entries.Where(e => e.Level == LogLevel.Error).ToList();
        errors.Should().HaveCount(1);
        errors[0].Text.Should().Contain("3 of 4").And.Contain("index 1");
    }

    private static long EventTextLength(Activity activity) =>
        activity.Events.Sum(e => e.Tags.Sum(t => (t.Value as string)?.Length ?? 0));

    [Test]
    public void ManyUnknownEnchantmentsDoNotFloodTheActivity()
    {
        var enchantments = new NbtCompound("enchantments");
        for (var i = 0; i < 1000; i++)
            enchantments.Add(new NbtInt("not_a_real_enchantment_" + i, 1));
        var encoded = Encode(Item("STICK", new NbtCompound("ExtraAttributes") { enchantments }));
        service.GetAuctionsFromNbt(encoded); // warm up
        using var activity = source.StartActivity("test");
        var before = GC.GetAllocatedBytesForCurrentThread();

        var result = service.GetAuctionsFromNbt(encoded);

        result[0].auction.Enchantments.Should().HaveCount(1000);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(8_000_000);
        EventTextLength(activity).Should().BeLessThan(2_000);
    }

    [Test]
    public void VeryLongShardNamesAreNotFuzzyMatched()
    {
        var name = new string('a', 32_700);
        ModDescriptionService.TryGetShardTagFromName(name, out _); // warm up
        var before = GC.GetAllocatedBytesForCurrentThread();

        var found = ModDescriptionService.TryGetShardTagFromName(name, out var tag);

        found.Should().BeFalse();
        tag.Should().BeNull();
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(1_000_000);
    }

    [Test]
    public void ShardNameJustWithinTheLongestKeyStillMatchesFuzzy()
    {
        ModDescriptionService.TryGetShardTagFromName("§aAnts Shard", out var tag).Should().BeTrue();
        tag.Should().StartWith("SHARD_");
    }

    private static string PetJson(int length)
    {
        const string template = "{\"type\":\"DRAGON\",\"tier\":\"LEGENDARY\",\"exp\":1.2E7,\"heldItem\":\"PET_ITEM_X\",\"pad\":\"\"}";
        return template.Replace("\"pad\":\"\"", "\"pad\":\"" + new string('p', length - template.Length) + "\"");
    }

    private static NbtCompound Pet(string petInfo) => Item("PET", new NbtCompound("ExtraAttributes") { new NbtString("petInfo", petInfo) });

    [Test]
    public void NormalPetKeepsTagTierExpAndHeldItem()
    {
        var result = service.GetAuctionsFromNbt(Encode(Pet(PetJson(300))));

        var pet = result.Single().auction;
        pet.Tag.Should().Be("PET_DRAGON");
        pet.Tier.Should().Be(Tier.LEGENDARY);
        pet.FlatenedNBT["exp"].Should().Be("12000000");
        pet.FlatenedNBT["heldItem"].Should().Be("PET_ITEM_X");
    }

    [Test]
    public void PetInfoAtTheLimitIsParsedAndOneLongerStaysRawWithoutErrors()
    {
        var atLimit = service.GetAuctionsFromNbt(Encode(Pet(PetJson(NBT.MaxParsedPetInfoLength)))).Single().auction;
        var above = service.GetAuctionsFromNbt(Encode(Pet(PetJson(NBT.MaxParsedPetInfoLength + 1)))).Single().auction;

        atLimit.FlatenedNBT.Should().ContainKey("heldItem").And.NotContainKey("petInfo");
        above.FlatenedNBT.Should().ContainKey("petInfo").And.NotContainKey("heldItem");
        above.Tag.Should().Be("PET_DRAGON");
        logger.Entries.Should().BeEmpty();
    }

    [Test]
    public void InventoryToItemsParsesPetInfoUpToTheLimitOnly()
    {
        var items = new[] { Pet(PetJson(NBT.MaxParsedPetInfoLength)), Pet(PetJson(NBT.MaxParsedPetInfoLength + 1)) };
        var encoded = Encode(items);
        var data = new Coflnet.Sky.Api.Models.Mod.InventoryData { FullInventoryNbt = encoded, ChestName = "x" };

        var result = service.InventoryToItems(data, service.GetAuctionsFromNbt(encoded));

        result[0].ExtraAttributes["petInfo"].Should().BeOfType<Dictionary<string, object>>();
        result[1].ExtraAttributes["petInfo"].Should().BeOfType<string>();
        logger.Entries.Should().BeEmpty();
    }

    [Test]
    public void TwoThousandItemsWithBrokenNamesAndPetInfoPrintALimitedAmount()
    {
        var broken = Enumerable.Range(0, 2000).Select(_ =>
        {
            var item = Item("PET", new NbtCompound("ExtraAttributes") { new NbtString("petInfo", "x"), new NbtString("modifier", "zz") });
            ((NbtCompound)((NbtCompound)item["tag"])["display"])["Name"] = new NbtString("Name", "{x");
            return item;
        }).ToArray();
        var console = new StringWriter();
        Console.SetOut(console);

        var result = service.GetAuctionsFromNbt(Encode(broken));

        result.Should().HaveCount(2000);
        console.ToString().Length.Should().BeLessThan(30_000);
        console.ToString().Should().NotContain("   at ");
        logger.Entries.Count(e => e.Level == LogLevel.Error).Should().BeLessThanOrEqualTo(1);
    }

    [Test]
    public void NinetyRealisticPetsAreAllParsed()
    {
        var items = Enumerable.Range(0, 90).Select(_ => Pet(PetJson(352))).ToArray();
        var encoded = Encode(items);
        var data = new Coflnet.Sky.Api.Models.Mod.InventoryData { FullInventoryNbt = encoded, ChestName = "x" };

        var result = service.InventoryToItems(data, service.GetAuctionsFromNbt(encoded));

        result.Should().OnlyContain(i => i.ExtraAttributes["petInfo"] is Dictionary<string, object>);
    }

    [Test]
    public void ParsedPetInfoIsLimitedPerCallAndLaterItemsKeepTheRawString()
    {
        var length = NBT.MaxParsedPetInfoLength;
        var fit = ModDescriptionService.MaxParsedPetInfoCharsPerCall / length;
        var items = Enumerable.Range(0, fit + 10).Select(_ => Pet(PetJson(length))).ToArray();
        var encoded = Encode(items);
        var data = new Coflnet.Sky.Api.Models.Mod.InventoryData { FullInventoryNbt = encoded, ChestName = "x" };

        var result = service.InventoryToItems(data, service.GetAuctionsFromNbt(encoded));

        result.Take(fit).Should().OnlyContain(i => i.ExtraAttributes["petInfo"] is Dictionary<string, object>);
        result.Skip(fit).Should().OnlyContain(i => i.ExtraAttributes["petInfo"] is string);
        result.Skip(fit).Should().OnlyContain(i => i.Tag == "PET_DRAGON");
        logger.Entries.Should().BeEmpty();
    }

    /// <summary>Pet whose petInfo has many short keys, every key becomes a flattened entry.</summary>
    private static NbtCompound ManyKeyPet() => Pet("{" + string.Join(",", Enumerable.Range(0, 500).Select(k => $"\"{k}\":0")) + "}");

    [Test]
    public void FlattenedEntriesCountAgainstThePayloadLimit()
    {
        var fits = Encode(Enumerable.Range(0, 150).Select(_ => ManyKeyPet()).ToArray());
        var tooMany = Encode(Enumerable.Range(0, 1000).Select(_ => ManyKeyPet()).ToArray());

        service.GetAuctionsFromNbt(fits).Should().HaveCount(150);
        var parse = () => service.GetAuctionsFromNbt(tooMany);

        parse.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
        logger.Entries.Should().BeEmpty();
    }
}
