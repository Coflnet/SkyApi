using Coflnet.Sky.Api.Models.Mod;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Api.Services.Description;
using Coflnet.Sky.Bazaar.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Crafts.Client.Api;
using ProfitableCraft = Coflnet.Sky.Crafts.Client.Model.ProfitableCraft;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.Settings.Client.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System.IO;
using System.Threading.Tasks;
using Coflnet.Sky.PlayerName.Client.Client;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.Core;
using System.Linq;
using AwesomeAssertions;
using System.Threading;
using System.Collections.Immutable;
using Coflnet.Sky.Bazaar.Client.Model;

namespace SkyApi.Services.Description;
#pragma warning disable CS1591 // Missing XML comment for publicly visible type or member
public class ModDescriptionServiceTests
{

    [Test]
    public void KatTooltipUsesTheQuotedLevelAndAllIngredients()
    {
        var pet = new SaveAuction { Tag = "PET_SNAIL", ItemName = "§7[Lvl 23] §5Snail", Tier = Tier.EPIC };
        var data = new DataContainer
        {
            katUpgradeCost = new() { [(pet.Tag, pet.Tier)] = new() { Cost = 250_000, Material = "ENCHANTED_RED_SAND",
                Amount = 128, Material2 = "BURNING_EYE", Amount2 = 64 } },
            bazaarPrices = ImmutableDictionary<string, ItemPrice>.Empty.Add("ENCHANTED_RED_SAND", new() { BuyPrice = 100 })
        };
        var line = new System.Text.StringBuilder();
        ModDescriptionService.AddKatUpgradeCost(pet, line, data);
        line.Length.Should().Be(0);
        data.bazaarPrices = data.bazaarPrices.Add("BURNING_EYE", new() { BuyPrice = 500 });
        ModDescriptionService.AddKatUpgradeCost(pet, line, data);
        line.ToString().Should().EndWith(ModDescriptionService.FormatPriceShort(232_750 + 12_800 + 32_000));
    }

    [TestCase("{}", false)]
    [TestCase("{\"forceGoalRefresh\":true}", true)]
    [TestCase("{\"forceGoalRefresh\":false}", false)]
    public void InventoryRequest_ForceGoalRefreshIsOptionalAndBindsClientProperty(string json, bool expected)
    {
        JsonConvert.DeserializeObject<InventoryDataWithSettings>(json).ForceGoalRefresh.Should().Be(expected);
    }

    Mock<ISynchronousClient> synchronousClient;
    Mock<IAsynchronousClient> asynchronousClient = null!;
    Mock<IReadableConfiguration> readableConfiguration;
    Mock<ISettingsApi> settingsApi;
    Mock<ISniperClient> sniperClient;
    Mock<ICraftsApi> craftsApi;
    Mock<IInstanceSettingsClient> instanceClient;
    Mock<IStateUpdateService> stateUpdates;
    bool originalDevMode;
    ModDescriptionService service;
    [SetUp]
    public void NewMethod()
    {
        originalDevMode = ModDescriptionService.IsDevMode;
        instanceClient = new Mock<IInstanceSettingsClient>();
        stateUpdates = new Mock<IStateUpdateService>();
        synchronousClient = new Mock<ISynchronousClient>();
        asynchronousClient = new Mock<IAsynchronousClient>();
        readableConfiguration = new Mock<IReadableConfiguration>();
        IConfiguration configuration = new Mock<IConfiguration>().Object;
        settingsApi = new Mock<ISettingsApi>();
        SettingsService settingsService = new(configuration, Mock.Of<ILogger<SettingsService>>(), settingsApi.Object);

        PlayerNameApi playerNameApi = new PlayerNameApi(synchronousClient.Object, asynchronousClient.Object, readableConfiguration.Object);
        PlayerNameService playerNameService = new(playerNameApi, Mock.Of<ILogger<PlayerNameService>>());
        DiHandler.OverrideService<SettingsService, SettingsService>(settingsService);

        sniperClient = new Mock<ISniperClient>();
        craftsApi = new Mock<ICraftsApi>();

        IItemsApi itemsApi = new Mock<IItemsApi>().Object;
        ItemSkinHandler itemSkinHandler = new ItemSkinHandler(itemsApi);
        service = new(craftsApi.Object, settingsService, Mock.Of<IdConverter>(), Mock.Of<IServiceScopeFactory>(),
                    Mock.Of<BazaarApi>(), playerNameService, Mock.Of<ILogger<ModDescriptionService>>(), Mock.Of<IConfiguration>(), stateUpdates.Object, sniperClient.Object,
                    itemSkinHandler, new(null, null, null), null, null, null, null, null, instanceSettings: instanceClient.Object);
    }

    [TestCase("{}", null)]
    [TestCase("{\"heldSlot\":38}", 38)]
    public void InventoryRequest_HeldSlotIsOptional(string json, int? expected)
    {
        JsonConvert.DeserializeObject<InventoryDataWithSettings>(json).HeldSlot.Should().Be(expected);
    }

    [TestCase(null)]
    [TestCase(1)]
    public void ProducedInventoryUpdate_CarriesTheHeldSlot(int? heldSlot)
    {
        UpdateMessage produced = null;
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced = m);
        var inventory = new InventoryData { ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt(), HeldSlot = heldSlot };

        service.ProduceInventory(inventory, "player", "user");

