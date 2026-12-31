#nullable enable
using System.Threading.Tasks;
using AwesomeAssertions;
using Coflnet.Sky.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

public class MinionControllerEvaluateTests
{
    [Test]
    public async Task AnInvalidRequest_IsAnswered400_WithoutTouchingTheMarket()
    {
        var controller = new MinionController(null!, null!);

        var result = await controller.Evaluate(new MinionSetupRequest());

        result.Result.Should().BeOfType<BadRequestObjectResult>();
    }

    private static MinionController WithFailingMarket()
        => new(null!, Services.MinionMarketServiceTests.Failing()) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

    [Test]
    public async Task Evaluate_AnswersUnavailable503_WhenThereAreNoPrices()
    {
        var setup = new MinionSetupInput { Id = "a", GeneratorTag = "COAL_GENERATOR_5" };

        var result = await WithFailingMarket().Evaluate(new MinionSetupRequest { Setups = [setup] });

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
    }

    [Test]
    public async Task GetSetups_AnswersUnavailable503_WhenThereAreNoPrices()
    {
        var result = await WithFailingMarket().GetSetups();

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
    }

    [Test]
    public async Task GetBest_AnswersUnavailable503_WhenThereAreNoPrices()
    {
        var result = await WithFailingMarket().GetBest();

        result.Result.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(503);
    }

    [Test]
    public void TheEvaluateEndpoint_IsNeverSharedThroughTheResponseCache()
    {
        var method = typeof(MinionController).GetMethod(nameof(MinionController.Evaluate))!;

        var cache = (ResponseCacheAttribute)System.Attribute.GetCustomAttribute(method, typeof(ResponseCacheAttribute))!;

        cache.NoStore.Should().BeTrue();
    }
}
