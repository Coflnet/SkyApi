using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Models.Netowrth;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Newtonsoft.Json.Linq;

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
        var shardValue = member.shards?.owned?.Where(s => s?.amount_owned > 0)
            .Sum(s => (double)modDescriptionService.GetItemprice("SHARD_" + s.type) * s.amount_owned) ?? 0;
        if (shardValue > 0)
            breakDownDict["shards"] = shardValue;
        if (member.currencies != null)
            breakDownDict.Add("coin purse", member.currencies.coin_purse);

        networth.FullValue = (long)breakDownDict.Sum(v => v.Value);
        return networth;
    }

    /// <summary>Gets items in inventories.</summary>
    public List<(string Key, SaveAuction auction)> GetItemsInInventories(Member member)
    {
        return GetItemsInInventories(member, CreateRequestBudget());
    }

    /// <summary>Gets items in inventories, charging all decoded NBT (including nested backpacks) to <paramref name="budget"/>.</summary>
    public List<(string Key, SaveAuction auction)> GetItemsInInventories(Member member, NbtReadBudget budget)
    {
        var flatten = new List<(string Key, SaveAuction auction)>();
        void Add(string key, string data)
        {
            if (!string.IsNullOrEmpty(data))
                flatten.AddRange(modDescriptionService.GetAuctionsFromNbt(data, budget)
                    .Where(a => a.auction?.Tag != "SKYBLOCK_MENU").Select(a => (key, a.auction)));
        }

        void AddInventory(Inventory inventory, string prefix = "")
        {
            if (inventory == null)
                return;
            var bags = inventory.bag_contents;
            Add(prefix + "inventory", inventory.inv_contents?.data);
            Add(prefix + "quiver", bags?.quiver?.data);
            Add(prefix + "fishing bag", bags?.fishing_bag?.data);
            Add(prefix + "talismans", bags?.talisman_bag?.data);
            Add(prefix + "potion bag", bags?.potion_bag?.data);
            Add(prefix + "sacks bag", bags?.sacks_bag?.data);
            Add(prefix + "enderchest", inventory.ender_chest_contents?.data);
            Add(prefix + "armor", inventory.inv_armor?.data);
            Add(prefix + "equipment", inventory.equipment_contents?.data);
            Add(prefix + "personal vault", inventory.personal_vault_contents?.data);
            Add(prefix + "wardrobe", inventory.wardrobe_contents?.data);
            foreach (var backpack in inventory.backpack_contents ?? [])
                Add(prefix + $"backpack {backpack.Key}", backpack.Value?.data);
        }

        void AddSets(string key, Dictionary<string, object> sets)
        {
            // Only object values contain gear. The equipped_set marker and set IDs are numbers.
            foreach (var set in (sets ?? []).Values.OfType<JObject>())
                foreach (var slot in set.Values().OfType<JObject>())
                    Add(key, (string)slot["data"]);
        }

        AddInventory(member.inventory);
        AddInventory(member.rift?.inventory, "rift ");
        Add("carnival masks", member.shared_inventory?.carnival_mask_inventory_contents?.data);
        AddSets("armor loadouts", member.loadout?.armor);
        AddSets("equipment loadouts", member.loadout?.equipment);
        foreach (var item in flatten.ToList())
        {
            if (!(item.auction?.Tag?.EndsWith("_BACKPACK") ?? false))
                continue;
            var data = item.auction.FlatenedNBT.FirstOrDefault(f => f.Key.EndsWith("backpack_data"));
            Add(item.Key + "->backpack", data.Value);
        }
        // The icons are the backpacks themselves. Their contents were already read from backpack_contents.
        foreach (var icon in (member.inventory?.backpack_icons ?? []).Values)
            Add("backpacks", icon?.data);
        foreach (var icon in (member.rift?.inventory?.backpack_icons ?? []).Values)
            Add("rift backpacks", icon?.data);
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
