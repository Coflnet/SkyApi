using System;
using fNbt;
using fNbt.Tags;
using Microsoft.Extensions.Logging;

namespace Coflnet.Sky.Api.Services.Description;

/// <summary>Collects per-item parse failures of one inventory so they are logged once, without the item data.</summary>
internal sealed class NbtItemFailures
{
    private const int MaxIdLength = 60;
    private int count;
    private Exception first;
    private int firstIndex;
    private string firstItem;

    public void Add(Exception exception, int index, NbtTag item)
    {
        if (count++ > 0)
            return;
        first = exception;
        firstIndex = index;
        firstItem = ItemId(item);
    }

    public void Log(ILogger logger, string kind, int total)
    {
        if (count == 0)
            return;
        logger.LogError(first, "parsing nbt to {Kind} failed for {Failed} of {Total} items, first at index {Index} (id {Id})",
            kind, count, total, firstIndex, firstItem);
    }

    private static string ItemId(NbtTag item)
    {
        if (item is not NbtCompound compound || compound.Get("id") is not NbtString id)
            return null;
        return id.Value.Length > MaxIdLength ? id.Value[..MaxIdLength] + "..." : id.Value;
    }
}
