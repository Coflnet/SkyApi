using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Payments.Client.Api;
using Coflnet.Payments.Client.Model;
using Moq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

public class TierSlotsControllerTests
{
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
