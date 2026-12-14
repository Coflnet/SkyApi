using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.Items.Client.Api;
using fNbt.Tags;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services;

/// <summary>Defines item skin storage operations.</summary>
public interface IItemSkinHandler
{
    /// <summary>Stores an item skin when it has not been saved yet.</summary>
    void StoreIfNeeded(string tag, NbtCompound compound, string nbtTag = null);
}
/// <summary>Caches and stores item skins.</summary>
public class ItemSkinHandler : BackgroundService, IItemSkinHandler
{
    private static readonly ActivitySource ActivitySource = new(nameof(ItemSkinHandler));
    private readonly Sky.Items.Client.Api.IItemsApi itemsApi;
    private readonly ConcurrentDictionary<string, SkinState> skinTags = new();

    private enum SkinState { Eligible, NameAttempted, TextureAttempted }

    /// <summary>Initializes a new instance of the <see cref="ItemSkinHandler"/> class.</summary>
    public ItemSkinHandler(IItemsApi itemsApi)
    {
        this.itemsApi = itemsApi;
    }

    /// <summary>How often the list of items without icon is reloaded; also the minimum gap between two pushes for the same tag.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await RefreshAsync();
            await Task.Delay(RefreshInterval, stoppingToken);
        }
    }

    /// <summary>
    /// Reloads the items without icon. A failed refresh keeps the previous list.
    /// </summary>
    internal async Task RefreshAsync()
    {
        try
        {
            using var activity = ActivitySource.StartActivity("UpdateSkins");
            var response = await itemsApi.ItemsNoiconGetWithHttpInfoAsync();
            var items = JsonConvert.DeserializeObject<List<Sky.Items.Client.Model.Item>>(response.RawContent.Replace("SUPREME", "DIVINE"));
            ApplyNoIconList(items.Select(i => i.Tag));
            Console.WriteLine($"found {skinTags.Count} items without skins");
        }
        catch (Exception e)
        {
            dev.Logger.Instance.Error(e, "updating skins");
        }
    }

    /// <summary>
    /// Makes every tag of the list eligible for one push again and forgets tags that are no longer listed.
    /// </summary>
    internal void ApplyNoIconList(IEnumerable<string> tags)
    {
        var current = tags.Where(t => t != null).ToHashSet();
        foreach (var known in skinTags.Keys)
        {
            if (!current.Contains(known))
                skinTags.TryRemove(known, out _);
        }
        foreach (var tag in current)
        {
            skinTags.AddOrUpdate(tag, SkinState.Eligible, (_, _) => SkinState.Eligible);
        }
    }


    /// <inheritdoc/>
    public void StoreIfNeeded(string tag, NbtCompound compound, string nbtTag = null)
    {
        _ = TryStore(tag, compound, nbtTag);
    }

    /// <summary>
    /// Claims the tag and starts the fire-and-forget push. Returns null when nothing was claimed, otherwise the push task.
    /// </summary>
    internal Task TryStore(string tag, NbtCompound compound, string nbtTag = null)
    {
        if (tag == null)
            return null;
        var genericShard = tag == "ATTRIBUTE_SHARD";
        var hasItemId = !genericShard && tag == (nbtTag ?? NBT.ItemID(compound));
        var displayName = ReadDisplayName(compound);
        if (!hasItemId && displayName == null)
            return null;
        if (genericShard && !ModDescriptionService.TryGetExactShardTagFromName(ShardName(displayName), out tag))
            return null;
        if (!skinTags.TryGetValue(tag, out var state) || state == SkinState.TextureAttempted)
            return null;
        if (hasItemId)
            displayName = ResolveSaleName(tag, displayName, compound);
        string unresolvedName = null;
        if (!genericShard && displayName != null && (!hasItemId || tag.StartsWith("SHARD_", StringComparison.Ordinal)))
        {
            var name = ShardName(displayName);
            if (!ModDescriptionService.TryGetExactShardTagFromName(name, out var exactTag))
                unresolvedName = name;
            else if (exactTag != tag)
                return null;
        }
        var skullUrl = ResolveTextureUrl(compound);
        if (skullUrl == null)
        {
            // name only: once per interval, a later sighting with a texture can still follow
            if (displayName == null || !skinTags.TryUpdate(tag, SkinState.NameAttempted, SkinState.Eligible))
                return null;
        }
        else if (!skinTags.TryUpdate(tag, SkinState.TextureAttempted, SkinState.Eligible)
            && !skinTags.TryUpdate(tag, SkinState.TextureAttempted, SkinState.NameAttempted))
            return null;
        // Keep fuzzy lookups throttled. Only an authoritative ID can stand alone.
        if (unresolvedName != null && (!hasItemId || ModDescriptionService.TryGetShardTagFromName(unresolvedName, out _)))
            return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try
            {
                await itemsApi.ItemItemTagTexturePostAsync(tag, skullUrl, displayName);
                Console.WriteLine($"updated skin/name for {tag} to {skullUrl}/{displayName}");
            }
            catch (Exception e)
            {
                dev.Logger.Instance.Error(e, "loading skin for " + tag);
            }
        });
    }

    private static string ShardName(string displayName) =>
        Regex.Replace(StripColors(displayName), @"^(?:BUY |SELL )?[0-9]+(?:,[0-9]{3})*[xX]\s+", "");

    // The shared JSON decoder drops root text and can return an error string.
    private static string ReadDisplayName(NbtCompound item)
    {
        var legacy = item.Get<NbtCompound>("tag")?.Get<NbtCompound>("display")?.Get("Name");
        var name = legacy ?? item.Get<NbtCompound>("components")?.Get("minecraft:custom_name");
        if (name is NbtString text)
            return DecodeText(text.Value);
        return legacy == null && IsCompleteNativeText(name) ? NBT.GetName(item) : null;
    }

    // The shared native decoder reads literal text and just one level of extras.
    private static bool IsCompleteNativeText(NbtTag part)
    {
        if (part is not NbtCompound component)
            return false;
        var extra = component.Get("extra");
        if (component.Get("text") is not NbtString && (extra == null || component.Count != 1))
            return false;
        return extra == null || extra is NbtList children && children.All(child =>
            child is NbtString || child is NbtCompound literal && literal.Get("text") is NbtString && !literal.Contains("extra"));
    }

    private static IEnumerable<string> ReadLore(NbtCompound item)
    {
        var legacy = item.Get<NbtCompound>("tag")?.Get<NbtCompound>("display")?.Get<NbtList>("Lore");
        var lore = legacy ?? item.Get<NbtCompound>("components")?.Get<NbtList>("minecraft:lore");
        if (lore == null || lore.Count == 0)
            return [];
        if (lore[0] is NbtString)
            return lore.Select(line => DecodeText(line.StringValue, legacy != null));
        // Stop before an unreadable line can look like a heading, spacer or name.
        return lore.TakeWhile(IsCompleteNativeText).Zip(NBT.GetLore(item), (_, text) => text);
    }

    private static string DecodeText(string value, bool legacyLore = false)
    {
        var trimmed = value.AsSpan().TrimStart();
        if (trimmed.StartsWith("[") && trimmed[1..].TrimStart() is ['{' or '"' or '[', ..])
            return null;
        if (!trimmed.StartsWith("{"))
            return value;
        if (value.Length > 4096)
            return null;
        try
        {
            using var json = JsonDocument.Parse(value, new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var text = new StringBuilder();
            if (!AppendText(json.RootElement, text))
                return null;
            var decoded = text.ToString();
            // Legacy text-only components can be headings or spacers, but not name candidates.
            if (legacyLore && !json.RootElement.TryGetProperty("extra", out _) && !IsHeadingOrBlank(PlainText(decoded)))
                return null;
            return decoded;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool AppendText(JsonElement part, StringBuilder text)
    {
        if (part.ValueKind == JsonValueKind.String)
        {
            text.Append(part.GetString());
            return true;
        }
        if (part.ValueKind != JsonValueKind.Object)
            return false;
        var hasExtra = part.TryGetProperty("extra", out var extra);
        if (part.TryGetProperty("text", out var content))
        {
            if (content.ValueKind != JsonValueKind.String)
                return false;
            AppendFormatting(part, text);
            text.Append(content.GetString());
        }
        else if (!hasExtra || part.GetPropertyCount() != 1)
            return false; // Only an extra-only wrapper can omit text.
        return !hasExtra || extra.ValueKind == JsonValueKind.Array && extra.EnumerateArray().All(child => AppendText(child, text));
    }

    private static void AppendFormatting(JsonElement part, StringBuilder text)
    {
        if (part.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String)
            text.Append(TextLine.GetColorCode(color.GetString()));
        if (part.TryGetProperty("bold", out var bold) && bold.ValueKind == JsonValueKind.True)
            text.Append("§l");
        if (part.TryGetProperty("italic", out var italic) && italic.ValueKind == JsonValueKind.True)
            text.Append("§o");
    }

    private static string StripColors(string text) =>
        Regex.Replace(text ?? "", "§[0-9a-fklmnor]", "", RegexOptions.IgnoreCase);

    private static string PlainText(string text) => StripColors(text).Trim();

    private static bool IsHeadingOrBlank(string name) =>
        name.Length == 0 || name.Equals("Fire Sale", StringComparison.OrdinalIgnoreCase);

    private static string ResolveSaleName(string tag, string displayName, NbtCompound compound)
    {
        static bool IsPlaceholder(string name) => name.Equals("UPCOMING SALE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("EXCLUSIVE ITEM", StringComparison.OrdinalIgnoreCase);

        var plain = PlainText(displayName);
        if (plain.Length == 0 || plain.StartsWith('!'))
            return null;
        if (!IsPlaceholder(plain) && !IsHeadingOrBlank(plain))
            return displayName;

        // Only the first visible line after the optional heading can be the name.
        foreach (var line in ReadLore(compound))
        {
            if (line == null)
                return null;
            var name = PlainText(line);
            if (IsHeadingOrBlank(name))
                continue;
            return !name.StartsWith('!') && !IsPlaceholder(name) && MatchesTag(name, tag) ? line : null;
        }
        return null;
    }

    private static bool MatchesTag(string name, string tag)
    {
        var words = Regex.Split(name, @"\W+");
        return tag.Split('_', StringSplitOptions.RemoveEmptyEntries).Any(word =>
            word is not ("PET" or "SKIN" or "UNIQUE" or "RUNE" or "ITEM" or "COSMETIC")
            && words.Any(candidate => candidate.Equals(word, StringComparison.OrdinalIgnoreCase)
                || word.Length >= 4 && word.All(char.IsLetter) && candidate.Contains(word, StringComparison.OrdinalIgnoreCase)));
    }

    private static string ResolveTextureUrl(NbtCompound compound)
    {
        try
        {
            var skullUrl = NBT.SkullUrl(compound);
            if (skullUrl != null)
                return skullUrl;
            if (compound.TryGet<NbtString>("id", out var idTag)
                && idTag.Value != "minecraft:player_head" && idTag.Value != "minecraft:skull"
                && idTag.Value.StartsWith("minecraft:"))
            {
                var itemName = idTag.Value.Substring(10);
                if (itemName.EndsWith("_head")) // special case for mob heads
                    return "https://mc-heads.net/head/MHF_" + itemName.Substring(0, itemName.Length - 5);
                return "https://sky.coflnet.com/static/icon/" + itemName.ToUpper();
            }
        }
        catch (Exception e)
        {
            dev.Logger.Instance.Error(e, "resolving skin texture");
        }
        return null;
    }
}
