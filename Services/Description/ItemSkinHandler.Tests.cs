using System;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Items.Client.Api;
using fNbt.Tags;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Services;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member

public class ItemSkinHandlerTests
{
    private static NbtCompound WithDisplayName(string rawName, params NbtTag[] extraRootTags)
    {
        var display = new NbtCompound("display") { new NbtString("Name", rawName) };
        var tagCompound = new NbtCompound("tag") { display };
        var root = new NbtCompound(string.Empty) { tagCompound };
        foreach (var extra in extraRootTags)
            root.Add(extra);
        return root;
    }

    // Regression: the mod sends item NBT (incl. bazaar order screens) to StoreIfNeeded, which used
    // to only ever forward the resolved icon url and dropped the item's display name entirely -
    // items like FACTION_RABBIT_MOCKTAIL therefore never got a real name in SkyItems.
    [Test]
    public async Task StoreIfNeededSendsDisplayNameAlongsideResolvedIcon()
    {
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["FACTION_RABBIT_MOCKTAIL"]);

        var compound = WithDisplayName("§aFaction Rabbit Mocktail", new NbtString("id", "minecraft:stone"));
        handler.StoreIfNeeded("FACTION_RABBIT_MOCKTAIL", compound);

        var call = await AwaitCall(called);
        Assert.Multiple(() =>
        {
            Assert.That(call.tag, Is.EqualTo("FACTION_RABBIT_MOCKTAIL"));
            Assert.That(call.texture, Is.EqualTo("https://sky.coflnet.com/static/icon/STONE"));
            Assert.That(call.name, Is.EqualTo("§aFaction Rabbit Mocktail"));
        });
    }

    // Regression: previously, an item with no resolvable icon at all (no skull texture, no usable
    // "id" tag) returned without sending anything - even when the NBT did carry a real display
    // name. Now the name alone is still forwarded so SkyItems can fill in a missing/tag-like name.
    [Test]
    public async Task StoreIfNeededStillSendsNameWhenNoIconCanBeResolved()
    {
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["FACTION_RABBIT_CHASM"]);

        // deliberately no "id" tag at all, and no SkullOwner/profile texture data
        var compound = WithDisplayName("§aFaction Rabbit Chasm");
        handler.StoreIfNeeded("FACTION_RABBIT_CHASM", compound);

        var call = await AwaitCall(called);
        Assert.Multiple(() =>
        {
            Assert.That(call.tag, Is.EqualTo("FACTION_RABBIT_CHASM"));
            Assert.That(call.texture, Is.Null);
            Assert.That(call.name, Is.EqualTo("§aFaction Rabbit Chasm"));
        });
    }

    [Test]
    public async Task NativeDisplayNameUsesSharedDecoder()
    {
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["STICK"]);
        var name = new NbtCompound("minecraft:custom_name") { new NbtString("text", "Test Stick") };
        var item = new NbtCompound("") { new NbtCompound("components") { name } };

        await handler.TryStore("STICK", item);

        Assert.That((await AwaitCall(called)).name, Is.EqualTo(NBT.GetName(item)));
    }

    private static NbtCompound WithTexture(string rawName) => WithDisplayName(rawName, new NbtString("id", "minecraft:stone"));

    private static NbtCompound WithLore(NbtCompound item, params string[] lines)
    {
        item.Get<NbtCompound>("tag").Get<NbtCompound>("display")
            .Add(new NbtList("Lore", Array.ConvertAll(lines, line => new NbtString(line))));
        return item;
    }

    // PlayerState MenuSample, "(3/#) Previous Fire Sales" and "(1/#)" (Barkshatter), 2026-12-14.
    [TestCase("PET_SKIN_HEDGEHOG_STRAWBERRY", "Strawberry Hedgehog Skin", "Consumed on use")]
    [TestCase("SHARK_SCALE_HOODIE_SEAL", "Seal Hoodie Skin", "Combinable in Anvil")]
    [TestCase("UNIQUE_RUNE_AXE_RAINBOW", "§6◆ Fading §cR§6a§ei§an§bb§9o§dw§6 Rune III", "Requires level 0")]
    [TestCase("JERRY_NEW_YEAR_26", "A Very Jerry New Year 2026", "")]
    [TestCase("UNIQUE_RUNE_CROWNED", "◆ Crowned Rune III", "")]
    [TestCase("UNIQUE_RUNE_AXE_SHATTER", "◆ Barkshatter Rune III", "Requires level 0")]
    public async Task PreviousFireSalesForwardFormattedNameAfterHeading(string tag, string name, string detail)
    {
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([tag]);
        var compound = WithLore(WithDisplayName("EXCLUSIVE ITEM"), "Fire Sale", "", name, detail);

        Assert.That(handler.TryStore(tag, compound), Is.Not.Null);
        Assert.That((await AwaitCall(called)).name, Is.EqualTo(name));
    }

    // Same MenuSample layout with the display name or name line split into JSON components.
    [TestCase("""{"text":"Exclusive Item"}""", "Strawberry Hedgehog Skin")]
    [TestCase("""{"text":"upCO","extra":[{"color":"gold","text":"ming Sale"}]}""", "Strawberry Hedgehog Skin")]
    [TestCase(" §6Fi§LRE sALE§r ", "Strawberry Hedgehog Skin")]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Strawberry ","extra":[{"text":"Hedgehog Skin"}]}""")]
    [TestCase("""{"text":"EXCLUSIVE ","extra":[{"text":"ITEM"}]}""", "Strawberry Hedgehog Skin")]
    [TestCase("""{"text":"EXCLUSIVE ","extra":["ITEM"]}""", "Strawberry Hedgehog Skin")]
    [TestCase("""{"text":"Strawberry ","extra":[{"text":"Hedgehog","extra":[" Skin"]}]}""", "Consumed on use")]
    [TestCase("§6Fire Sale", "Strawberry Hedgehog Skin")]
    public async Task SaleComponentsForwardTheWholeName(string display, string line)
    {
        const string tag = "PET_SKIN_HEDGEHOG_STRAWBERRY";
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([tag]);
        var components = new NbtCompound("components")
        {
            new NbtString("minecraft:custom_name", display),
            new NbtList("minecraft:lore", new[] { new NbtString("Fire Sale"), new NbtString(""), new NbtString(line) })
        };

        Assert.That(handler.TryStore(tag, new NbtCompound("") { components }), Is.Not.Null);
        Assert.That((await AwaitCall(called)).name, Is.EqualTo("Strawberry Hedgehog Skin"));
    }

    [TestCase("""{"text":"Fire Sale"}""", """{"text":""}""")]
    [TestCase("""{"color":"gold","text":"fi§LRE Sale"}""", """{"bold":true,"text":" "}""")]
    public async Task LegacySaleLoreSkipsJsonHeadingAndBlankLine(string heading, string blank)
    {
        const string tag = "PET_SKIN_HEDGEHOG_STRAWBERRY";
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([tag]);
        var compound = WithLore(WithDisplayName("EXCLUSIVE ITEM"), heading, blank,
            """{"text":"","extra":[{"text":"Strawberry Hedgehog Skin"}]}""");

        Assert.That(handler.TryStore(tag, compound), Is.Not.Null);
        Assert.That((await AwaitCall(called)).name, Is.EqualTo("Strawberry Hedgehog Skin"));
    }

    [Test]
    public void ExcessiveJsonDoesNotClaimTheName()
    {
        const string tag = "PET_SKIN_HEDGEHOG_STRAWBERRY";
        var handler = new ItemSkinHandler(new Mock<IItemsApi>().Object);
        handler.ApplyNoIconList([tag]);
        var nested = """{"text":"Strawberry Hedgehog Skin"}""";
        for (var i = 0; i < 10; i++)
            nested = """{"text":"","extra":[""" + nested + "]}";

        Assert.That(handler.TryStore(tag, WithDisplayName(nested)), Is.Null);
        Assert.That(handler.TryStore(tag, WithDisplayName("""{"text":"Skin"}""" + new string(' ', 4096))), Is.Null);
    }

    [TestCase("Fire Sale", "Loading...", null)]
    [TestCase("§6Fire Sale", "Loading...", null)]
    [TestCase("§c!unavailable", null, null)]
    [TestCase("""{"text":""", null, null)]
    [TestCase("""[{"text":"!unavailable"}]""", null, null)]
    [TestCase("""{"text":"Sled","text":"Penguin Skin"}""", null, null)]
    // SkyItems #35 preserves these prefixes on receipt. Both display and lore must send them intact.
    [TestCase("""{"text":"Pretty ","extra":[{"text":"Rabbit Skin"}]}""", null, "Pretty Rabbit Skin", "PET_SKIN_RABBIT")]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Fortified ","extra":[{"text":"Silverfish Skin"}]}""", "Fortified Silverfish Skin", "PET_SKIN_SILVERFISH")]
    [TestCase("EXCLUSIVE ITEM", """{"extra":["Sled ",{"text":"Penguin Skin"}]}""", "Sled Penguin Skin")]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Sled Penguin","extra":[null]}""", null)]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Sled Penguin","extra":[{"text":""", null)]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Sled ","extra":[{"translate":"missing"},{"text":"Penguin Skin"}]}""", null)]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Sled ","extra":["Penguin Skin"]}""", "Sled Penguin Skin")]
    [TestCase("EXCLUSIVE ITEM", """{"text":"Sled ","extra":[{"color":"gold","text":"Penguin Skin"}]}""", "Sled §6Penguin Skin")]
    [TestCase("§c§lUPCOMING SALE", "§6Sled Penguin Skin", "§6Sled Penguin Skin")]
    [TestCase(" §eExclu§Asive ITEM ", "§6Sled Penguin Skin", "§6Sled Penguin Skin")]
    [TestCase("upcoming §Csale", null, null)]
    [TestCase("UPCOMING SALE", "§6Fire Sale", null)]
    [TestCase("UPCOMING SALE", null, null)]
    [TestCase("UPCOMING SALE", "§eUPCOMING SALE", null)]
    [TestCase("UPCOMING SALE", "Ex§bclusive Item", null, "TEST_EXCLUSIVE")]
    [TestCase("EXCLUSIVE ITEM", "upcoming §aSale", null, "TEST_SALE")]
    [TestCase("§eEXCLUSIVE ITEM", null, null)]
    [TestCase("UPCOMING SALE", "§7Consumed on use", null)]
    [TestCase("UPCOMING SALE", "§7Pet skins change the look and", null)]
    [TestCase("UPCOMING SALE", "Unrelated Skin", null)]
    [TestCase("UPCOMING SALE", """{"text":"Sled Penguin Skin"}""", null)]
    [TestCase("§aPenguin", "§7Some lore", "§aPenguin")]
    public async Task SalePlaceholdersOnlyForwardPlausibleNamesWithTexture(string displayName, string firstLine,
        string expectedName, string tag = "PET_SKIN_PENGUIN_SLED")
    {
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([tag]);
        var compound = WithTexture(displayName);
        if (firstLine != null)
            WithLore(compound, "§r  ", firstLine, "§7Sale starts soon", "§7Penguin");

        await handler.TryStore(tag, compound);

        var call = await AwaitCall(called);
        Assert.That(call.texture, Is.Not.Null);
        Assert.That(call.name, Is.EqualTo(expectedName));
    }

    [TestCase("§cUPCOMING SALE")]
    [TestCase("§cExclu§rsive Item")]
    [TestCase("§6Fire Sale")]
    [TestCase("§r  ")]
    public async Task EmptySightingLeavesNameClaimForNextSaleSighting(string emptyDisplay)
    {
        const string tag = "PET_SKIN_PENGUIN_SLED";
        var (itemsApi, called) = SetupCapturingApi();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([tag]);

        await (handler.TryStore(tag, WithDisplayName(emptyDisplay)) ?? Task.CompletedTask);
        VerifyPushes(itemsApi, tag, 0);

        var compound = WithLore(WithDisplayName("§cUPCOMING SALE"), "§6Fire Sale", "§r ", "§6Sled Penguin Skin");
        await (handler.TryStore(tag, compound) ?? Task.CompletedTask);

        VerifyPushes(itemsApi, tag, 1);
        Assert.That((await AwaitCall(called)).name, Is.EqualTo("§6Sled Penguin Skin"));
    }

    private static void VerifyPushes(Mock<IItemsApi> api, string tag, int times) =>
        api.Verify(a => a.ItemItemTagTexturePostAsync(
            tag, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(times));

    private static void VerifyTexturePushes(Mock<IItemsApi> api, string tag, int times) =>
        api.Verify(a => a.ItemItemTagTexturePostAsync(
            tag, It.IsNotNull<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(times));

    // Regression: a tag was flagged done after its first push for the whole process lifetime, even when
    // the push failed or carried no icon, so a new item never got its icon after a bad first sighting.
    [Test]
    public async Task TagIsPushedAgainAfterRefreshWhenFirstPushFailed()
    {
        var itemsApi = new Mock<IItemsApi>();
        itemsApi.SetupSequence(a => a.ItemItemTagTexturePostAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SkyItems unavailable"))
            .Returns(Task.CompletedTask);
        var handler = new ItemSkinHandler(itemsApi.Object);
        var compound = WithTexture("Skeletor Shard");

        handler.ApplyNoIconList(["SHARD_SKELETOR"]);
        await handler.TryStore("SHARD_SKELETOR", compound);
        Assert.That(handler.TryStore("SHARD_SKELETOR", compound), Is.Null); // bounded: no second attempt before the next refresh
        handler.ApplyNoIconList(["SHARD_SKELETOR"]); // next refresh still lists it
        await handler.TryStore("SHARD_SKELETOR", compound);

        VerifyPushes(itemsApi, "SHARD_SKELETOR", 2);
    }

    [Test]
    public void RefreshDropsTagsThatAreNoLongerListed()
    {
        var handler = new ItemSkinHandler(new Mock<IItemsApi>().Object);
        handler.ApplyNoIconList(["A", "B"]);
        handler.ApplyNoIconList(["B"]);

        Assert.That(handler.TryStore("A", WithTexture("§aA")), Is.Null);
        Assert.That(handler.TryStore("B", WithTexture("§aB")), Is.Not.Null);
    }

    [Test]
    public async Task FailedRefreshKeepsPreviousList()
    {
        var itemsApi = new Mock<IItemsApi>();
        itemsApi.Setup(a => a.ItemsNoiconGetWithHttpInfoAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SkyItems unavailable"));
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["SHARD_SKELETOR"]);

        await handler.RefreshAsync();

        Assert.That(handler.TryStore("SHARD_SKELETOR", WithTexture("Skeletor Shard")), Is.Not.Null);
    }

    [Test]
    public async Task ConcurrentUploadsOfOneTagPushOnlyOnce()
    {
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["SHARD_SKELETOR"]);
        var compound = WithTexture("Skeletor Shard");
        var claims = new System.Collections.Concurrent.ConcurrentBag<Task>();

        Parallel.For(0, 64, _ =>
        {
            var task = handler.TryStore("SHARD_SKELETOR", compound);
            if (task != null)
                claims.Add(task);
        });
        await Task.WhenAll(claims);

        Assert.That(claims, Has.Count.EqualTo(1));
        VerifyPushes(itemsApi, "SHARD_SKELETOR", 1);
    }

    [Test]
    public async Task TextureSightingFollowsAnEarlierNameOnlySighting()
    {
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["X"]);
        var nameOnly = WithDisplayName("§aX");

        await handler.TryStore("X", nameOnly);
        Assert.That(handler.TryStore("X", nameOnly), Is.Null); // second name-only sighting does nothing
        await handler.TryStore("X", WithTexture("§aX"));
        Assert.That(handler.TryStore("X", WithTexture("§aX")), Is.Null); // second texture sighting does nothing
        Assert.That(handler.TryStore("X", nameOnly), Is.Null);

        VerifyPushes(itemsApi, "X", 2);
        VerifyTexturePushes(itemsApi, "X", 1);
    }

    // Regression: a shard name within Levenshtein distance 2 of a known shard resolved to that other
    // shard's tag, so its texture could be stored for the wrong item.
    [Test]
    public async Task FuzzyShardNameMatchDoesNotPushAnIcon()
    {
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["SHARD_ANT"]);
        var compound = WithTexture("§aAnts Shard");
        Assert.That(ModDescriptionService.TryGetShardTagFromName("§aAnts Shard", out var fuzzy), Is.True);
        Assert.That(fuzzy, Is.EqualTo("SHARD_ANT"));

        Assert.That(handler.TryStore("ATTRIBUTE_SHARD", compound), Is.Null);
        var first = handler.TryStore("SHARD_ANT", compound); // tag as parsed from the same fuzzy name
        Assert.That(first, Is.Not.Null.And.Property("IsCompleted").True); // claimed, nothing sent
        Assert.That(handler.TryStore("SHARD_ANT", compound), Is.Null); // no repeated fuzzy work in this interval
        VerifyPushes(itemsApi, "SHARD_ANT", 0);

        // retried after the next refresh
        handler.ApplyNoIconList(["SHARD_ANT"]);
        await handler.TryStore("SHARD_ANT", WithTexture("§aAnt Shard"));
        VerifyPushes(itemsApi, "SHARD_ANT", 1);
    }

    [TestCase("Lapis ", true, true)]
    [TestCase("Lapis ", true, false)]
    [TestCase("Lapi ", false, true)]
    [TestCase("Lapi ", false, false)]
    public async Task SplitShardNameDoesNotPostToMismatchedTag(string prefix, bool exact, bool withTexture)
    {
        const string parsedTag = "SHARD_SKELETOR";
        const string decodedTag = "SHARD_LAPIS_SKELETON";
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList([parsedTag, decodedTag]);
        var compound = new NbtCompound("")
        {
            new NbtString("id", withTexture ? "minecraft:stone" : "minecraft:player_head"),
            new NbtCompound("components")
            {
                new NbtString("minecraft:custom_name", $$"""{"text":"{{prefix}}","extra":[{"text":"Skeleton Shard"}]}"""),
                new NbtCompound("minecraft:custom_data") { new NbtString("id", "ATTRIBUTE_SHARD") }
            }
        };

        Assert.That(ModDescriptionService.TryGetShardTagFromName(NBT.GetName(compound), out var tag), Is.True);
        Assert.That(tag, Is.EqualTo(parsedTag));
        Assert.That(ModDescriptionService.TryGetExactShardTagFromName(prefix + "Skeleton Shard", out _), Is.EqualTo(exact));
        Assert.That(ModDescriptionService.TryGetShardTagFromName(prefix + "Skeleton Shard", out var resolvedTag), Is.True);
        Assert.That(resolvedTag, Is.EqualTo(decodedTag));

        await (handler.TryStore(tag, compound) ?? Task.CompletedTask);

        VerifyPushes(itemsApi, parsedTag, 0);
        VerifyPushes(itemsApi, decodedTag, 0);
    }

    [Test]
    public async Task NullDisplayNameDoesNotThrowAndStillPushesRealShardTag()
    {
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        handler.ApplyNoIconList(["SHARD_FLORA"]);
        var noName = new NbtCompound(string.Empty) { new NbtString("id", "minecraft:stone") };

        Assert.That(handler.TryStore("ATTRIBUTE_SHARD", noName), Is.Null);
        await handler.TryStore("SHARD_FLORA", noName);

        VerifyPushes(itemsApi, "SHARD_FLORA", 1);
    }

    [Test]
    public async Task ExactBazaarShardNamePushesAnIcon()
    {
        var itemsApi = new Mock<IItemsApi>();
        var handler = new ItemSkinHandler(itemsApi.Object);
        try
        {
            ModDescriptionService.UpdateBazaarShardTags(["SHARD_FUTURE_CREATURE"]);
            handler.ApplyNoIconList(["SHARD_FUTURE_CREATURE"]);

            await handler.TryStore("ATTRIBUTE_SHARD", WithTexture("§aFuture Creature Shard"));

            VerifyPushes(itemsApi, "SHARD_FUTURE_CREATURE", 1);
        }
        finally
        {
            ModDescriptionService.UpdateBazaarShardTags([]);
        }
    }

    private static (Mock<IItemsApi> api, TaskCompletionSource<(string tag, string texture, string name)> called) SetupCapturingApi()
    {
        var tcs = new TaskCompletionSource<(string, string, string)>();
        var itemsApi = new Mock<IItemsApi>();
        itemsApi.Setup(a => a.ItemItemTagTexturePostAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, int, CancellationToken>((tag, texture, name, _, _) => tcs.TrySetResult((tag, texture, name)))
            .Returns(Task.CompletedTask);
        return (itemsApi, tcs);
    }

    private static async Task<(string tag, string texture, string name)> AwaitCall(TaskCompletionSource<(string, string, string)> tcs)
    {
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(2000));
        Assert.That(completed, Is.EqualTo(tcs.Task), "ItemItemTagTexturePostAsync was never called");
        return await tcs.Task;
    }
}
