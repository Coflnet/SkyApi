using System;
using System.ComponentModel.DataAnnotations;
using System.Collections.Generic;
using Coflnet.Payments.Client.Model;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Controller;

/// <summary>Manage purchased capacity without transferring billing ownership.</summary>
[ApiController, Authorize]
[Route("api/premium/slots")]
[ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
public class TierSlotsController(GoogletokenService tokens, ITierSlotsApi slots,
    PlayerNameService names, UserApi users, IProductsApi products,
    McConnect.Api.IConnectApi connect) : ControllerBase
{
    [HttpGet("products"), AllowAnonymous]
    public async Task<List<PurchaseableProduct>> GetProducts()
    {
        var prepaid = slots.ApiTierSlotsProductsGetAsync();
        // Recurring plans are stored in Payments' separate provider-product catalog.
        var subscriptions = products.ProductsTopupGetAsync(amount: int.MaxValue, includeDisabled: false);
        await Task.WhenAll(prepaid, subscriptions);
        return prepaid.Result.Concat(SubscriptionSlotProducts(subscriptions.Result)
            .Select(p => new PurchaseableProduct(p.Id, p.Title, p.Slug, p.Description, p.Cost,
                p.OwnershipSeconds, p.SlotCount, p.SlotTier, p.Type)))
            .OrderBy(p => p.Cost).ToList();
    }

    /// <summary>
    /// Recurring slot plans share one slug (the "l_" plans) for every subscription provider (LemonSqueezy, Stripe, PayPal),
    /// so the provider is not filtered and rows repeated per provider are collapsed.
    /// </summary>
    internal static IEnumerable<TopUpProduct> SubscriptionSlotProducts(IEnumerable<TopUpProduct> catalog) => catalog
        .Where(p => p.SlotCount > 0 && p.Slug != null && p.Slug.StartsWith("l_"))
        .GroupBy(p => p.Slug)
        .Select(group => group.First());

    [HttpGet]
    public async Task<List<OwnedTierSlot>> GetOwned()
    {
        var response = await slots.ApiTierSlotsOwnerOwnerIdGetWithHttpInfoAsync(await tokens.GetUserId(this));
        var owned = ParseOwnedSlots(response.RawContent);
        var uuids = owned.Select(s => s.MinecraftUuid).Where(uuid => !string.IsNullOrEmpty(uuid)).Distinct().ToList();
        var minecraftNames = uuids.Count == 0 ? new Dictionary<string, string>() : await names.GetNames(uuids);
        return owned.Select(slot => slot.MinecraftUuid is { Length: > 0 } uuid
            ? slot with { MinecraftName = minecraftNames.GetValueOrDefault(uuid) }
            : slot).ToList();
    }

    // Comparing an email with a Minecraft account would reveal whether both belong to the same account.
    internal const string OneRecipientMessage = "Choose either an email address or a Minecraft name.";

    internal static bool HasBothRecipients(SlotRecipient recipient)
        => !string.IsNullOrWhiteSpace(recipient.Email) && !string.IsNullOrWhiteSpace(recipient.MinecraftAccount);

    internal static string NoAccountMessage(string minecraftAccount) =>
        $"No SkyCofl account has verified {minecraftAccount} yet. They need to connect with the mod and verify that Minecraft account, then assign the slot again.";

    /// <summary>The account that most recently used this verified Minecraft account, null when none did.</summary>
    internal async Task<string> AccountOfMinecraft(string uuid)
    {
        try
        {
            return (await connect.ConnectMinecraftMcUuidGetAsync(uuid))?.ExternalId;
        }
        catch (McConnect.Client.ApiException e) when (e.ErrorCode == 404)
        {
            return null;
        }
    }

    // The Payments client model does not yet include the owner's subscription ID.
    private record PaymentSlot(string Id, string Tier, DateTime Expires, string AssignedUserId,
        string MinecraftUuid, long Version, string SubscriptionId);

    internal static List<OwnedTierSlot> ParseOwnedSlots(string json) => JsonConvert.DeserializeObject<List<PaymentSlot>>(json)
        .Select(slot => new OwnedTierSlot(slot.Id, slot.Tier, slot.Expires,
            !string.IsNullOrWhiteSpace(slot.AssignedUserId) || !string.IsNullOrWhiteSpace(slot.MinecraftUuid),
            slot.MinecraftUuid, slot.Version, null, slot.SubscriptionId)).ToList();

    [HttpGet("assigned")]
    public async Task<List<TierSlotAccess>> GetAssigned() => await slots.ApiTierSlotsAccessGetAsync(await tokens.GetUserId(this));

    [HttpPut("{id}/assignment")]
    [ProducesResponseType(204)]
    [ProducesResponseType(typeof(string), 400)]
    public async Task<IActionResult> Assign(string id, SlotRecipient recipient)
    {
        if (!long.TryParse(id, out var slotId))
            return BadRequest("Invalid slot ID");
        var ownerId = await tokens.GetUserId(this);
        // Check ownership before resolving an email address or Minecraft name.
        if (!(await slots.ApiTierSlotsOwnerOwnerIdGetAsync(ownerId)).Any(s => s.Id == slotId))
            return NotFound();
        if (HasBothRecipients(recipient))
            return BadRequest(OneRecipientMessage);
        string userId = null;
        if (!string.IsNullOrWhiteSpace(recipient.Email))
        {
            var user = await UserService.Instance.GetUserByEmail(recipient.Email.Trim().ToLowerInvariant());
            if (user == null)
                return BadRequest("The recipient must first sign in to SkyCofl with that email.");
            userId = user.Id.ToString();
            await users.UserUserIdGetAsync(userId);
        }
        if (!string.IsNullOrWhiteSpace(recipient.MinecraftAccount))
        {
            var account = recipient.MinecraftAccount.Trim();
            var uuid = Guid.TryParse(account, out var parsed) ? parsed.ToString("N") : await names.GetUuid(account);
            if (!Guid.TryParse(uuid, out parsed) || parsed == Guid.Empty)
                return BadRequest("Minecraft account not found");
            // The Minecraft name only finds the recipient's account; the slot stays with that account.
            var accountId = await AccountOfMinecraft(parsed.ToString("N"));
            if (accountId == null)
                return BadRequest(NoAccountMessage(account));
            userId = accountId;
            await users.UserUserIdGetAsync(userId);
        }
        try
        {
            await slots.ApiTierSlotsOwnerOwnerIdIdAssignmentPutAsync(ownerId, slotId,
                new TierSlotAssignment(userId, varVersion: recipient.Version));
        }
        catch (Coflnet.Payments.Client.Client.ApiException ex) when (ex.ErrorCode is >= 400 and < 500)
        {
            return new ContentResult { StatusCode = ex.ErrorCode, ContentType = "application/json", Content = ex.ErrorContent as string };
        }
        return NoContent();
    }
}

// CockroachDB slot IDs can exceed JavaScript's safe integer range.
public record OwnedTierSlot(string Id, string Tier, DateTime Expires, [property: Required] bool Assigned,
    string MinecraftUuid, long Version, string MinecraftName, string SubscriptionId)
{
    // Keep the response fields for older clients without exposing private recipient details.
    public string AssignedUserId => null;
    public string RecipientEmail => null;
}

public class SlotRecipient
{
    [EmailAddress, MaxLength(254)]
    public string Email { get; set; }
    [MaxLength(36)]
    public string MinecraftAccount { get; set; }
    public long Version { get; set; }
}
