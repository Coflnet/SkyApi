using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using System.IO;
using AwesomeAssertions;
using Coflnet.Sky.Api.Models.Netowrth;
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

namespace SkyApi.Services;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class NetworthServiceTests
{
    private const long Unlimited = long.MaxValue / 4;
    private NetworthService service;
    private Mock<ISniperClient> sniper;
    private ModDescriptionService descriptions;

    [SetUp]
    public void Setup()
    {
        var settingsService = new SettingsService(new Mock<IConfiguration>().Object, Mock.Of<ILogger<SettingsService>>(), new Mock<ISettingsApi>().Object);
        var playerNameApi = new PlayerNameApi(new Mock<ISynchronousClient>().Object, new Mock<IAsynchronousClient>().Object, new Mock<IReadableConfiguration>().Object);
        var playerNameService = new PlayerNameService(playerNameApi, Mock.Of<ILogger<PlayerNameService>>());
        DiHandler.OverrideService<SettingsService, SettingsService>(settingsService);
        sniper = new Mock<ISniperClient>();
        sniper.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()))
            .ReturnsAsync((IEnumerable<SaveAuction> auctions, bool _) => auctions.Select(_ => (Coflnet.Sky.Sniper.Client.Model.PriceEstimate)null).ToList());
        descriptions = new ModDescriptionService(new Mock<ICraftsApi>().Object, settingsService, Mock.Of<IdConverter>(), Mock.Of<IServiceScopeFactory>(),
            Mock.Of<BazaarApi>(), playerNameService, Mock.Of<ILogger<ModDescriptionService>>(), Mock.Of<IConfiguration>(), new Mock<IStateUpdateService>().Object,
            sniper.Object, new ItemSkinHandler(new Mock<IItemsApi>().Object), new(null, null, null), null, null, null, null, null,
            instanceSettings: new Mock<IInstanceSettingsClient>().Object);
        service = new NetworthService(descriptions);
    }

    private static NbtCompound Item(string id, NbtTag extra = null)
    {
        var attributes = new NbtCompound("ExtraAttributes") { new NbtString("id", id) };
        if (extra != null)
            attributes.Add(extra);
        return new NbtCompound
        {
            new NbtString("id", "minecraft:diamond_hoe"), new NbtByte("Count", 1),
            new NbtCompound("tag") { attributes, new NbtCompound("display") { new NbtString("Name", "item") } }
        };
    }

    /// <summary>Valid inventory with one item and <paramref name="paddingTags"/> additional primitive tags.</summary>
    private static string Inventory(int paddingTags = 0, NbtCompound item = null)
    {
        var root = new NbtCompound("") { new NbtList("i", new[] { item ?? Item("STICK") }) };
        if (paddingTags > 0)
        {
            var padding = new NbtList("pad", NbtTagType.Byte);
            for (var i = 0; i < paddingTags; i++)
                padding.Add(new NbtByte(1));
            root.Add(padding);
        }
        using var stream = new MemoryStream();
        new NbtFile(root).SaveToStream(stream, NbtCompression.GZip);
        return Convert.ToBase64String(stream.ToArray());
    }

    private static long TagsOf(string base64)
    {
        var budget = new NbtReadBudget(Unlimited, Unlimited);
        NBT.File(Convert.FromBase64String(base64), budget);
        return Unlimited - budget.RemainingTags;
    }

    /// <summary>The first five inventories use the fixed slots, further ones become backpacks.</summary>
    private static Member MemberWithInventories(string data, int count)
    {
        var inventory = new Inventory
        {
            ender_chest_contents = count > 0 ? new() { data = data } : null,
            inv_armor = count > 1 ? new() { data = data } : null,
            wardrobe_contents = count > 2 ? new() { data = data } : null,
            equipment_contents = count > 3 ? new() { data = data } : null,
            personal_vault_contents = count > 4 ? new() { data = data } : null,
            backpack_contents = Enumerable.Range(5, Math.Max(0, count - 5)).ToDictionary(i => i.ToString(), _ => new InventoryElem { data = data })
        };
        return new Member { inventory = inventory };
    }

    private static Profile ProfileWith(string data, int members, int inventoriesPerMember) => new()
    {
        members = Enumerable.Range(0, members).ToDictionary(i => "member" + i, _ => MemberWithInventories(data, inventoriesPerMember))
    };

    /// <summary>Inventory with only empty slots, which count as item slots.</summary>
    private static string EmptySlots(int slots)
    {
        var items = new NbtList("i", NbtTagType.Compound);
        for (var i = 0; i < slots; i++)
            items.Add(new NbtCompound());
        using var stream = new MemoryStream();
        new NbtFile(new NbtCompound("") { items }).SaveToStream(stream, NbtCompression.GZip);
        return Convert.ToBase64String(stream.ToArray());
    }

    [Test]
    public async Task CountsCurrentProfileStorageOnceAlongsideWornGear()
    {
        string Slot(string id, NbtTag extra = null) => Newtonsoft.Json.JsonConvert.SerializeObject(new { type = 0, data = Inventory(item: Item(id, extra)) });
        var contents = new NbtByteArray("backpack_data", Convert.FromBase64String(Inventory(item: Item("DIAMOND"))));
        var member = Newtonsoft.Json.JsonConvert.DeserializeObject<Member>($$$"""
            {
              "inventory": {
                "inv_contents": {{{Slot("PICKAXE")}}},
                "inv_armor": {{{Slot("HELMET")}}},
                "equipment_contents": {{{Slot("BELT")}}},
                "bag_contents": { "sacks_bag": {{{Slot("MINING_SACK")}}} },
                "backpack_icons": { "0": {{{Slot("JUMBO_BACKPACK", contents)}}} },
                "backpack_contents": { "0": {{{Slot("DIAMOND")}}} }
              },
              "rift": { "inventory": { "inv_contents": {{{Slot("RIFT_SWORD")}}} } },
              "shards": { "owned": [{ "type": "PEST", "amount_owned": 3, "captured": 51 }] },
              "shared_inventory": { "carnival_mask_inventory_contents": {{{Slot("MASK")}}} },
              "loadout": {
                "armor": { "1": { "id": 1 }, "2": { "id": 2, "BOOTS": {{{Slot("BOOTS")}}} }, "equipped_set": 1 },
                "equipment": { "1": { "id": 1, "EQUIPMENT_SLOT_1": {{{Slot("NECKLACE")}}} }, "equipped_set": 2 },
                "loadouts": { "1": { "armor_set_id": 2, "equipment_set_id": 1 } }
              }
            }
            """);

        var items = service.GetItemsInInventories(member);
        items.Select(i => i.auction.Tag).Should().BeEquivalentTo(new[] { "PICKAXE", "HELMET", "BELT", "MINING_SACK",
            "JUMBO_BACKPACK", "DIAMOND", "RIFT_SWORD", "MASK", "BOOTS", "NECKLACE" });
        sniper.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()))
            .ReturnsAsync((IEnumerable<SaveAuction> auctions, bool _) => auctions.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate { Median = 10 }).ToList());
        var profile = new Profile { members = new() { ["player"] = member } };
        var unpriced = await service.GetNetworth(profile);
        unpriced.Member["player"].ValuePerCategory.Should().NotContainKey("shards");
        descriptions.DeserializedCache.ItemPrices["SHARD_PEST"] = 20;
        var result = await service.GetNetworth(profile);
        result.Member["player"].ValuePerCategory["shards"].Should().Be(60);
        result.FullValue.Should().Be(160);
    }

    [Test]
    public void ExcludesTheSkyBlockMenuFromInventoryValue()
    {
        var member = new Member { inventory = new() { inv_contents = new() { data = Inventory(item: Item("SKYBLOCK_MENU")) } } };
        service.GetItemsInInventories(member).Should().BeEmpty();
    }

    [Test]
    public void LoadoutSlotsShareTheInventoryBudget()
    {
        var data = Inventory();
        var member = Newtonsoft.Json.JsonConvert.DeserializeObject<Member>($$$"""
            { "inventory": { "inv_contents": { "data": "{{{data}}}" } },
              "loadout": { "armor": { "1": { "HELMET": { "data": "{{{data}}}" } } } } }
            """);
        var read = () => service.GetItemsInInventories(member, new NbtReadBudget(Unlimited, TagsOf(data)));
        read.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void SharedBudgetStopsSeveralIndividuallyValidInventories()
    {
        var data = Inventory();
        var perInventory = TagsOf(data);

        service.GetItemsInInventories(MemberWithInventories(data, 3), new NbtReadBudget(Unlimited, perInventory * 3));
        var exceeded = () => service.GetItemsInInventories(MemberWithInventories(data, 3), new NbtReadBudget(Unlimited, perInventory * 3 - 1));

        exceeded.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void SharedBudgetSpansMembers()
    {
        var data = Inventory();
        var budget = new NbtReadBudget(Unlimited, TagsOf(data) * 3);
        service.GetItemsInInventories(MemberWithInventories(data, 2), budget);

        var secondMember = () => service.GetItemsInInventories(MemberWithInventories(data, 2), budget);

        secondMember.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void NestedBackpackDataCountsAgainstTheBudget()
    {
        var backpackItems = Inventory(paddingTags: 500);
        var backpack = Item("GREATER_BACKPACK", new NbtByteArray("backpack_data", Convert.FromBase64String(backpackItems)));
        var outer = Inventory(item: backpack);
        var measure = new NbtReadBudget(Unlimited, Unlimited);
        service.GetItemsInInventories(MemberWithInventories(outer, 1), measure);
        var total = Unlimited - measure.RemainingTags;
        total.Should().BeGreaterThan(TagsOf(outer) + TagsOf(backpackItems) - 1);

        service.GetItemsInInventories(MemberWithInventories(outer, 1), new NbtReadBudget(Unlimited, total));
        var exceeded = () => service.GetItemsInInventories(MemberWithInventories(outer, 1), new NbtReadBudget(Unlimited, total - 1));

        exceeded.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    private const int PaddingNearTheLimit = NbtReadBudget.MaxTagsPerPayload - 10_000;

    [Test]
    public async Task GetNetworthSharesTheTagBudgetAcrossMembers()
    {
        var data = Inventory(PaddingNearTheLimit);
        var perMember = 4;
        (TagsOf(data) * perMember).Should().BeLessThan(NetworthService.MaxNbtTagsPerRequest);
        (TagsOf(data) * perMember * 2).Should().BeGreaterThan(NetworthService.MaxNbtTagsPerRequest);

        var alone = async () => await service.GetNetworth(ProfileWith(data, 1, perMember));
        var together = async () => await service.GetNetworth(ProfileWith(data, 2, perMember));

        await alone.Should().NotThrowAsync();
        (await together.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public async Task GetNetworthSharesTheItemSlotBudgetAcrossMembers()
    {
        var slots = NbtReadBudget.MaxItemsPerPayload - 100;
        var data = EmptySlots(slots);
        var perMember = 3;
        (slots * perMember).Should().BeLessThan((int)NetworthService.MaxItemSlotsPerRequest);
        (slots * perMember * 4).Should().BeGreaterThan((int)NetworthService.MaxItemSlotsPerRequest);

        var alone = async () => await service.GetNetworth(ProfileWith(data, 1, perMember));
        var together = async () => await service.GetNetworth(ProfileWith(data, 4, perMember));

        await alone.Should().NotThrowAsync();
        (await together.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public async Task GetNetworthCountsFlattenedEntriesAcrossPayloads()
    {
        var keys = string.Join(",", Enumerable.Range(0, 525).Select(k => $"\"{k}\":0"));
        var pet = Item("PET", new NbtString("petInfo", "{" + keys + "}"));
        var payload = EncodePets(150, pet);
        var perPayload = 150 * 525;
        perPayload.Should().BeLessThan(NbtReadBudget.MaxTagsPerPayload);
        (perPayload * 8).Should().BeGreaterThan((int)NetworthService.MaxNbtTagsPerRequest);

        var alone = async () => await service.GetNetworth(ProfileWith(payload, 1, 4));
        var together = async () => await service.GetNetworth(ProfileWith(payload, 2, 4));

        await alone.Should().NotThrowAsync();
        (await together.Should().ThrowAsync<CoflnetException>()).Which.Slug.Should().Be("nbt_too_large");
    }

    private static string EncodePets(int count, NbtCompound template)
    {
        var items = new NbtList("i", NbtTagType.Compound);
        for (var i = 0; i < count; i++)
            items.Add((NbtCompound)template.Clone());
        using var stream = new MemoryStream();
        new NbtFile(new NbtCompound("") { items }).SaveToStream(stream, NbtCompression.GZip);
        return Convert.ToBase64String(stream.ToArray());
    }

    [Test]
    public void ProfileItemsEndpointUsesARequestBudgetToo()
    {
        var data = Inventory(PaddingNearTheLimit);
        var inventories = (int)(NetworthService.MaxNbtTagsPerRequest / TagsOf(data)) + 1;

        var items = () => service.GetItemsInInventories(MemberWithInventories(data, inventories));

        items.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void ProfileItemsEndpointLimitsItemSlots()
    {
        var data = EmptySlots(NbtReadBudget.MaxItemsPerPayload);
        var inventories = (int)(NetworthService.MaxItemSlotsPerRequest / NbtReadBudget.MaxItemsPerPayload) + 1;

        var items = () => service.GetItemsInInventories(MemberWithInventories(data, inventories));

        items.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void NestedBackpackSlotsCountAgainstTheItemBudget()
    {
        var backpackSlots = EmptySlots(1000);
        var backpack = Item("GREATER_BACKPACK", new NbtByteArray("backpack_data", Convert.FromBase64String(backpackSlots)));
        var outer = Inventory(item: backpack); // 1 slot
        var total = 1 + 1000;

        service.GetItemsInInventories(MemberWithInventories(outer, 1), new NbtReadBudget(Unlimited, Unlimited, total));
        var exceeded = () => service.GetItemsInInventories(MemberWithInventories(outer, 1), new NbtReadBudget(Unlimited, Unlimited, total - 1));

        exceeded.Should().Throw<CoflnetException>().Which.Slug.Should().Be("nbt_too_large");
    }

    [Test]
    public void ValidInventoriesWithinTheBudgetStillDecode()
    {
        var items = service.GetItemsInInventories(MemberWithInventories(Inventory(), 3));

        items.Should().HaveCount(3);
    }
}
