namespace Coflnet.Sky.Api.Services.Description;

/// <summary>
/// Pets in dark auction are displayed as level 100 but their price should be level 1
/// </summary>
public class DarkAuctionPetAdjust : ICustomModifier
{
    /// <inheritdoc/>
    public void Apply(DataContainer data)
    {
        return;
    }

    /// <inheritdoc/>
    public void Modify(ModDescriptionService.PreRequestContainer preRequest)
    {
        const int petSlot = 4;
        if (preRequest.inventory?.ChestName?.Contains("- Round") != true || preRequest.auctionRepresent is not { Count: > petSlot } auctions)
            return;
        var pet = auctions[petSlot].auction;
        var attributes = pet?.FlatenedNBT;
        if (attributes == null || !attributes.TryGetValue("exp", out var prevExp))
            return;
        attributes["exp"] = "0";
        Console.WriteLine($"Dark auction pet exp reset from {prevExp} to 0 on {preRequest.inventory.ChestName} {pet.ItemName}");
    }
}