        produced.Chest.HeldSlot.Should().Be(heldSlot);
        produced.Chest.Items.Should().HaveCount(2);
    }

    [TestCase("Your Bazaar Orders", true)]
    [TestCase("Co-op Bazaar Orders", true)]
    [TestCase("Ender Chest (2/9)", true)]
    [TestCase("Large Backpack (Slot #3)", true)]
    [TestCase("Chest", true)]
    [TestCase("Hunting Toolkit", true)]
    [TestCase("Inventory", false)]
    public void OnlyOrdersAndStorageCarryTheProfileLine(string title, bool expected)
    {
        UpdateMessage produced = null;
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced = m);
        service.ProduceInventory(new InventoryData
        {
            ChestName = title, FullInventoryNbt = TwoSlotInventoryNbt(), ProfileTab = "Profile: Kiwi"
        }, "player", "user");
        Assert.That(produced.Tab, Is.EqualTo(expected ? new[] { "Profile: Kiwi" } : null));
    }

    [Test]
    public void HeldSlot_SurvivesTheStateUpdateSerialization()
    {
        var message = new UpdateMessage { Kind = UpdateMessage.UpdateKind.INVENTORY, Chest = new ChestView { Name = "Inventory", HeldSlot = 7 } };

        var copy = MessagePack.MessagePackSerializer.Deserialize<UpdateMessage>(MessagePack.MessagePackSerializer.Serialize(message));

        copy.Chest.HeldSlot.Should().Be(7);
    }

    [Test]
    public async Task BinaryDescriptionRequestKeepsPublishedItemAttributesAndPricingAuctionsIndependent()
    {
        var boots = new fNbt.Tags.NbtCompound {
            new fNbt.Tags.NbtString("id", "minecraft:leather_boots"),
            new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtCompound("tag") {
                new fNbt.Tags.NbtCompound("ExtraAttributes") {
                    new fNbt.Tags.NbtString("id", "SPEED_WITHER_BOOTS"),
                    new fNbt.Tags.NbtString("uuid", "00000000-0000-0000-0000-000000000001"),
                    new fNbt.Tags.NbtString("modifier", "fierce"),
                    new fNbt.Tags.NbtInt("hot_potato_count", 10),
                    new fNbt.Tags.NbtCompound("enchantments") { new fNbt.Tags.NbtInt("growth", 5) }
                },
                new fNbt.Tags.NbtCompound("display") {
                    new fNbt.Tags.NbtString("Name", "§6Maxor's Boots"),
                    new fNbt.Tags.NbtInt("color", 0x123456),
                    new fNbt.Tags.NbtList("Lore", new[] { new fNbt.Tags.NbtString(null, "§6LEGENDARY BOOTS") })
                }
            }
        };
        var menu = new fNbt.Tags.NbtCompound {
            new fNbt.Tags.NbtString("id", "minecraft:nether_star"),
            new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtCompound("tag") {
                new fNbt.Tags.NbtCompound("ExtraAttributes") { new fNbt.Tags.NbtString("id", "SKYBLOCK_MENU") },
                new fNbt.Tags.NbtCompound("display") { new fNbt.Tags.NbtString("Name", "§aSkyBlock Menu") }
            }
        };
        var nbt = new fNbt.NbtFile(new fNbt.Tags.NbtCompound("") {
            new fNbt.Tags.NbtList("i", new[] { new fNbt.Tags.NbtCompound(), boots, menu }) });
        using var stream = new MemoryStream();
        nbt.SaveToStream(stream, fNbt.NbtCompression.GZip);
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory",
            FullInventoryNbt = Convert.ToBase64String(stream.ToArray()),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.TAG]] }
        };
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        UpdateMessage produced = null;
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced = m);
        SaveAuction pricedBoots = null;
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()))
            .Returns<IEnumerable<SaveAuction>, bool>((auctions, _) =>
            {
                var slots = auctions.ToList();
                pricedBoots = slots.Single(a => a?.Tag == "SPEED_WITHER_BOOTS");
                return Task.FromResult(slots.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate()).ToList());
            });

        var descriptions = (await service.GetModifications(inventory, "player", "")).ToList();

        descriptions.Should().HaveCount(3);
        descriptions[0].Should().BeEmpty();
        descriptions[1].Single().Value.Should().Contain("SPEED_WITHER_BOOTS");
        pricedBoots.Reforge.Should().Be(ItemReferences.Reforge.Fierce);
        pricedBoots.FlatenedNBT.Should().Contain("hpc", "10").And.Contain("color", "18:52:86");
        var publishedBoots = produced.Chest.Items[1];
        publishedBoots.Tag.Should().Be("SPEED_WITHER_BOOTS");
        publishedBoots.Enchantments.Should().Contain("growth", (byte)5);
        publishedBoots.ExtraAttributes.Should().Contain("modifier", "fierce").And.Contain("hot_potato_count", 10)
            .And.Contain("uid", "000000000001").And.NotContainKey("color");
    }

    [TestCase(null, "§e")]
    [TestCase("b", "§b")]
    [TestCase("ab", "§e")]
    public async Task PricePaidWithoutItemUidsReturnsZeroSummaryWithoutHistoryServices(string colorSetting, string expectedColor)
    {
        SetupSignedOutUser();
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory",
            FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.PRICE_PAID]], ReplaceYellowWith = colorSetting }
        };

        var result = (await service.GetModifications(inventory, "player", "")).ToList();

        Assert.That(result[1].Select(mod => mod.Value), Does.Contain($"Price Paid summary: {expectedColor}0"));
    }

    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task HighlightOnlySelectsExistingInventorySlots(int slot)
    {
        SetupSignedOutUser();
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Storage Menu", Version = 2,
            FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = [], Disabled = true,
                HighlightInfo = new() { Chestname = "Storage Menu", SlotId = slot } }
        };

        var result = (await service.GetModifications(inventory, "player", "")).ToList();

        Assert.That(result, Has.Count.EqualTo(3)); // two inventory slots and the lore settings panel
        var highlighted = result.Select((mods, i) => (mods, i))
            .Where(row => row.mods.Any(mod => mod.Type == DescModification.ModType.HIGHLIGHT)).Select(row => row.i);
        Assert.That(highlighted, Is.EqualTo(slot is 0 or 1 ? new[] { slot } : Array.Empty<int>()));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void JsonInventoryUsesTheBinarySlotLimit(bool serialize)
    {
        var slots = new JArray(Enumerable.Repeat(JValue.CreateNull(), NbtReadBudget.MaxItemsPerPayload));
        var inventory = new InventoryData
        {
            JsonNbt = serialize ? new JObject { ["slots"] = slots }.ToString(Formatting.None) : new JObject { ["slots"] = slots }
        };
        Assert.That(service.ConvertToAuctions(inventory), Has.Count.EqualTo(NbtReadBudget.MaxItemsPerPayload));

        slots.Add(JValue.CreateNull());
        inventory.JsonNbt = serialize ? slots.ToString(Formatting.None) : slots;
        var exception = Assert.Throws<CoflnetException>(() => service.ConvertToAuctions(inventory));
        Assert.That(exception.Slug, Is.EqualTo("nbt_too_large"));
    }

    [TestCase(64, 1, true)]
    [TestCase(65, 0, false)]
    [TestCase(2, 33, false)]
    public async Task LoreLayoutBoundsLinesAndTotalFields(int lines, int fieldsPerLine, bool valid)
    {
        SetupSignedOutUser();
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = Enumerable.Range(0, lines)
                .Select(_ => Enumerable.Repeat(DescriptionField.TAG, fieldsPerLine).ToList()).ToList() }
        };

        if (valid)
        {
            var result = (await service.GetModifications(inventory, "player", "")).ToList();
            Assert.That(result[1].Count(mod => mod.Value.Contains("SKYBLOCK_MENU")), Is.EqualTo(lines));
        }
        else
        {
            var exception = Assert.ThrowsAsync<CoflnetException>(() => service.GetModifications(inventory, "player", ""));
            Assert.That(exception.Slug, Is.EqualTo("invalid_lore_layout"));
            sniperClient.Verify(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()), Times.Never);
        }
    }

    [TestCase("§a§lBUY §5Looting VII", "ENCHANTMENT_LOOTING_NEW_7", "50af50")]
    [TestCase("§6§lSELL §9Looting VI", "ENCHANTMENT_LOOTING_NEW_6", "ff0000")]
    public async Task LootingOrderUsesTheSameBookForPricesHighlightAndUpload(string name, string tag, string color)
    {
        SetupSignedOutUser();
        var book = new fNbt.Tags.NbtCompound {
            new fNbt.Tags.NbtString("id", "minecraft:enchanted_book"), new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtCompound("tag") { new fNbt.Tags.NbtCompound("display") {
                new fNbt.Tags.NbtString("Name", name),
                new fNbt.Tags.NbtList("Lore") { new fNbt.Tags.NbtString(null, "§7Order amount: §a1§7x"),
                    new fNbt.Tags.NbtString(null, "§7Price per unit: §621,613,000.4 coins") }
            } }
        };
        var inventory = new InventoryDataWithSettings {
            ChestName = "Inventory", Version = 2, FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU", first: book),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.BazaarBuy, DescriptionField.BazaarSell]] }
        };
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        service.DeserializedCache.BazaarItems = ImmutableDictionary<string, ItemPrice>.Empty.Add(tag, new() { BuyPrice = 120, SellPrice = 100 });
        var line = (await service.GetModifications(inventory, "player", "")).First().Single().Value;
        line.Should().Contain("Buy: §6120").And.Contain("Sell: §6100");
        var auctions = service.ConvertToAuctions(inventory);
        service.InventoryToItems(inventory, auctions)[0].Tag.Should().Be(tag);
        var books = new Dictionary<string, OrderBook> {
            [tag] = new() { Buy = [new() { PricePerUnit = 100, Amount = 1 }], Sell = [new() { PricePerUnit = 120, Amount = 1 }] }
        };
        var data = new DataContainer {
            inventory = inventory, auctionRepresent = auctions, mods = [[], []],
            Loaded = new() { [nameof(BazaarOrderAdjust)] = Task.FromResult(JsonConvert.SerializeObject(books)) }
        };
        new BazaarOrderAdjust(null).Apply(data);
        data.mods[0].Single(m => m.Type == DescModification.ModType.HIGHLIGHT).Value.Should().Be(color);
    }

    [TestCase("§8§l* §8Co-op Soulbound §8§l*", DescriptionField.MEDIAN, "§7Med: §b4,700,000 ", "§cCan't be put on the auction house")]
    [TestCase("§8§l* §8Soulbound §8§l*", DescriptionField.MEDIAN, "§7Med: §b4,700,000 ", "§cCan't be put on the auction house")]
    [TestCase("§8§l* §8Co-op Soulbound §8§l*", DescriptionField.TAG, "WITHER_LEGGINGS ")]
    [TestCase("§8This item can be reforged!", DescriptionField.MEDIAN, "§7Med: §b4,700,000 ")]
    public async Task SoulboundItemsAreMarkedAsNotAuctionableNextToAuctionPrices(string loreLine, DescriptionField field, params string[] expected)
    {
        SetupSignedOutUser();
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((items, _) => Task.FromResult(items.Select(_ =>
                new Coflnet.Sky.Sniper.Client.Model.PriceEstimate { Median = 4_700_000, MedianKey = "key", ItemKey = "key" }).ToList()));
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var leggings = new fNbt.Tags.NbtCompound {
            new fNbt.Tags.NbtString("id", "minecraft:leather_leggings"), new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtCompound("tag") {
                new fNbt.Tags.NbtCompound("ExtraAttributes") { new fNbt.Tags.NbtString("id", "WITHER_LEGGINGS") },
                new fNbt.Tags.NbtCompound("display") {
                    new fNbt.Tags.NbtString("Name", "§6Shiny Wither Leggings"),
                    new fNbt.Tags.NbtList("Lore") { new fNbt.Tags.NbtString(null, loreLine),
                        new fNbt.Tags.NbtString(null, "§6§lSHINY LEGENDARY DUNGEON LEGGINGS") }
                }
            }
        };
        var inventory = new InventoryDataWithSettings {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU", first: leggings),
            Settings = new DescriptionSetting { Fields = [[field]] }
        };

        var result = await service.GetModifications(inventory, "player", "");

        result.First().Select(mod => mod.Value).Should().Equal(expected);
    }

    private static string TwoSlotInventoryNbt(string itemId = "THEORETICAL_HOE_WHEAT_3", int bigAttributeLength = 0, fNbt.Tags.NbtCompound first = null)
    {
        var hoe = new fNbt.Tags.NbtCompound() {
            new fNbt.Tags.NbtString("id", "minecraft:diamond_hoe"), new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtCompound("tag") {
                new fNbt.Tags.NbtCompound("ExtraAttributes") { new fNbt.Tags.NbtString("id", itemId), new fNbt.Tags.NbtString("big", new string('x', bigAttributeLength)) },
                new fNbt.Tags.NbtCompound("display") {
                    new fNbt.Tags.NbtString("Name", "§9Wheat Hoe"),
                    new fNbt.Tags.NbtList("Lore", new[] { new fNbt.Tags.NbtString(null, "§9RARE") })
                }
            }
        };
        var nbt = new fNbt.NbtFile(new fNbt.Tags.NbtCompound("") {
            new fNbt.Tags.NbtList("i", new[] { first ?? new fNbt.Tags.NbtCompound(), hoe }) });
        using var stream = new MemoryStream();
        nbt.SaveToStream(stream, fNbt.NbtCompression.GZip);
        return Convert.ToBase64String(stream.ToArray());
    }

    [Test]
    public void BingoShop_PerItemCoinsPerPoint_WithPrereq_IsInsertedAndCalculated()
    {
        // Arrange a minimal Bingo Shop data container with 3 items
        var data = new Coflnet.Sky.Api.Services.Description.DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = "Bingo Shop" },
            Items = new List<Item>
            {
                new Item { ItemName = "§fBingo Talisman" },
                new Item { ItemName = "§aBingo Ring" },
                new Item { ItemName = "§fBingo Display" }
            },
            auctionRepresent = new List<(SaveAuction auction, string[] desc)>
            {
                (new SaveAuction { ItemName = "§fBingo Talisman" }, new []{ "§7Cost", "§6100 Bingo Points" }),
                // Requires Bingo Talisman as prerequisite on the next line
                (new SaveAuction { ItemName = "§aBingo Ring" }, new []{ "§7Cost", "§6150 Bingo Points", "§fBingo Talisman" }),
                (new SaveAuction { ItemName = "§fBingo Display" }, new []{ "§7Cost", "§650 Bingo Points" })
            },
            PriceEst = new List<Coflnet.Sky.Sniper.Client.Model.PriceEstimate>
            {
                new() { Median = 1_000_000, ItemKey = "talisman", MedianKey = "talisman" },
                new() { Median = 3_000_000, ItemKey = "ring", MedianKey = "ring" },
                new() { Median = 10_000, ItemKey = "display", MedianKey = "display" }
            },
            mods = new List<List<DescModification>> { new(), new(), new() },
            Loaded = new Dictionary<string, Task<string>>()
        };
        // Needed for number formatting
        data.modService = service;

        var modifier = new BingoShopDisplay();

        // Act
        modifier.Apply(data);

        // Assert: ring entry has a replacement line with coins per Bingo Point after subtracting prerequisite value
        // Ring effective value = 3,000,000 - 1,000,000 = 2,000,000; points = 150 -> 13,333 per point
        data.mods[1].Should().NotBeEmpty();
        var replace = data.mods[1].OfType<DescModification>().First();
        replace.Type.Should().Be(DescModification.ModType.REPLACE);
        replace.Value.Should().Contain("Coins per Bingo Point:");
        replace.Value.Should().Contain("13,333");

        // Assert: also created an info panel appended to mods
        data.mods.Count.Should().Be(4); // 3 items + 1 info panel
    }

    [Test]
    public void BingoShop_InfoPanel_ShowsTopOptionsByPerPoint()
    {
        // Arrange
        var data = new Coflnet.Sky.Api.Services.Description.DataContainer
        {
            inventory = new InventoryDataWithSettings { ChestName = "Bingo Shop" },
            Items = new List<Item>
            {
                new Item { ItemName = "§fBingo Talisman" },
                new Item { ItemName = "§aBingo Ring" },
                new Item { ItemName = "§fBingo Display" }
            },
            auctionRepresent = new List<(SaveAuction auction, string[] desc)>
            {
                (new SaveAuction { ItemName = "§fBingo Talisman" }, new []{ "§7Cost", "§6100 Bingo Points" }),
                (new SaveAuction { ItemName = "§aBingo Ring" }, new []{ "§7Cost", "§6150 Bingo Points", "§fBingo Talisman" }),
                (new SaveAuction { ItemName = "§fBingo Display" }, new []{ "§7Cost", "§650 Bingo Points" })
            },
            PriceEst = new List<Coflnet.Sky.Sniper.Client.Model.PriceEstimate>
            {
                new() { Median = 1_000_000, ItemKey = "talisman", MedianKey = "talisman" },
                new() { Median = 3_000_000, ItemKey = "ring", MedianKey = "ring" },
                new() { Median = 10_000, ItemKey = "display", MedianKey = "display" }
            },
            mods = new List<List<DescModification>> { new(), new(), new() },
            Loaded = new Dictionary<string, Task<string>>()
        };
        data.modService = service;

        var modifier = new BingoShopDisplay();

        // Act
        modifier.Apply(data);

        // Assert info panel content
        var info = data.mods.Last();
        info.Should().NotBeNull();
        info.Count.Should().BeGreaterThanOrEqualTo(4); // header + 3 entries
        info[0].Value.Should().Contain("Best Bingo Points options");
        info.Any(l => l.Value.Contains("Bingo Ring")).Should().BeTrue();
        info.Any(l => l.Value.Contains("13,333")).Should().BeTrue();
    }

    [Test]
    public void PlayerPageFlipHighlight_HighlightsAndShowsProfitOnlyForProfitableAuctions()
    {
        var data = new DataContainer
        {
            auctionRepresent =
            [
                (new SaveAuction(), []),
                (new SaveAuction(), ["§7Buy it now: §a1,000,000 coins"]),
                (new SaveAuction(), ["§7Buy it now: §a1,000,000 coins"])
            ],
            PriceEst =
            [
                new() { ItemKey = "EMPTY", MedianKey = "EMPTY" },
                new() { Median = 500_000, ItemKey = "OVERPRICED", MedianKey = "OVERPRICED" },
                new() { Median = 2_000_000, ItemKey = "FLIP", MedianKey = "FLIP" }
            ],
            mods = [new(), new(), new()],
            modService = service
        };

        new PlayerPageFlipHighlight().Apply(data);

        data.mods[0].Should().NotContain(mod => mod.Type == DescModification.ModType.HIGHLIGHT);
        data.mods[1].Should().NotContain(mod => mod.Type == DescModification.ModType.HIGHLIGHT);
        data.mods[2].Should().ContainSingle(mod => mod.Type == DescModification.ModType.HIGHLIGHT);
        var expectedProfit = FlipInstance.ProfitAfterFees(2_000_000, 1_000_000);
        data.mods[2].Should().ContainSingle(mod => mod.Value == $"Med profit: §6{service.FormatNumber(expectedProfit)}");
    }

    [Test]
    async public Task AddCoinsPerBitValue_ValidPriceAndDescription_CorrectCoinsPerBitAdded()
    {
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null)));

        var price = new Coflnet.Sky.Sniper.Client.Model.PriceEstimate { Median = 1000000, ItemKey = "item_key", MedianKey = "median_key" };

        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((s, ai) => Task.FromResult(Enumerable.Repeat(price, s.Count()).ToList()));

        var res = await service.GetModifications(GetMockInventory(), "test", "test");
        var result = res.ToList();

        var expectedResult = $"*Coins per bit: *740.7*";
        //At element 20 we have "KISMET_FEATHER" worth 1350 bits, expected value should be 100000/1350 = 740
        result[20].ElementAt(0).Value.Should().Match(expectedResult);
    }


    [Test]
    public async Task ExplicitEmptyPreviewLayoutDoesNotFallBackToSavedFields()
    {
        var inventory = GetMockInventory();
        var draft = new DescriptionSetting { Fields = new() };
        inventory.Settings = draft;
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null));
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.OK, "\"\\\"preview-user\\\"\""));
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((s, ai) => Task.FromResult(s.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate()).ToList()));

        await service.GetModifications(inventory, "test", "test");

        Assert.That(inventory.Settings, Is.SameAs(draft));
        Assert.That(inventory.Settings.Fields, Is.Empty);
    }

    [Test]
    public async Task ExplicitDisabledPreviewReturnsNoLoreModifications()
    {
        var inventory = GetMockInventory();
        inventory.ChestName = "Lore preview";
        inventory.Settings = new DescriptionSetting { Fields = new() { new() { DescriptionField.LBIN } }, Disabled = true };
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null));
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.OK, "\"\\\"preview-user\\\"\""));
        var result = (await service.GetModifications(inventory, "test", "test")).ToList();

        Assert.That(result, Is.Not.Empty);
        Assert.That(result.All(modifications => !modifications.Any()), Is.True);
        sniperClient.Verify(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()), Times.Never);
    }

    [TearDown]
    public void RestoreDevMode() => ModDescriptionService.IsDevMode = originalDevMode;

    private void SetupSignedOutUser()
    {
        // dev mode (hostname based) short-circuits the settings lookup
        ModDescriptionService.IsDevMode = false;
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null));
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((s, ai) => Task.FromResult(s.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate()).ToList()));
    }

    // the failure entry lives only seconds; a slow first request on a loaded host must not expire it
    private void FreezeInstanceCacheClock()
    {
        var field = typeof(ModDescriptionService).GetField("instanceCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var frozen = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions
        {
            SizeLimit = 5000,
            Clock = new FrozenClock()
        });
        ((IDisposable)field.GetValue(service)).Dispose();
        field.SetValue(service, frozen);
    }

    private sealed class FrozenClock : Microsoft.Extensions.Internal.ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = DateTimeOffset.UtcNow;
    }

    private static DescriptionSetting DisabledInstanceSettings() =>
        new() { Fields = new() { new() { DescriptionField.LBIN } }, Disabled = true };

    private async Task<InventoryDataWithSettings> RequestAsSignedOut()
    {
        var inventory = GetMockInventory();
        inventory.Settings = null;
        await service.GetModifications(inventory, "test", "test");
        return inventory;
    }

    [Test]
    public async Task SignedOutUserGetsInstanceSettings()
    {
        SetupSignedOutUser();
        var expected = DisabledInstanceSettings();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(expected));

        var inventory = await RequestAsSignedOut();

        Assert.That(inventory.Settings, Is.SameAs(expected));
    }

    [Test]
    public async Task InstanceLookupUsesComputedHashedId()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(DisabledInstanceSettings()));

        await RequestAsSignedOut();

        var expectedId = new IdConverter().ComputeConnectionId("test", "test").Item2;
        instanceClient.Verify(c => c.GetDescription(expectedId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task SignedOutUserWithoutInstanceSettingsGetsDefault()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.None);

        var inventory = await RequestAsSignedOut();

        inventory.Settings.Should().BeEquivalentTo(DescriptionSetting.Default);
    }

    [Test]
    public async Task InstanceClientFailureFallsBackToDefault()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        var inventory = await RequestAsSignedOut();

        inventory.Settings.Should().BeEquivalentTo(DescriptionSetting.Default);
    }

    [Test]
    public async Task SignedOutLookupIsCachedNegatively()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.None);

        await RequestAsSignedOut();
        await RequestAsSignedOut();

        instanceClient.Verify(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        settingsApi.Verify(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task FailedInstanceLookupIsCachedBrieflyWithDefaults()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Failed);
        FreezeInstanceCacheClock();

        var first = await RequestAsSignedOut();
        await RequestAsSignedOut();

        first.Settings.Should().BeEquivalentTo(DescriptionSetting.Default);
        instanceClient.Verify(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once,
            "an outage must not make every request wait for the lookup");
        ModDescriptionService.InstanceFailureTtlForTests.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(5),
            "the lookup is repeated once the short entry expired");
    }

    [Test]
    public async Task ThrowingInstanceClientIsCachedBriefly()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("down"));

        await RequestAsSignedOut();
        await RequestAsSignedOut();

        instanceClient.Verify(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void NegativeAndInstanceTtlsAreShort()
    {
        ModDescriptionService.NoSettingsTtlForTests.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(15));
        ModDescriptionService.InstanceSettingsTtlForTests.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task SignedOutEntriesStayOutOfTheSignedInCache()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.None);

        for (int i = 0; i < 1200; i++)
            await service.GetModifications(GetMockInventory(), "anon" + i, "sid");

        service.SignedInCacheCountForTests.Should().Be(0);
        service.InstanceCacheCountForTests.Should().Be(1200);
    }

    [Test]
    public async Task InstanceSettingsAreCachedBetweenRequests()
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(DisabledInstanceSettings()));

        await RequestAsSignedOut();
        var second = await RequestAsSignedOut();

        Assert.That(second.Settings.Disabled, Is.True);
        instanceClient.Verify(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task OversizedSavedLoreLayoutIsTrimmedOnce()
    {
        SetupSignedOutUser();
        var saved = new DescriptionSetting
        {
            Fields = [Enumerable.Repeat(DescriptionField.TAG, 40).ToList(), Enumerable.Repeat(DescriptionField.LBIN, 40).ToList()],
            Disabled = true
        };
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(saved));

        var inventory = await RequestAsSignedOut();

        var trimmed = inventory.Settings.Fields;
        trimmed.Select(line => line.Count).Should().Equal(40, 24);
        inventory.Settings.Disabled.Should().BeTrue();
        Assert.That(inventory.Settings, Is.SameAs(saved));

        var second = await RequestAsSignedOut();
        Assert.That(second.Settings.Fields, Is.SameAs(trimmed));
    }

    [TestCase(1, 1)]
    [TestCase(65, 64)]
    public async Task SavedNullLoreLinesBecomeEmptyWithinLineLimit(int lines, int expectedLines)
    {
        SetupSignedOutUser();
        var saved = new DescriptionSetting { Fields = Enumerable.Repeat<List<DescriptionField>>(null, lines).ToList(), Disabled = true };
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(saved));

        var inventory = await RequestAsSignedOut();

        inventory.Settings.Fields.Should().HaveCount(expectedLines).And.OnlyContain(line => line.Count == 0);
        Assert.That(inventory.Settings, Is.SameAs(saved));
    }

    private void SetupBinding(string key, string json) =>
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), key, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.OK, json));

    [Test]
    public async Task LoggedOutSessionIgnoresStaleModBinding()
    {
        SetupSignedOutUser();
        // login writes it with "mod" as the user, logout never clears it
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync("mod", It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.OK, "\"\\\"stale-user\\\"\""));
        var expected = DisabledInstanceSettings();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(expected));

        var inventory = await RequestAsSignedOut();

        Assert.That(inventory.Settings, Is.SameAs(expected));
        settingsApi.Verify(api => api.GetSettingWithHttpInfoAsync("stale-user", "description", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task EmptyUserIdBindingCountsAsSignedOut()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\"");
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(DisabledInstanceSettings()));

        var inventory = await RequestAsSignedOut();

        Assert.That(inventory.Settings.Disabled, Is.True);
    }

    [Test]
    public async Task SignedInSessionLoadsAccountDescription()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\\\"user-1\\\"\"");

        await RequestAsSignedOut();

        settingsApi.Verify(api => api.GetSettingWithHttpInfoAsync("user-1", "description", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        instanceClient.Verify(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        service.SignedInCacheCountForTests.Should().Be(1);
    }

    [Test]
    public async Task LogoutEvictsCachedAccountEntry()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\\\"user-1\\\"\"");
        var binding = SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        service.UserBindingFactory = _ => Task.FromResult(binding);
        var expected = DisabledInstanceSettings();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(expected));
        await RequestAsSignedOut();
        service.SignedInCacheCountForTests.Should().Be(1);

        await binding.Update((string)null); // what /cofl logout publishes
        service.UserBindingFactory = _ => Task.FromResult(SelfUpdatingValue<string>.CreateNoUpdate((string)null));
        var inventory = await RequestAsSignedOut();

        service.SignedInCacheCountForTests.Should().Be(0);
        Assert.That(inventory.Settings, Is.SameAs(expected));
    }

    [Test]
    public async Task LogoutDuringAccountLoadIsNotLost()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\\\"user-1\\\"\"");
        var binding = SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        service.UserBindingFactory = _ => Task.FromResult(binding);
        // the logout is published while the account description is being loaded
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync("user-1", "description", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await binding.Update((string)null);
                return new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null);
            });
        var expected = DisabledInstanceSettings();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(expected));

        await RequestAsSignedOut();
        service.UserBindingFactory = _ => Task.FromResult(SelfUpdatingValue<string>.CreateNoUpdate((string)null));
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null));
        var inventory = await RequestAsSignedOut();

        service.SignedInCacheCountForTests.Should().Be(0);
        Assert.That(inventory.Settings, Is.SameAs(expected));
    }

    [Test]
    public async Task SignedInColdLoadReadsUserBindingOnce()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\\\"user-1\\\"\"");

        await RequestAsSignedOut();

        // no separate probe before the subscription, signed-in loads must stay fast
        settingsApi.Verify(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "userId", It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task RepublishedSameUserKeepsCachedAccountEntry()
    {
        SetupSignedOutUser();
        SetupBinding("userId", "\"\\\"user-1\\\"\"");
        var binding = SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        service.UserBindingFactory = _ => Task.FromResult(binding);
        await RequestAsSignedOut();

        await binding.Update("user-1");

        service.SignedInCacheCountForTests.Should().Be(1);
    }

    InventoryDataWithSettings GetMockInventory()
    {
        string mockInventoryFile = File.ReadAllText(@"./MockObjects/CommunityShop_InventoryDataWithSettings.json");
        return JsonConvert.DeserializeObject<InventoryDataWithSettings>(mockInventoryFile);
    }

    [TestCase(null, "Hideonwall", "SHARD_HIDEONWALL")]
    [TestCase("ATTRIBUTE_SHARD", "Hideonwall", "SHARD_HIDEONWALL")]
    [TestCase(null, "Beetle", "SHARD_CROPEETLE")]
    [TestCase("ATTRIBUTE_SHARD", "Beetle", "SHARD_CROPEETLE")]
    [TestCase("ATTRIBUTE_SHARD", "Attribute", "ATTRIBUTE_SHARD")]
    public void InventoryUploadUsesTheDescriptionShardId(string rawId, string name, string expected)
    {
        var extra = new fNbt.Tags.NbtCompound("ExtraAttributes") {
            new fNbt.Tags.NbtString("uuid", "00000000-0000-0000-0000-000000000001") };
        if (rawId != null)
            extra.Add(new fNbt.Tags.NbtString("id", rawId));
        var item = new fNbt.Tags.NbtCompound() {
            new fNbt.Tags.NbtString("id", "minecraft:player_head"), new fNbt.Tags.NbtByte("Count", 1),
            new fNbt.Tags.NbtShort("Damage", 3),
            new fNbt.Tags.NbtCompound("tag") { extra,
                new fNbt.Tags.NbtCompound("display") {
                    new fNbt.Tags.NbtString("Name", "§6§lSELL §9" + name + " Shard"),
                    new fNbt.Tags.NbtList("Lore", new[] { new fNbt.Tags.NbtString(null, "§7Offer amount: §a129§7x"),
                        new fNbt.Tags.NbtString(null, "§7Price per unit: §610 coins"), new fNbt.Tags.NbtString(null, "§8Expired!") })
                }
            }
        };
        var nbt = new fNbt.NbtFile(new fNbt.Tags.NbtCompound("") {
            new fNbt.Tags.NbtList("i", new[] { new fNbt.Tags.NbtCompound(), item }) });
        using var stream = new MemoryStream();
        nbt.SaveToStream(stream, fNbt.NbtCompression.GZip);
        var inventory = new InventoryData { FullInventoryNbt = Convert.ToBase64String(stream.ToArray()) };
        var auctions = service.ConvertToAuctions(inventory);
        var forwarded = service.InventoryToItems(inventory, auctions);
        Assert.That(auctions[1].auction.Tag, Is.EqualTo(expected));
        Assert.That(forwarded[1].Tag, Is.EqualTo(expected));
        Assert.That(forwarded[1].Description, Does.Contain("Expired!"));
        Assert.That(forwarded[0].Tag, Is.Null);
        Assert.That(service.InventoryToItems(inventory)[1].Tag, Is.EqualTo(expected));
    }

    [Test]
    public void HiddenTooltipItemWithIdIsTreatedAsEmptySlot()
    {
        var boots = new fNbt.Tags.NbtCompound() {
            new fNbt.Tags.NbtInt("count", 1), new fNbt.Tags.NbtByte("Slot", 8),
            new fNbt.Tags.NbtString("id", "minecraft:leather_boots"),
            new fNbt.Tags.NbtCompound("components") {
                new fNbt.Tags.NbtInt("minecraft:dyed_color", 333089),
                new fNbt.Tags.NbtCompound("minecraft:tooltip_display") { new fNbt.Tags.NbtByte("hide_tooltip", 1) },
                new fNbt.Tags.NbtCompound("minecraft:enchantments") { new fNbt.Tags.NbtInt("minecraft:depth_strider", 3) },
                new fNbt.Tags.NbtCompound("minecraft:custom_data") {
                    new fNbt.Tags.NbtString("id", "SPEED_WITHER_BOOTS"), new fNbt.Tags.NbtString("dye_item", "DYE_BLACK_ICE") }
            }
        };
        var nbt = new fNbt.NbtFile(new fNbt.Tags.NbtCompound("") { new fNbt.Tags.NbtList("i", new[] { boots }) });
        using var stream = new MemoryStream();
        nbt.SaveToStream(stream, fNbt.NbtCompression.GZip);

        var auctions = service.GetAuctionsFromNbt(Convert.ToBase64String(stream.ToArray()));

        auctions.Should().HaveCount(1);
        auctions[0].auction.Should().BeNull();
        auctions[0].desc.Should().BeEmpty();
    }

    [Test]
    public void Parse121()
    {
        var base64 = File.ReadAllText("MockObjects/inventory1.21.json");
        var auctions = service.GetAuctionsFromNbt(base64);
        auctions.Count.Should().Be(24);
        auctions[0].auction.Tag.Should().Be("RED_ROSE:6");
        auctions.Last().auction.Tier.Should().Be(Tier.COMMON);
    }
    [Test]
    public void Parse1215()
    {
        var base64 = File.ReadAllText("MockObjects/inventory1.21.5.json");
        var auctions = service.GetAuctionsFromNbt(base64);
        auctions.Count.Should().Be(26);
        auctions[0].auction.Tag.Should().Be("FARM_SUIT_HELMET");
        auctions.First().auction.Tier.Should().Be(Tier.COMMON);
        auctions.First().desc.Count().Should().Be(21);
        auctions.First().desc.First().Should().StartWith("§7Defense: §a+15");
    }

    [Test]
    public void GetsReforgeCost()
    {
        var breakdown = service.GetModifiersOnItem(new SaveAuction() { Tag = "test", Reforge = ItemReferences.Reforge.mossy }, new()
        {

        });
        Assert.That(1, Is.EqualTo(breakdown.Count()));
        Assert.That("OVERGROWN_GRASS", Is.EqualTo(breakdown.First().First().id));
    }

    [Test]
    public void GetPetCraftCost()
    {
        var targetPrice = Random.Shared.Next(10_000, 20_000);
        var cost = service.FullCraftCost(new SaveAuction() { Tag = "PET_MONKEY", ItemName = "§7[Lvl 1] §6Monkey", Tier = Tier.COMMON }, new()
        {
            allCrafts = new() { { "PET_MONKEY", new() { CraftCost = 100_000 } } },
            itemPrices = new() { { "PET_MONKEY_COMMON_0", targetPrice } }
        });
        Assert.That(cost.obtainPrice, Is.EqualTo(targetPrice));
    }

    [TestCase(null)]
    [TestCase(" ")]
    [TestCase("§7price: §b{MEDIAN}", "§7price: §b1,234,567")]
    [TestCase("median {median}\\nai {AiEstimate}", "median 1,234,567", "ai 2,000,000")]
    [TestCase("for the museum", "for the museum")]
    [TestCase("gems {GemValue}\\n{GemValue}/{LBIN}", "/~1,300,000 (estimate, no match found)")] // no gems on it
    [TestCase("price {MEDAIN}", "price {MEDAIN}")]
    public async Task CustomFormatAddsLinesBelowTheLayout(string format, params string[] expected)
    {
        var lore = await GetKismetLore(new() { Fields = [[DescriptionField.TAG]], CustomFormat = format });

        lore.Select(l => l.Value).Should().Equal(["KISMET_FEATHER ", .. expected]);
    }

    [Test]
    public async Task CustomFormatShowsTheSameValueAsTheLayout([Values] DescriptionField field)
    {
        var layout = await GetKismetLore(new() { Fields = [[field]] });
        var custom = await GetKismetLore(new() { Fields = [], CustomFormat = $"{{{field}}}" });

        // only the label and the colors are missing, a field the layout hides stays hidden
        custom.Should().HaveSameCount(layout);
        if (layout.Count == 0)
            return;
        var text = System.Text.RegularExpressions.Regex.Replace(layout.Single().Value, "§.", "").Trim();
        text.Should().EndWith(custom.Single().Value);
        if (text.Contains(": "))
            custom.Single().Value.Should().NotStartWith(text.Split(": ")[0]);
    }

    [TestCase(null, false)]
    [TestCase("paid {price_paid}", true)]
    [TestCase("{FinderEstimates}", true)]
    [TestCase("{SpentOnAhFees}", true)]
    [TestCase("PRICE_PAID {LBIN}", false)]
    public void CustomFormatLoadsTheDataOfItsPlaceholders(string format, bool expected)
    {
        ModDescriptionService.NeedsPriceData(new() { Fields = [], CustomFormat = format }).Should().Be(expected);
    }

    [TestCase(300, 2)]
    [TestCase(301, 1)]
    public async Task TooLongSavedCustomFormatIsIgnored(int length, int expectedLines)
    {
        SetupSignedOutUser();
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(
            new() { Fields = [[DescriptionField.TAG]], CustomFormat = new string('a', length) }));

        (await GetKismetLore(null)).Should().HaveCount(expectedLines);
        var format = "{PRICE_PAID}".PadRight(length);
        ModDescriptionService.UsesField(new() { Fields = [], CustomFormat = format }, DescriptionField.PRICE_PAID).Should().Be(length <= 300);
    }

    private async Task<List<DescModification>> GetKismetLore(DescriptionSetting settings)
    {
        var inventory = GetMockInventory();
        var kismet = NBT.File(Convert.FromBase64String(inventory.FullInventoryNbt)).RootTag["i"][20];
        inventory.FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU", first: (fNbt.Tags.NbtCompound)kismet.Clone());
        inventory.ChestName = "Inventory";
        inventory.Settings = settings;
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        service.DeserializedCache.BazaarItems = service.DeserializedCache.BazaarItems.SetItem("KISMET_FEATHER", new() { BuyPrice = 1_500_000, SellPrice = 1_400_000 });
        service.DeserializedCache.NpcSellPrices["KISMET_FEATHER"] = 5;
        service.DeserializedCache.Crafts["KISMET_FEATHER"] = new() { CraftCost = 1_600_000 };
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), It.IsAny<bool>()))
            .Returns<IEnumerable<SaveAuction>, bool>((items, includeAi) => Task.FromResult(items.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate
            {
                Median = 1_234_567, MedianKey = "key", ItemKey = "key", LbinKey = "lbin", Lbin = new() { Price = 1_300_000 },
                SelfLearningEstimatedValue = includeAi ? 2_000_000 : 0
            }).ToList()));

        // saved settings are only loaded with a session id
        return (await service.GetModifications(inventory, "test", settings == null ? "test" : "")).First().ToList();
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task CraftCostOnly_DuplicateRecipesDoNotPreventCacheRefresh(bool buyOrderPrices, bool reverseRecipes)
    {
        var inventory = GetMockInventory();
        inventory.ChestName = "Inventory";
        inventory.Settings = new DescriptionSetting
        {
            Fields = [[DescriptionField.CRAFT_COST]],
            BuyOrderPrices = buyOrderPrices
        };
        var newest = new ProfitableCraft
        {
            ItemId = "FEATHER_ARTIFACT", CraftCost = 2_000, BuyOrderCraftCost = 1_500,
            LastUpdated = new DateTime(2026, 9, 21)
        };
        var recipes = new List<ProfitableCraft>
        {
            new() { ItemId = "FEATHER_ARTIFACT", CraftCost = 1_000, LastUpdated = newest.LastUpdated.AddDays(-1) },
            newest,
            new() { ItemId = "KISMET_FEATHER", CraftCost = 1_200_000, BuyOrderCraftCost = 1_100_000 },
            new() { ItemId = "NO_RECIPE", CraftCost = 0 }
        };
        if (reverseRecipes)
            recipes.Reverse();
        craftsApi.Setup(api => api.GetAllAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(recipes);
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((items, _) => Task.FromResult(items.Select(_ => new Coflnet.Sky.Sniper.Client.Model.PriceEstimate()).ToList()));

        await service.GetModifications(inventory, "test", "");
        Assert.That(() => service.DeserializedCache.Crafts.Count, Is.EqualTo(2).After(2000, 10));
        Assert.That(service.DeserializedCache.Crafts["FEATHER_ARTIFACT"], Is.SameAs(newest));

        var result = (await service.GetModifications(inventory, "test", "")).ToList();

        Assert.That(result[20].Single().Value, Is.EqualTo(buyOrderPrices
            ? "§7clean craft: §e1,100,000 " : "§7clean craft: §e1,200,000 "));
    }

    [Test]
    public async Task FieldsOnSameLineAreSeparatedBySingleSpace()
    {
        var inventory = GetMockInventory();
        inventory.ChestName = "Inventory";
        // TAG already ends with a space, NONE adds nothing, the key fields have no trailing space
        inventory.Settings = new DescriptionSetting
        {
            Fields = [[DescriptionField.TAG, DescriptionField.NONE, DescriptionField.MEDIAN_KEY, DescriptionField.ITEM_KEY]]
        };
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), default))
            .Returns<IEnumerable<SaveAuction>, bool>((items, _) => Task.FromResult(items.Select(_ =>
                new Coflnet.Sky.Sniper.Client.Model.PriceEstimate { MedianKey = "median_key", ItemKey = "item_key" }).ToList()));

        var result = (await service.GetModifications(inventory, "test", "")).ToList();

        Assert.That(result[20].Single().Value, Is.EqualTo("KISMET_FEATHER Med-Key: median_key Item-Key: item_key"));
    }

    [TestCase(5_000_000, 0, "item_key", "§7Est. listing fee: §e50K")]
    [TestCase(50_000_000, 0, "item_key", "§7Est. listing fee: §e1M")]
    [TestCase(200_000_000, 0, "item_key", "§7Est. listing fee: §e5M")]
    [TestCase(5_000_000, 50_000_000, "item_key", "§7Est. listing fee: §e1M")] // the AI estimate goes first
    [TestCase(5_000_000, 0, null, null)] // bazaar items have a price but no key
    [TestCase(0, 0, "item_key", null)]
    [TestCase(5_000_000, 50_000_000, "item_key", "fee 1M", "fee {EstimatedAhFee}")]
    public async Task EstimatedAhFeeUsesTheRecommendedPrice(long median, double aiEstimate, string itemKey, string expected, string format = null)
    {
        var inventory = GetMockInventory();
        inventory.ChestName = "Inventory";
        inventory.Settings = new DescriptionSetting { Fields = format == null ? [[DescriptionField.EstimatedAhFee]] : [], CustomFormat = format };
        // only answers if the AI estimate is requested
        sniperClient.Setup(s => s.GetInventoryPrices(It.IsAny<IEnumerable<SaveAuction>>(), true))
            .Returns<IEnumerable<SaveAuction>, bool>((items, _) => Task.FromResult(items.Select(_ =>
                new Coflnet.Sky.Sniper.Client.Model.PriceEstimate { Median = median, SelfLearningEstimatedValue = aiEstimate, ItemKey = itemKey }).ToList()));

        var result = (await service.GetModifications(inventory, "test", "")).ToList();

        Assert.That(result[20].SingleOrDefault()?.Value, Is.EqualTo(expected));
    }

    [Test]
    public void FullCraftCost_PetWithoutLevelInNameOrDescription_DoesNotThrow()
    {
        // Synthetic/crafted pet auctions (e.g. PET_SIZED_CUPCAKE used internally for craft cost)
        // have no "Lvl" in their name and are not part of auctionRepresent, so the description
        // fallback yields null. CleanItemprice must not call Regex.Match on a null input.
        var cost = service.FullCraftCost(new SaveAuction() { Tag = "PET_SIZED_CUPCAKE", ItemName = "Pet-Sized Cupcake", Tier = Tier.COMMON }, new()
        {
            allCrafts = new(),
            itemPrices = new() { { "PET_SIZED_CUPCAKE", 5_000 } },
            auctionRepresent = new()
        });
        cost.obtainPrice.Should().Be(5_000);
    }

    [TestCase(false, 7_000)]
    [TestCase(true, 6_000)]
    public void FullCraftCost_BuyOrderSettingSwitchesModifierPrice(bool buyOrderPrices, long expected)
    {
        var pet = new SaveAuction
        {
            Tag = "PET_SIZED_CUPCAKE",
            ItemName = "Pet-Sized Cupcake",
            Tier = Tier.COMMON,
            ItemCreatedAt = DateTime.UtcNow,
            FlatenedNBT = new() { { "heldItem", "PET_ITEM_TEST" } }
        };
        var cost = service.FullCraftCost(pet, new()
        {
            inventory = new() { Settings = new DescriptionSetting { BuyOrderPrices = buyOrderPrices } },
            allCrafts = new(),
            itemPrices = new() { { "PET_SIZED_CUPCAKE", 5_000 } },
            bazaarPrices = new Dictionary<string, ItemPrice>
            {
                { "PET_ITEM_TEST", new() { BuyPrice = 2_000, SellPrice = 1_000 } }
            }.ToImmutableDictionary(),
            auctionRepresent = new()
        });
        cost.summary.Should().Be(expected);
    }

    [TestCase("PET_ITEM_TIER_BOOST", Tier.LEGENDARY, "EPIC", 180)]
    [TestCase("PET_ITEM_TIER_BOOST", Tier.EPIC, "RARE", 110)]
    [TestCase("PET_ITEM_TIER_BOOST", Tier.EPIC, "EPIC", 180)] // rarity was read from nbt
    [TestCase("PET_ITEM_TEST", Tier.LEGENDARY, "LEGENDARY", 251)]
    public void FullCraftCost_TierBoostedPetUsesRealRarity(string heldItem, Tier displayed, string nbtTier, long expected)
    {
        var cost = service.FullCraftCost(new SaveAuction
        {
            Tag = "PET_ENDER_DRAGON",
            ItemName = "[Lvl 100] Ender Dragon",
            Tier = displayed,
            ItemCreatedAt = DateTime.UtcNow,
            FlatenedNBT = new() { { "tier", nbtTier }, { "heldItem", heldItem } }
        }, new()
        {
            allCrafts = new(),
            itemPrices = new()
            {
                { "PET_ENDER_DRAGON_RARE_100", 30 },
                { "PET_ENDER_DRAGON_EPIC_100", 100 },
                { "PET_ENDER_DRAGON_LEGENDARY_100", 250 }
            },
            bazaarPrices = new Dictionary<string, ItemPrice>
            {
                { "PET_ITEM_TIER_BOOST", new() { BuyPrice = 80, SellPrice = 80 } },
                { "PET_ITEM_TEST", new() { BuyPrice = 1, SellPrice = 1 } }
            }.ToImmutableDictionary(),
            auctionRepresent = new()
        });
        cost.summary.Should().Be(expected);
    }

    [Test]
    public void FullCraftCost_ModifierPriceFallsBackToSellPriceWhenNoSellOffers()
    {
        // default mode wants BuyPrice, but the modifier item has no sell offers (BuyPrice 0),
        // so it should fall back to SellPrice instead of pricing the modifier at 0
        var pet = new SaveAuction
        {
            Tag = "PET_SIZED_CUPCAKE",
            ItemName = "Pet-Sized Cupcake",
            Tier = Tier.COMMON,
            ItemCreatedAt = DateTime.UtcNow,
            FlatenedNBT = new() { { "heldItem", "PET_ITEM_TEST" } }
        };
        var cost = service.FullCraftCost(pet, new()
        {
            inventory = new() { Settings = new DescriptionSetting { BuyOrderPrices = false } },
            allCrafts = new(),
            itemPrices = new() { { "PET_SIZED_CUPCAKE", 5_000 } },
            bazaarPrices = new Dictionary<string, ItemPrice>
            {
                { "PET_ITEM_TEST", new() { BuyPrice = 0, SellPrice = 1_000 } }
            }.ToImmutableDictionary(),
            auctionRepresent = new()
        });
        cost.summary.Should().Be(6_000);
    }

    [Test]
    public void FullCraftCost_MissingCleanPrice_UsesExactMedianInsteadOfInvalidCraftCost()
    {
        var sealRing = new SaveAuction
        {
            Tag = "SEAL_RING",
            ItemName = "Seal Ring",
            Tier = Tier.RARE,
            ItemCreatedAt = DateTime.UtcNow
        };
        var data = new DataContainer
        {
            auctionRepresent = [(sealRing, [])],
            PriceEst =
            [
                new()
                {
                    ItemKey = "SEAL_RING",
                    MedianKey = "SEAL_RING",
                    Median = 8_300_000
                }
            ],
            allCrafts = new()
            {
                ["SEAL_RING"] = new() { CraftCost = 5_120_000_000 }
            },
            bazaarPrices = ImmutableDictionary<string, ItemPrice>.Empty,
            itemPrices = new()
        };

        var cost = service.FullCraftCost(sealRing, data);

        cost.obtainPrice.Should().Be(8_300_000);
        cost.summary.Should().Be(8_300_000);
        cost.craftPrice.Should().Be(5_120_000_000);
    }

    [Test]
    public void ParseDungeonChest()
    {
        var data = File.ReadAllText("MockObjects/dungeonChest.json");
        var auctions = service.GetAuctionsFromNbt(data);
        Console.WriteLine(JsonConvert.SerializeObject(auctions.Take(9 * 6), Formatting.Indented));
        auctions[11].auction.Tag.Should().Be("ENCHANTMENT_ULTIMATE_WISDOM_1");
        auctions[12].auction.Tag.Should().Be("ENCHANTMENT_ULTIMATE_BANK_2");
        auctions[13].auction.Tag.Should().Be("ENCHANTMENT_ULTIMATE_LAST_STAND_1");
        auctions[14].auction.Tag.Should().Be("ESSENCE_UNDEAD");
        auctions[14].auction.Count.Should().Be(47);
        auctions[15].auction.Tag.Should().Be("ESSENCE_WITHER");
        auctions[15].auction.Count.Should().Be(31);
        auctions[31].auction.Tag.Should().Be("SKYBLOCK_CLAIM_CHEST");
        Coflnet.Sky.Api.Services.Description.DungeonChestInfo
            .GetCostFromDungeonChest(auctions.Select(a => (a.auction, a.desc)).ToList()).Should().Be(1_000_000);
    }

    [TestCase("DRILL", 5_000_000)]
    [TestCase("PROMISING_PICKAXE", 0)]
    public void IgnoresEnchantOnPromising(string tag, int price)
    {
        var enchantVal = service.GetEnchantBreakdown(new SaveAuction() { Tag = tag, Enchantments = [new Enchantment(Enchantment.EnchantmentType.efficiency, 6)] }, new Dictionary<string,ItemPrice>()
        {
            {"SIL_EX",new(){
                BuyPrice = 5_000_000, SellPrice = 4_900_000,
            }}
        });
        enchantVal.Sum(e => e.Item2).Should().Be(price);
    }

    [Test]
    public void EnchantBreakdownUsesBuyOrderPriceWhenEnabled()
    {
        // the immutable snapshot is cached per pricing mode, alternating modes must not mix them up
        var bazaar = new Dictionary<string, ItemPrice>
        {
            { "SIL_EX", new() { BuyPrice = 5_000_000, SellPrice = 4_900_000 } }
        }.ToImmutableDictionary();
        var auction = new SaveAuction() { Tag = "DRILL", Enchantments = [new Enchantment(Enchantment.EnchantmentType.efficiency, 6)] };

        service.GetEnchantBreakdown(auction, bazaar, false).Sum(e => e.Item2).Should().Be(5_000_000);
        service.GetEnchantBreakdown(auction, bazaar, true).Sum(e => e.Item2).Should().Be(4_900_000);
        service.GetEnchantBreakdown(auction, bazaar, false).Sum(e => e.Item2).Should().Be(5_000_000);
    }

    [Test]
    public void EnchantBreakdownFallsBackToSellPriceWhenNoSellOffers()
    {
        // fresh dictionary instance: the lookup is cached per ImmutableDictionary, must not reuse
        // the one from EnchantBreakdownUsesBuyOrderPriceWhenEnabled
        var bazaar = new Dictionary<string, ItemPrice>
        {
            { "SIL_EX", new() { BuyPrice = 0, SellPrice = 4_900_000 } }
        }.ToImmutableDictionary();
        var auction = new SaveAuction() { Tag = "DRILL", Enchantments = [new Enchantment(Enchantment.EnchantmentType.efficiency, 6)] };

        // default mode (useBuyOrderPrices: false) wants BuyPrice, but there are no sell offers (0)
        // so it should fall back to SellPrice
        service.GetEnchantBreakdown(auction, bazaar, false).Sum(e => e.Item2).Should().Be(4_900_000);
    }

    [TestCase(false, "§7Enchants: §e5,000,000 ")]
    [TestCase(true, "§7Enchants: §e4,900,000 ")]
    public void EnchantFieldHonoursBuyOrderSetting(bool buyOrderPrices, string expected)
    {
        var data = new Coflnet.Sky.Api.Services.Description.DataContainer
        {
            inventory = new InventoryDataWithSettings { Settings = new DescriptionSetting { BuyOrderPrices = buyOrderPrices } },
            bazaarPrices = new Dictionary<string, ItemPrice>
            {
                { "SIL_EX", new() { BuyPrice = 5_000_000, SellPrice = 4_900_000 } }
            }.ToImmutableDictionary()
        };
        var builder = new System.Text.StringBuilder();

        service.AddEnchantCost(new SaveAuction() { Tag = "DRILL", Enchantments = [new Enchantment(Enchantment.EnchantmentType.efficiency, 6)] }, builder, data);

        builder.ToString().Should().Be(expected);
    }

    [TestCase(false, "50.0")]
    [TestCase(true, "40.0")]
    public void SkyblockGemsValue_DefaultUsesBuyPrice_SettingUsesSellPrice(bool buyOrderPrices, string expectedPerGem)
    {
        // previously-wrong site: this always read SellPrice regardless of the user's setting
        var auction = new SaveAuction { Tag = "GEMSTONE_ITEM", Count = 1 };
        var data = new Coflnet.Sky.Api.Services.Description.DataContainer
        {
            auctionRepresent = new() { (auction, new[] { "§7100 SkyBlock Gems" }) },
            PriceEst = new() { new Coflnet.Sky.Sniper.Client.Model.PriceEstimate() },
            bazaarPrices = new Dictionary<string, ItemPrice>
            {
                { "GEMSTONE_ITEM", new() { BuyPrice = 5_000, SellPrice = 4_000 } }
            }.ToImmutableDictionary(),
            mods = new() { new() },
            modService = service,
            inventory = new() { Settings = new DescriptionSetting { BuyOrderPrices = buyOrderPrices } }
        };

        new SkyblockGemsValue().Apply(data);

        data.mods[0].Should().ContainSingle();
        data.mods[0][0].Value.Should().Contain(expectedPerGem);
    }

    private static IEnumerable<TestCaseData> MatchingModifierCases()
    {
        // the catch-all goal guide always matches last
        // "Bazaar Orders" satisfies both "Bazaar Orders$" and "^Bazaar " (which only needs the trailing space)
        yield return new TestCaseData("Bazaar Orders", new[] { typeof(BazaarOrderAdjust), typeof(BazaarInfo), typeof(GoalGuideModifier) });
        // 4 leading spaces also satisfy the 2-space "You  " prefix used for auction house highlighting
        yield return new TestCaseData("You    Trade", new[] { typeof(TradeInfoDisplay), typeof(AuctionHouseHighlighting), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Create BIN Auction", new[] { typeof(ListPriceRecommend), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Auctions Browser", new[] { typeof(FlipOnNextPage), typeof(StartedAgoToEndsIn), typeof(AuctionHouseHighlighting), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Community Shop", new[] { typeof(BitsCoinValue), typeof(SkyblockGemsValue), typeof(GoalGuideModifier) });
        yield return new TestCaseData(null, new[] { typeof(InventoryInfo), typeof(GoalGuideModifier) }); // null chest name falls back to "Crafting"
        yield return new TestCaseData("Pet - Round 3", new[] { typeof(DarkAuctionPetAdjust), typeof(GoalGuideModifier) });
        yield return new TestCaseData("(1/2) Fish Family", new[] { typeof(FishFamilyCalculator), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Obsidian Chest", new[] { typeof(DungeonChestInfo), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Paid Chest", new[] { typeof(KuudraChestInfo), typeof(GoalGuideModifier) });
        yield return new TestCaseData("Something ➜ Instant Buy", new[] { typeof(BazaarPriceUpdater), typeof(InstantBuyMaxAmount), typeof(GoalGuideModifier) });
    }

    [TestCaseSource(nameof(MatchingModifierCases))]
    public void GetMatchingModifiers_ReturnsExpectedModifierTypesInOrder(string chestName, Type[] expectedTypes)
    {
        var matches = service.GetMatchingModifiers(chestName);

        matches.Select(m => m.Modifier.GetType()).Should().Equal(expectedTypes);
    }

    [Test]
    public void ChestNamePatterns_AllRegexesAreNonNull()
    {
        typeof(ChestNamePatterns).GetProperties(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            .Where(p => p.PropertyType == typeof(System.Text.RegularExpressions.Regex))
            .Should().NotBeEmpty()
            .And.OnlyContain(p => p.GetValue(null) != null);
    }
#pragma warning restore CS1591 // Missing XML comment for publicly visible type or member

    /* [Test]
     public async Task GetsAbilityScrolls()
     {
         var json = """
         {"id":null,"itemName":"§f§f§dHeroic Hyperion §6✪§6✪§6✪§6✪§6✪§c➍","tag":"HYPERION",
             "extraAttributes": {
         "rarity_upgrades": 1,
         "stats_book": 10396,
         "modifier": "heroic",
         "art_of_war_count": 1,
         "upgrade_level": 9,
         "uuid": "3762c473-0ac3-4ff4-9ec0-569774104c85",
         "ability_scroll": [
             "IMPLOSION_SCROLL",
             "SHADOW_WARP_SCROLL",
             "WITHER_SHIELD_SCROLL"
         ],
         "hot_potato_count": 15,
         "gems": {
             "COMBAT_0": "PERFECT",
             "unlocked_slots": [
                 "COMBAT_0",
                 "DEFENSIVE_0",
                 "SAPPHIRE_0"
             ],
             "COMBAT_0_gem": "SAPPHIRE",
             "SAPPHIRE_0": "PERFECT"
         },
         "champion_combat_xp": 6687558.162825049,
         "uid": "569774104c85",
         "timestamp": 1695996960000,
         "tier": 8
         }}
         """;
         var parsed = JsonConvert.DeserializeObject<ItemRepresent>(json);
         var service = new ModDescriptionService(null, null, null, null, null, null, null, null, null, null, null, null, null, new(null, null), null);
         var controller = new Coflnet.Sky.Api.Controller.ModController(null, null, null, null, service, null, null, null, new AuctionConverter(null, null));
         var result = await controller.GetPricingBreakdown(new[] { parsed });
         var breakdown = result.First().craftPrice;
         Assert.That(14, Is.EqualTo(breakdown.Count()), JsonConvert.SerializeObject(breakdown, Formatting.Indented));
         Assert.That(breakdown.Select(b => b.ItemTag), Has.Member("IMPLOSION_SCROLL"));
     }

     [Test]
     public void ParsesAttributesFromItem()
     {
         var json = """
         {"id":null,"itemName":"§f§f§6Aurora Chestplate","tag":"AURORA_CHESTPLATE","extraAttributes":{"attributes":{"veteran":1,"mana_regeneration":2},"uid":"e308b5733897","boss_tier":1,"uuid":"3b49ada2-3f4a-4aea-874b-e308b5733897","timestamp":1706160188547,"tier":5},"enchantments":null}
         """;
         var item = JsonConvert.DeserializeObject<Item>(json);
         var auction = new SaveAuction() { };
         auction.SetFlattenedNbt(NBT.FlattenNbtData(item.ExtraAttributes));
         Assert.That("1", Is.EqualTo(auction.FlatenedNBT.GetValueOrDefault("veteran")), JsonConvert.SerializeObject(auction.FlatenedNBT, Formatting.Indented));
     }*/

    [Test]
    public void DefaultLoreFieldIsNotReportedAsInvalidDescriptionType()
    {
        var logger = new Mock<ILogger<ModDescriptionService>>();
        service.logger = logger.Object;
        var data = new DataContainer { PriceEst = new() { new Coflnet.Sky.Sniper.Client.Model.PriceEstimate() } };
        var method = typeof(ModDescriptionService).GetMethod("AddFieldToBuilder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        // the unknown type error is only logged for 1 in 100 calls, repeat until it would have fired
        for (int i = 0; i < 3000; i++)
            method.Invoke(service, new object[] { new SaveAuction(), 0, data, new System.Text.StringBuilder(), DescriptionField.DefaultLore });

        logger.Verify(l => l.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<System.Exception>(), It.IsAny<System.Func<It.IsAnyType, System.Exception, string>>()), Times.Never);
    }

    private async Task<UpdateMessage> PublishInventoryAsSession()
    {
        UpdateMessage produced = null;
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced = m);
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.TAG]], Disabled = true }
        };
        await service.GetModifications(inventory, "player", "sid");
        return produced;
    }

    private void SetupBoundUser(string userId = "user-1") =>
        service.UserBindingFactory = _ => Task.FromResult(SelfUpdatingValue<string>.CreateNoUpdate(userId));

    [Test]
    public async Task LoggedInUserWithSlowAccountInfoPublishesWithBindingUserIdWithoutWaiting()
    {
        SetupSignedOutUser();
        SetupBoundUser();
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "accountInfo", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Delay(3000);
                return new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null);
            });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var produced = await PublishInventoryAsSession();

        produced.UserId.Should().Be("user-1");
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task LoggedInUserWithoutAccountInfoRecordStillGetsUserId()
    {
        SetupSignedOutUser();
        SetupBoundUser();

        var produced = await PublishInventoryAsSession();

        produced.UserId.Should().Be("user-1");
    }

    [Test]
    public async Task PublishedUpdateKeepsTheRequestStartTime()
    {
        SetupSignedOutUser();
        SetupBoundUser();
        var before = DateTime.UtcNow;
        settingsApi.Setup(api => api.GetSettingWithHttpInfoAsync(It.IsAny<string>(), "accountInfo", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await Task.Delay(400);
                return new Coflnet.Sky.Settings.Client.Client.ApiResponse<string>(System.Net.HttpStatusCode.NoContent, null);
            });

        var produced = await PublishInventoryAsSession();

        produced.ReceivedAt.Should().BeBefore(before.AddMilliseconds(300));
    }

    [Test]
    public async Task SignedOutUserPublishesWithoutUserIdAndWithoutRetry()
    {
        SetupSignedOutUser();
        var calls = 0;
        service.UserBindingFactory = _ => { calls++; return Task.FromResult(SelfUpdatingValue<string>.CreateNoUpdate((string)null)); };
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(DisabledInstanceSettings()));

        var produced = await PublishInventoryAsSession();

        calls.Should().Be(1);
        produced.UserId.Should().BeNull();
    }

    [Test]
    public async Task FaultedSettingsLoadIsRetriedOnlyOffTheResponsePath()
    {
        SetupSignedOutUser();
        var calls = 0;
        service.UserBindingFactory = async _ =>
        {
            if (++calls == 1)
            {
                await Task.Delay(400);
                throw new InvalidOperationException("settings unavailable");
            }
            return SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        };

        var (produced, responded) = await PublishInventoryAsSessionDelayed();

        responded.Should().BeLessThan(TimeSpan.FromMilliseconds(700), "the response path makes a single attempt");
        (await produced).UserId.Should().Be("user-1");
        calls.Should().Be(2);
    }

    [Test]
    public async Task TimedOutSettingsLoadIsNotWaitedOnTwice()
    {
        SetupSignedOutUser();
        var calls = 0;
        service.UserBindingFactory = _ => { calls++; return new TaskCompletionSource<SelfUpdatingValue<string>>().Task; };
        service.PublishUserIdTimeout = TimeSpan.FromMilliseconds(300);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var (produced, responded) = await PublishInventoryAsSessionDelayed();

        responded.Should().BeLessThan(TimeSpan.FromMilliseconds(1300));
        (await produced).UserId.Should().BeNull();
        calls.Should().Be(1);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(3000));
    }

    [Test]
    public async Task SlowSettingsLookupStillPublishesWithUserId()
    {
        SetupSignedOutUser();
        var calls = 0;
        service.UserBindingFactory = async _ =>
        {
            calls++;
            await Task.Delay(2000);
            return SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        };

        var (produced, _) = await PublishInventoryAsSessionDelayed();

        (await produced).UserId.Should().Be("user-1");
        calls.Should().Be(1, "the publish joins the in-flight lookup");
    }

    [Test]
    public async Task LoreResponseDoesNotWaitForTheDelayedPublish()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = async _ =>
        {
            await Task.Delay(2000);
            return SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        };

        var (produced, responded) = await PublishInventoryAsSessionDelayed();

        responded.Should().BeLessThan(TimeSpan.FromMilliseconds(1500));
        produced.IsCompleted.Should().BeFalse();
        (await produced).UserId.Should().Be("user-1");
    }

    [Test]
    public async Task NotLoggedInSessionPublishesWithoutUserIdAndIsCounted()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = _ => Task.FromResult(SelfUpdatingValue<string>.CreateNoUpdate((string)null));
        instanceClient.Setup(c => c.GetDescription(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(InstanceSettingsResult.Found(DisabledInstanceSettings()));
        var before = PublishWithoutUserCount("not_logged_in");

        var produced = await PublishInventoryAsSession();

        produced.UserId.Should().BeNull();
        PublishWithoutUserCount("not_logged_in").Should().Be(before + 1);
    }

    [Test]
    public async Task ThrowingSettingsLookupStillPublishes()
    {
        SetupSignedOutUser();
        var calls = 0;
        service.UserBindingFactory = _ => { calls++; throw new InvalidOperationException("settings unavailable"); };
        var before = PublishWithoutUserCount("error");

        var (produced, _) = await PublishInventoryAsSessionDelayed();

        (await produced).UserId.Should().BeNull();
        calls.Should().Be(2, "one attempt on the response path and one for the delayed publish");
        PublishWithoutUserCount("error").Should().Be(before + 1);
    }

    [Test]
    public async Task DelayedPublishesPastTheCapArePublishedImmediatelyAndCounted()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = _ => new TaskCompletionSource<SelfUpdatingValue<string>>().Task;
        service.PublishUserIdTimeout = TimeSpan.FromSeconds(30);
        service.MaxPendingPublishBytes = 1;
        var before = PublishWithoutUserCount("over_cap");

        var (produced, _) = await PublishInventoryAsSessionDelayed();

        (await produced).UserId.Should().BeNull();
        PublishWithoutUserCount("over_cap").Should().Be(before + 1);
        service.PendingPublishesForTests.Should().Be(0);
        service.PendingPublishBytesForTests.Should().Be(0);
    }

    [Test]
    public async Task LargeAttributeValuesCountTowardsTheBudget()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = _ => new TaskCompletionSource<SelfUpdatingValue<string>>().Task;
        service.PublishUserIdTimeout = TimeSpan.FromSeconds(30);
        service.MaxPendingPublishBytes = 50_000;
        var before = PublishWithoutUserCount("over_cap");
        var produced = new TaskCompletionSource<UpdateMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced.TrySetResult(m));
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU", 30_000),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.TAG]], Disabled = true }
        };

        await service.GetModifications(inventory, "player", "sid");

        (await produced.Task.WaitAsync(TimeSpan.FromSeconds(5))).UserId.Should().BeNull();
        PublishWithoutUserCount("over_cap").Should().Be(before + 1);
        service.PendingPublishBytesForTests.Should().Be(0);
    }

    [Test]
    public void ValueEstimateCountsStringsArraysAndLists()
    {
        ModDescriptionService.EstimateValueBytes(new string('x', 1000), 0).Should().BeGreaterThan(2000);
        ModDescriptionService.EstimateValueBytes(new int[1000], 0).Should().BeGreaterThan(4000);
        ModDescriptionService.EstimateValueBytes(new List<object>(Enumerable.Repeat<object>(new string('x', 100), 100)), 0).Should().BeGreaterThan(20_000);
    }

    [Test]
    public void PendingPublishBudgetDefaultsTo64Megabytes()
    {
        service.MaxPendingPublishBytes.Should().Be(64L * 1024 * 1024);
    }

    [Test]
    public async Task SuccessfulDelayedPublishReleasesTheBudget()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = async _ =>
        {
            await Task.Delay(1000);
            return SelfUpdatingValue<string>.CreateNoUpdate("user-1");
        };

        var (produced, _) = await PublishInventoryAsSessionDelayed();
        await produced;

        await WaitForBudgetRelease();
    }

    [Test]
    public async Task TimedOutDelayedPublishReleasesTheBudget()
    {
        SetupSignedOutUser();
        service.UserBindingFactory = _ => new TaskCompletionSource<SelfUpdatingValue<string>>().Task;
        service.PublishUserIdTimeout = TimeSpan.FromMilliseconds(200);

        var (produced, _) = await PublishInventoryAsSessionDelayed();
        await produced;

        await WaitForBudgetRelease();
    }

    [Test]
    public async Task DelayedPublishReleasesTheBudgetWhenProduceThrows()
    {
        SetupSignedOutUser();
        var lookupGate = new TaskCompletionSource<SelfUpdatingValue<string>>();
        service.UserBindingFactory = _ => lookupGate.Task;
        var called = new TaskCompletionSource();
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>()))
            .Callback<string, UpdateMessage>((_, _) => called.TrySetResult())
            .Throws(new InvalidOperationException("kafka down"));
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.TAG]], Disabled = true }
        };

        await service.GetModifications(inventory, "player", "sid");
        service.PendingPublishesForTests.Should().Be(1);
        lookupGate.SetResult(SelfUpdatingValue<string>.CreateNoUpdate("user-1"));
        await called.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await WaitForBudgetRelease();
    }

    private async Task WaitForBudgetRelease()
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((service.PendingPublishesForTests != 0 || service.PendingPublishBytesForTests != 0) && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        service.PendingPublishesForTests.Should().Be(0);
        service.PendingPublishBytesForTests.Should().Be(0);
    }

    private static double PublishWithoutUserCount(string reason) =>
        ModDescriptionService.PublishWithoutUserForTests.WithLabels(reason).Value;

    private async Task<(Task<UpdateMessage> Produced, TimeSpan Responded)> PublishInventoryAsSessionDelayed()
    {
        var produced = new TaskCompletionSource<UpdateMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        stateUpdates.Setup(s => s.Produce("player", It.IsAny<UpdateMessage>())).Callback<string, UpdateMessage>((_, m) => produced.TrySetResult(m));
        service.DeserializedCache.LastUpdate = DateTime.UtcNow;
        var inventory = new InventoryDataWithSettings
        {
            ChestName = "Inventory", FullInventoryNbt = TwoSlotInventoryNbt("SKYBLOCK_MENU"),
            Settings = new DescriptionSetting { Fields = [[DescriptionField.TAG]], Disabled = true }
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await service.GetModifications(inventory, "player", "sid");
        return (produced.Task.WaitAsync(TimeSpan.FromSeconds(10)), watch.Elapsed);
    }
}
