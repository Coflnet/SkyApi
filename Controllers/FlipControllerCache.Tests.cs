using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Bazaar.Flipper.Client.Api;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Items.Client.Api;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

/// <summary>Contains flip controller cache tests.</summary>
[TestFixture]
public class FlipControllerCacheTests
{
    /// <summary>Performs the mayor flips do not share a premium response with non premium users operation.</summary>
    [Test]
    public async Task Mayor_flips_do_not_share_a_premium_response_with_non_premium_users()
    {
        using var host = CreateHost(out var premium);
        using var client = host.GetTestClient();

        var premiumResponse = await GetMayor(client, "premium");
        var nonPremiumResponse = await GetMayor(client, "basic");

        var premiumBody = await premiumResponse.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(premiumResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), premiumBody);
            Assert.That(nonPremiumResponse.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(premium.Evaluations, Is.EqualTo(2));
        });
    }

    /// <summary>Performs the mayor flips keep standard authentication challenges operation.</summary>
    [Test]
    public async Task Mayor_flips_keep_standard_authentication_challenges()
    {
        using var host = CreateHost(out var premium);
        using var client = host.GetTestClient();

        var anonymousResponse = await client.GetAsync("/api/flip/mayor");
        var termsRejectedResponse = await GetMayor(client, "terms-rejected");

        Assert.That(anonymousResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(termsRejectedResponse.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(premium.Evaluations, Is.Zero);
    }

    /// <summary>Pet leveling flips name the auction of the best purchasable pet per exp category.</summary>
    [Test]
    public async Task Pet_leveling_flips_give_one_purchasable_auction_per_exp_category()
    {
        var constantsPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        // exp per level counts up from 1, so 99 level ups cost 4950 at offset 0 and 6930 at offset 20
        File.WriteAllText(constantsPath, JsonConvert.SerializeObject(new
        {
            pet_rarity_offset = new { COMMON = 0, LEGENDARY = 20 },
            pet_levels = Enumerable.Range(1, 119),
            pet_types = new { SHEEP = "ALCHEMY", OCELOT = "FORAGING", MONKEY = "FORAGING", GIRAFFE = "FORAGING", GOLDEN_DRAGON = "COMBAT", OWL = "TAMING", SQUID = "FISHING" },
            // levels to 200, its _100 price bucket also holds the higher levels
            custom_pet_leveling = new { GOLDEN_DRAGON = new { max_level = 200 } }
        }));
        var sniper = new CleanPriceSniperClient(new()
        {
            ["PET_OCELOT_COMMON_0"] = 100,
            ["PET_OCELOT_COMMON_100"] = 10_000,
            ["PET_SHEEP_LEGENDARY_0"] = 890_000, // below 1M, where Derpy does not raise the fee
            ["PET_SHEEP_LEGENDARY_100"] = 969_300,
            // biggest foraging gain, but none is listed
            ["PET_MONKEY_LEGENDARY_0"] = 1_000,
            ["PET_MONKEY_LEGENDARY_100"] = 5_000_000,
            // listed, but gains less than the ocelot of the same category
            ["PET_GIRAFFE_COMMON_0"] = 100,
            ["PET_GIRAFFE_COMMON_100"] = 5_100,
            ["PET_ROCK_COMMON_0"] = 500_000,
            ["PET_ROCK_COMMON_100"] = 400_000,
            ["PET_BEE_COMMON_0"] = 5_000,
            ["PET_OWL_LEGENDARY_0"] = 2_000,
            ["PET_OWL_LEGENDARY_100"] = 8_930,
            // the constants have no exp for its rarity
            ["PET_SQUID_EPIC_0"] = 1_000,
            ["PET_SQUID_EPIC_100"] = 4_000,
            ["PET_GOLDEN_DRAGON_LEGENDARY_0"] = 500_000_000,
            ["PET_GOLDEN_DRAGON_LEGENDARY_100"] = 1_200_000_000,
            ["ASPECT_OF_THE_END"] = 100_000
        }, new()
        {
            ["PET_OCELOT_COMMON"] = (0x123456789abcdef0, 100),
            ["PET_SHEEP_LEGENDARY"] = (0x0fedcba987654321, 900_000),
            ["PET_GIRAFFE_COMMON"] = (0x1111111111111111, 150),
            ["PET_GOLDEN_DRAGON_LEGENDARY"] = (0x2222222222222222, 500_000_000),
            ["PET_OWL_LEGENDARY"] = (0x3333333333333333, 2_000),
            ["PET_SQUID_EPIC"] = (0x4444444444444444, 1_000)
        });
        try
        {
            using var host = CreateHost(out _, builder => builder
                .UseSetting("PET_CONSTANTS_PATH", constantsPath)
                .ConfigureTestServices(services => services.AddSingleton<ISniperClient>(sniper)));
            using var client = host.GetTestClient();

            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/flip/pet/leveling");
            request.Headers.Add("X-ClientId", "cache-regression-test");
            var response = await client.SendAsync(request);

            var body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            var flips = JArray.Parse(body).Select(flip => (
                Tag: flip.Value<string>("tag"),
                ExpType: flip.Value<string>("expType"),
                AuctionUuid: flip.Value<string>("auctionUuid"),
                BuyPrice: flip.Value<long>("buyPrice"),
                Profit: flip.Value<long>("profit"),
                ExpRequired: flip.Value<long>("expRequired"),
                CoinsPerExp: flip.Value<double>("coinsPerExp")));
            Assert.That(flips, Is.EqualTo(new[]
            {
                ("PET_SHEEP", "ALCHEMY", "fedcba9876544321", 900_000L, 69_300L, 6_930L, 10d),
                ("PET_OCELOT", "FORAGING", "123456789abc4def0", 100L, 9_900L, 4_950L, 2d),
                ("PET_OWL", "TAMING", "33333333333343333", 2_000L, 6_930L, 6_930L, 1d),
                ("PET_SQUID", "FISHING", "44444444444444444", 1_000L, 3_000L, 0L, 0d)
            }));
            var trainings = JArray.Parse(body).Select(flip => (
                Tag: flip.Value<string>("tag"),
                Type: flip.Value<string>("trainingType"),
                Days: flip.Value<double>("trainingDays"),
                Cost: flip.Value<long>("trainingCost"),
                ProfitPerDay: flip.Value<long>("profitPerDay")));
            Assert.That(trainings, Is.EqualTo(new[]
            {
                // gains 59_607 after the auction fee
                ("PET_SHEEP", "Ultra", 0.00462, 12_705L, 10_151_948L),
                // gains 9_800 after the fee, the slower and cheaper training leaves more per day
                ("PET_OCELOT", "Light", 0.0198, 3_960L, 294_949L),
                // the owl can not be trained
                ("PET_OWL", null, 0d, 0L, 0L),
                ("PET_SQUID", null, 0d, 0L, 0L)
            }));
        }
        finally
        {
            File.Delete(constantsPath);
        }
    }

    internal static IHost CreateHost(out TestPremiumTierService premium, Action<IWebHostBuilder> configure = null)
    {
        premium = new TestPremiumTierService();
        var premiumService = premium;
        return new HostBuilder()
            .ConfigureWebHost(builder => (configure ?? (_ => { }))(builder
                .UseTestServer()
                .UseEnvironment(Environments.Production)
                .UseContentRoot(Directory.GetCurrentDirectory())
                .UseSetting("REDIS_HOST", "localhost")
                .UseSetting("PREMIUM_CLIENT_IDS", "cache-regression-test")
                .UseStartup<Startup>()
                .ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<IConfigureOptions<AuthenticationOptions>>();
                    services.AddAuthentication("CustomScheme")
                        .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(
                            "CustomScheme", _ => { });
                    services.AddSingleton<PremiumTierService>(premiumService);
                    services.AddSingleton(CreateProxy<IBazaarFlipperApi>());
                    services.AddSingleton(CreateProxy<IFleetApi>());
                    services.AddSingleton(CreateProxy<IItemsApi>());
                })))
            .Start();
    }

    private static async Task<HttpResponseMessage> GetMayor(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/flip/mayor");
        request.Headers.Add("GoogleToken", token);
        request.Headers.Add("X-ClientId", "cache-regression-test");
        return await client.SendAsync(request);
    }

    internal static T CreateProxy<T>() where T : class =>
        DispatchProxy.Create<T, EmptyAsyncProxy>();

    /// <summary>Represents an empty async proxy.</summary>
    public class EmptyAsyncProxy : DispatchProxy
    {
        /// <summary>Performs the invoke operation.</summary>
        protected override object Invoke(MethodInfo targetMethod, object[] args)
        {
            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(Task))
                return Task.CompletedTask;
            if (returnType.IsGenericType
                && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var resultType = returnType.GenericTypeArguments[0];
                var result = EmptyValue(resultType);
                return typeof(Task).GetMethod(nameof(Task.FromResult))!
                    .MakeGenericMethod(resultType)
                    .Invoke(null, [result]);
            }
            return EmptyValue(returnType);
        }

        private static object EmptyValue(Type type)
        {
            if (type.IsArray)
                return Array.CreateInstance(type.GetElementType()!, 0);
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(IEnumerable<>)
                    || definition == typeof(ICollection<>)
                    || definition == typeof(IList<>))
                    return Array.CreateInstance(type.GenericTypeArguments[0], 0);
            }
            return Activator.CreateInstance(type);
        }
    }

    private sealed class CleanPriceSniperClient(
        Dictionary<string, long> cleanPrices,
        Dictionary<string, (long AuctionId, long Price)> lowestBins) : ISniperClient
    {
        public Task<Dictionary<string, long>> GetCleanPrices() => Task.FromResult(cleanPrices);

        public Task<List<Sniper.Client.Model.PriceEstimate>> GetPrices(
            IEnumerable<Core.SaveAuction> auctionRepresent, bool includeSelfLearning = true) =>
            Task.FromResult(auctionRepresent.Select(LowestBinOf).ToList());

        private Sniper.Client.Model.PriceEstimate LowestBinOf(Core.SaveAuction auction)
        {
            var key = $"{auction.Tag}_{auction.Tier}";
            // the sniper keeps modifiers and count in the item key, listed pets are single items that always have both modifiers
            var itemKey = $"{key} {string.Join(',', auction.FlatenedNBT)} {auction.Count}";
            if (!lowestBins.TryGetValue(key, out var lowestBin))
                return new() { ItemKey = itemKey };
            return new()
            {
                ItemKey = itemKey,
                LbinKey = $"{key} [exp, 0],[candyUsed, 0] 1",
                Lbin = new() { AuctionId = lowestBin.AuctionId, Price = lowestBin.Price }
            };
        }
    }

    /// <summary>Premium tier by token, only the token "premium" owns every tier.</summary>
    internal sealed class TestPremiumTierService : PremiumTierService
    {
        public TestPremiumTierService() : base(null, null) { }

        public int Evaluations { get; private set; }

        public override Task<bool> HasPremium(ControllerBase controllerInstance) => Evaluate(controllerInstance);

        public override Task<bool> HasPremiumPlus(ControllerBase controllerInstance) => Evaluate(controllerInstance);

        public override Task<bool> HasStarterPremium(ControllerBase controllerInstance) => Evaluate(controllerInstance);

        public override Task<Core.GoogleUser> GetUserOrDefault(ControllerBase controllerInstance) =>
            Task.FromResult(controllerInstance.Request.Headers["GoogleToken"] == "premium" ? new Core.GoogleUser() : null);

        private Task<bool> Evaluate(ControllerBase controllerInstance)
        {
            Evaluations++;
            return Task.FromResult(
                controllerInstance.Request.Headers["GoogleToken"] == "premium");
        }
    }

    private sealed class TestAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthenticationHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder) : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = Request.Headers["GoogleToken"].ToString();
            if (string.IsNullOrEmpty(token))
                return Task.FromResult(AuthenticateResult.NoResult());
            if (token == "terms-rejected")
                return Task.FromResult(AuthenticateResult.Fail("terms_acceptance_required"));

            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, token)], Scheme.Name);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
