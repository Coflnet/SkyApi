using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using AutoMapper;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Items.Client.Api;
using Coflnet.Sky.Items.Client.Model;
using Coflnet.Sky.PlayerName.Client.Api;
using Coflnet.Sky.Trade.Client.Api;
using Coflnet.Sky.Trade.Client.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Coflnet.Sky.Api.Controller;

#pragma warning disable CS1591
public class TradeControllerTests
{
    [TestCase("?page=-1", "page")]
    [TestCase("?page=1001", "page")]
    [TestCase("?pageSize=0", "pageSize")]
    [TestCase("?pageSize=-1", "pageSize")]
    [TestCase("?pageSize=101", "pageSize")]
    public async Task GetTradesRejectsOutOfRangePagination(string query, string parameter)
    {
        var tradeApi = new Mock<ITradeApi>(MockBehavior.Strict);
        using var host = await StartHost(tradeApi.Object);
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/api/trades" + query);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var problem = JObject.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(problem["errors"]?[parameter], Is.Not.Null);
        tradeApi.VerifyNoOtherCalls();
    }

    [TestCase("", 0, 10)]
    [TestCase("?page=1000&pageSize=100", 1000, 100)]
    public async Task GetTradesForwardsValidPagination(string query, int page, int pageSize)
    {
        var tradeApi = new Mock<ITradeApi>(MockBehavior.Strict);
        tradeApi.Setup(api => api.ApiTradesGetTradesByFiltersGetAsync(null, pageSize, page, 0, default))
            .ReturnsAsync(new List<TradeRequestDTO>());
        using var host = await StartHost(tradeApi.Object);
        using var client = host.GetTestClient();
        using var response = await client.GetAsync("/api/trades" + query);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        tradeApi.Verify(api => api.ApiTradesGetTradesByFiltersGetAsync(null, pageSize, page, 0, default), Times.Once);
    }

    private static Task<IHost> StartHost(ITradeApi tradeApi)
    {
        var mapper = new Mock<IMapper>();
        mapper.Setup(m => m.Map<List<TradeRequest>>(It.IsAny<List<TradeRequestDTO>>())).Returns(new List<TradeRequest>());
        var playerNameApi = new Mock<IPlayerNameApi>();
        playerNameApi.Setup(api => api.PlayerNameNamesBatchPostAsync(It.IsAny<List<string>>(), 0, default))
            .ReturnsAsync(new Dictionary<string, string>());
        var itemsApi = new Mock<IItemsApi>();
        itemsApi.Setup(api => api.ItemNamesGetAsync(0, default)).ReturnsAsync(new List<ItemPreview>());

        return new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services =>
            {
                services.AddControllers().AddNewtonsoftJson().AddApplicationPart(typeof(TradeController).Assembly)
                    .AddControllersAsServices();
                services.AddTransient(_ => new TradeController(null, null, null, null, playerNameApi.Object,
                    tradeApi, mapper.Object, itemsApi.Object));
                services.AddResponseCaching();
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseResponseCaching();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            })).StartAsync();
    }
}
