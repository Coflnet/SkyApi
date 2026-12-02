using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Netowrth;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Api.Services;
/// <summary>Provides networth operations.</summary>
public class NetworthService
{
    /// <summary>Decompressed NBT bytes all inventories of one request may have together.</summary>
    public const long MaxNbtBytesPerRequest = 16 * 1024 * 1024;
    /// <summary>
    /// NBT tags all inventories of one request may have together. The gateway caps request bodies at 1 MiB and our most
    /// compressible real sample has 2,535 tags in 6,100 base64 characters, so a full body holds about 436,000 tags.
    /// That is an estimate from one sample, not a guarantee.
    /// </summary>
    public const long MaxNbtTagsPerRequest = 600_000;
    /// <summary>Item slots (empty ones included) of all inventories and nested backpacks of one request.</summary>
    public const long MaxItemSlotsPerRequest = 20_000;

    private readonly ModDescriptionService modDescriptionService;

    /// <summary>Initializes a new instance of the <see cref="NetworthService"/> class.</summary>
    public NetworthService(ModDescriptionService modDescriptionService)
    {
        this.modDescriptionService = modDescriptionService;
    }

    /// <summary>Gets networth.</summary>
    public async Task<NetworthBreakDown> GetNetworth(Profile profile)
    {
        var networth = new NetworthBreakDown();
        var budget = CreateRequestBudget();
        foreach (var member in profile.members)
        {
            var value = await GetMemberValue(member.Value, budget);
            networth.Member.Add(member.Key, value);
        }
        networth.FullValue = networth.Member.Sum(m => m.Value.FullValue);

        if (profile.banking != null)
            networth.FullValue += (long)profile.banking.balance;

        return networth;
    }

    private static NbtReadBudget CreateRequestBudget() => new(MaxNbtBytesPerRequest, MaxNbtTagsPerRequest, MaxItemSlotsPerRequest);

    private async Task<MemberValue> GetMemberValue(Member member, NbtReadBudget budget)
    {
        MemberValue networth = new();
        List<(string Key, SaveAuction auction)> flatten = GetItemsInInventories(member, budget);
        var prices = await modDescriptionService.GetPrices(flatten.Select(f => f.auction).ToList());
        var combined = flatten.Zip(prices, (f, p) => (f.Key, f.auction, p)).ToList();
        var breakDownDict = networth.ValuePerCategory;
        foreach (var item in combined)
        {
            var price = item.p;
            if (price == null)
                continue;
            var auction = item.auction;
            var key = item.Key;
            var value = price.Median;
            if (breakDownDict.ContainsKey(key))
            {
                breakDownDict[key] += value;
            }
            else
            {
                breakDownDict.Add(key, value);
            }
        }
        // add essences
        foreach (var essence in member.currencies?.essence ?? new())
        {
            if (essence.Value.current == 0)
                continue;
            var price = modDescriptionService.GetItemprice("ESSENCE_" + essence.Key);
            breakDownDict.Add("essence " + essence.Key, price * essence.Value.current);
        }
        foreach (var item in member.inventory?.sacks_counts ?? new())
        {
            // the default is 0
            breakDownDict.TryGetValue("Sacks", out var current);
            var price = modDescriptionService.GetItemprice(item.Key);
            breakDownDict[item.Key] = current + price * item.Value;
        }
        if (member.currencies != null)
            breakDownDict.Add("coin purse", member.currencies.coin_purse);

        networth.FullValue = (long)breakDownDict.Sum(v => v.Value);
        return networth;
    }
    static void AddInventory(Dictionary<string, InventoryElem> inventories, Inventory inventory)
    {
        if (inventory == null)
            return;
        if (inventory.bag_contents != null)
        {
            inventories.Add("quiver", inventory.bag_contents.quiver);
            inventories.Add("fishing bag", inventory.bag_contents.fishing_bag);
            inventories.Add("talismans", inventory.bag_contents.talisman_bag);
            inventories.Add("potion bag", inventory.bag_contents.potion_bag);
        }
        inventories.Add("enderchest", inventory.ender_chest_contents ?? new());
        inventories.Add("armor", inventory.inv_armor ?? new());
        inventories.Add("equipment", inventory.equipment_contents ?? new());
        inventories.Add("personal vault", inventory.personal_vault_contents ?? new());
        inventories.Add("wardrobe", inventory.wardrobe_contents ?? new());
        foreach (var backpack in inventory.backpack_contents ?? new())
        {
            inventories.Add($"backpack {backpack.Key}", backpack.Value);
        }
    }
    /// <summary>Gets items in inventories.</summary>
    public List<(string Key, SaveAuction auction)> GetItemsInInventories(Member member)
    {
        return GetItemsInInventories(member, CreateRequestBudget());
    }

    /// <summary>Gets items in inventories, charging all decoded NBT (including nested backpacks) to <paramref name="budget"/>.</summary>
    public List<(string Key, SaveAuction auction)> GetItemsInInventories(Member member, NbtReadBudget budget)
    {
        var inventories = new Dictionary<string, InventoryElem>();
        AddInventory(inventories, member.inventory);
        var riftInenvotry = new Dictionary<string, InventoryElem>();
        AddInventory(riftInenvotry, member.rift?.inventory);
        foreach (var item in riftInenvotry)
        {
            inventories.Add($"rift {item.Key}", item.Value);
        }
        var flatten = inventories.Where(i => !string.IsNullOrEmpty(i.Value?.data))
            .SelectMany(i => modDescriptionService.GetAuctionsFromNbt(i.Value.data, budget).Select(a => (i.Key, a.auction)))
            .ToList();
        foreach (var item in flatten.ToList())
        {
            if (!(item.auction?.Tag?.EndsWith("_BACKPACK") ?? false))
                continue;
            var data = item.auction.FlatenedNBT.Where(f => f.Key.EndsWith("backpack_data")).FirstOrDefault();
            if (data.Key == null)
                continue;
            var backpack = modDescriptionService.GetAuctionsFromNbt(data.Value, budget);
            foreach (var backpackItem in backpack)
            {
                flatten.Add((item.Key + "->backpack", backpackItem.auction));
            }
        }
        foreach (var pet in member.pets_data?.pets ?? new())
        {
            var auction = new Core.SaveAuction()
            {
                Tag = $"PET_{pet.type.ToUpper()}",
                Tier = Enum.Parse<Tier>(pet.tier),
                FlatenedNBT = new Dictionary<string, string>()
                {{"exp", pet.exp.ToString()},
                {"candyUsed", pet.candyUsed.ToString()}}
            };
            if (!string.IsNullOrEmpty(pet.skin))
                auction.FlatenedNBT["skin"] = pet.skin;
            if (!string.IsNullOrEmpty(pet.heldItem))
                auction.FlatenedNBT["heldItem"] = pet.heldItem;
            if (!string.IsNullOrEmpty(pet.uuid))
                auction.FlatenedNBT["uuid"] = pet.uuid;

            flatten.Add(("Pets", auction));
        }

        return flatten;
    }
}
