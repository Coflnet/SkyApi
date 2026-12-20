using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Client;
using Coflnet.Payments.Client.Model;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerName;
using Coflnet.Sky.PlayerName.Client.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

public class TierSlotsControllerTests
{
    [Test]
    public async Task OwnedSlotsReturnAssignmentStateWithoutPrivateRecipientDetails()
    {
        const string uuid = "0123456789abcdef0123456789abcdef";
        var json = $$"""
            [{"id":9223372036854775807,"tier":"premium","assignedUserId":"75126",
              "recipientEmail":"private@example.test","version":4,"subscriptionId":"sub_example"},
             {"id":2,"tier":"premium","minecraftUuid":"{{uuid}}","version":2},
             {"id":3,"tier":"premium","version":1}]
            """;
        var slots = new Mock<ITierSlotsApi>(MockBehavior.Strict);
        slots.Setup(api => api.ApiTierSlotsOwnerOwnerIdGetWithHttpInfoAsync("42", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResponse<List<TierSlotAccess>>(HttpStatusCode.OK, null, json));
        var tokens = new Mock<GoogletokenService>(null, NullLogger<GoogletokenService>.Instance, null);
        tokens.Setup(service => service.GetUserWithToken("owner", false)).ReturnsAsync(new GoogleUser { Id = 42 });
        var names = new Mock<IPlayerNameApi>(MockBehavior.Strict);
        names.Setup(api => api.PlayerNameNamesBatchPostAsync(It.Is<List<string>>(uuids => uuids.SequenceEqual(new[] { uuid })),
            It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, string> { [uuid] = "LegacyPlayer" });
        var controller = new TierSlotsController(tokens.Object, slots.Object, new PlayerNameService(names.Object, null), null, null, null)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.Request.Headers["GoogleToken"] = "owner";

        var owned = await controller.GetOwned();
        var response = JArray.Parse(JsonConvert.SerializeObject(owned,
            new JsonSerializerSettings { ContractResolver = new CamelCasePropertyNamesContractResolver() }));

        Assert.Multiple(() =>
        {
            Assert.That(response.Select(slot => slot.Value<bool>("assigned")), Is.EqualTo(new[] { true, true, false }));
            Assert.That(response.Select(slot => slot["assignedUserId"].Type), Is.All.EqualTo(JTokenType.Null));
            Assert.That(response.Select(slot => slot["recipientEmail"].Type), Is.All.EqualTo(JTokenType.Null));
            Assert.That(response[0]["id"].Value<string>(), Is.EqualTo("9223372036854775807"));
            Assert.That(response[0]["subscriptionId"].Value<string>(), Is.EqualTo("sub_example"));
            Assert.That(response[0]["version"].Value<long>(), Is.EqualTo(4));
            Assert.That(response.Select(slot => slot.Value<string>("minecraftUuid")), Is.EqualTo(new[] { null, uuid, null }));
            Assert.That(response.Select(slot => slot.Value<string>("minecraftName")), Is.EqualTo(new[] { null, "LegacyPlayer", null }));
        });
    }

    [Test]
    public async Task CatalogIncludesPrepaidAndRecurringSlotsFromTheirSeparateStores()
    {
        var slots = new Mock<ITierSlotsApi>();
        slots.Setup(api => api.ApiTierSlotsProductsGetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PurchaseableProduct(slug: "premium_plus-slots-4", cost: 27000,
                ownershipSeconds: 2419200, slotCount: 4, slotTier: "premium_plus")]);
        var products = new Mock<IProductsApi>();
        products.Setup(api => api.ProductsTopupGetAsync(It.IsAny<int?>(), int.MaxValue, false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new TopUpProduct { Slug = "l_premium-slots-4", Title = "Premium bundle", ProviderSlug = "lemonsqueezy",
                    Cost = 7200, SlotCount = 4, SlotTier = "premium", OwnershipSeconds = 2419200 },
                new TopUpProduct { Slug = "l_premium", ProviderSlug = "lemonsqueezy", SlotCount = 0 },
                new TopUpProduct { Slug = "stripe-slots", ProviderSlug = "stripe", SlotCount = 4 }
            ]);
        var controller = new TierSlotsController(null, slots.Object, null, null, products.Object, null);

        var catalog = await controller.GetProducts();

        Assert.That(catalog.Select(p => p.Slug), Is.EqualTo(new[] { "l_premium-slots-4", "premium_plus-slots-4" }));
        Assert.That(catalog[0].SlotCount, Is.EqualTo(4));
        Assert.That(catalog[0].SlotTier, Is.EqualTo("premium"));
        Assert.That(catalog[0].OwnershipSeconds, Is.EqualTo(2419200));
        Assert.That(catalog[0].Cost, Is.EqualTo(7200));
        products.Verify(api => api.ProductsTopupGetAsync(It.IsAny<int?>(), int.MaxValue, false, It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public void SubscriptionSlotProducts_IncludeAnyProviderAndCollapseDuplicateSlugs()
    {
        var catalog = new[]
        {
            new TopUpProduct { Slug = "l_premium-slots-4", ProviderSlug = "lemonsqueezy", SlotCount = 4, Cost = 1 },
            new TopUpProduct { Slug = "l_premium-slots-4", ProviderSlug = "stripe", SlotCount = 4, Cost = 2 },
            new TopUpProduct { Slug = "l_premium-slots-13", ProviderSlug = "paypal", SlotCount = 4 },
            new TopUpProduct { Slug = "l_premium", ProviderSlug = "stripe", SlotCount = 0 },
            new TopUpProduct { Slug = "coins-slots", ProviderSlug = "stripe", SlotCount = 4 }
        };

        var result = TierSlotsController.SubscriptionSlotProducts(catalog).ToList();

        Assert.That(result.Select(p => p.Slug), Is.EqualTo(new[] { "l_premium-slots-4", "l_premium-slots-13" }));
        Assert.That(result[0].ProviderSlug, Is.EqualTo("lemonsqueezy"));
    }

    [Test]
    public async Task MinecraftAccountResolvesToTheVerifiedSkyCoflAccount()
    {
        var connect = new Mock<McConnect.Api.IConnectApi>();
        connect.Setup(api => api.ConnectMinecraftMcUuidGetAsync("0123456789abcdef0123456789abcdef", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McConnect.Model.User { ExternalId = "75126" });
        var controller = new TierSlotsController(null, null, null, null, null, connect.Object);

        Assert.That(await controller.AccountOfMinecraft("0123456789abcdef0123456789abcdef"), Is.EqualTo("75126"));
    }

    [Test]
    public async Task MinecraftAccountWithoutVerifiedAccountResolvesToNull()
    {
        var connect = new Mock<McConnect.Api.IConnectApi>();
        connect.Setup(api => api.ConnectMinecraftMcUuidGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((McConnect.Model.User)null);
        var missing = new Mock<McConnect.Api.IConnectApi>();
        missing.Setup(api => api.ConnectMinecraftMcUuidGetAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new McConnect.Client.ApiException(404, "not found"));

        Assert.Multiple(async () =>
        {
            Assert.That(await new TierSlotsController(null, null, null, null, null, connect.Object).AccountOfMinecraft("a"), Is.Null);
            Assert.That(await new TierSlotsController(null, null, null, null, null, missing.Object).AccountOfMinecraft("a"), Is.Null);
            Assert.That(TierSlotsController.NoAccountMessage("Finn"), Does.StartWith("No SkyCofl account has verified Finn yet."));
        });
    }

    [Test]
    public void OnlyOneRecipientKindIsAccepted()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TierSlotsController.HasBothRecipients(new SlotRecipient { Email = "a@example.com", MinecraftAccount = "Notch" }), Is.True);
            Assert.That(TierSlotsController.HasBothRecipients(new SlotRecipient { Email = "a@example.com" }), Is.False);
            Assert.That(TierSlotsController.HasBothRecipients(new SlotRecipient { MinecraftAccount = "Notch", Email = " " }), Is.False);
        });
    }
}
