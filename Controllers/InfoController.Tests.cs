using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Api.Models.Ai;
using Coflnet.Sky.Api.Services.Ai;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using StackExchange.Redis;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class InfoControllerTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task CompletedAnswerStillUsesQuotaWhenMarkedForReview(bool legacy)
    {
        var config = new ConfigurationManager { ["DEEPSEEK_API_KEY"] = "test" };
        var db = new Mock<IDatabase>();
        db.Setup(d => d.LockTakeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan>(), CommandFlags.None)).ReturnsAsync(true);
        var redis = Mock.Of<IConnectionMultiplexer>(r => r.GetDatabase(-1, null) == db.Object);
        using var http = new HttpClient(new ReviewResponse());
        var factory = Mock.Of<IHttpClientFactory>(f => f.CreateClient("") == http);
        var service = new DeepSeekChatService(config, factory, null, null, null,
            new AiConversationStore(redis, config), NullLogger<DeepSeekChatService>.Instance);
        var controller = new InfoController { ControllerContext = new() { HttpContext = new DefaultHttpContext() } };

#pragma warning disable CS0618
        if (legacy)
            Assert.That(await controller.GetAiInfo("hello", service, default), Does.Contain("report"));
        else
        {
            var response = await controller.Chat(new AiChatRequest { Message = "hello" }, service, default);
            Assert.That(((OkObjectResult)response.Result).Value, Has.Property("RequiresBugReport").True);
        }
#pragma warning restore CS0618
        Assert.That(controller.HttpContext.Items.ContainsKey(AiRateLimitFilter.RefundItemKey), Is.False);
    }

    private sealed class ReviewResponse : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"choices":[{"message":{"role":"assistant","content":"?"}}]}""") });
    }
}
#pragma warning restore CS1591
