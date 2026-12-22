using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Security.Claims;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Api.Controller;
using Coflnet.Sky.Commands.Shared;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json;

namespace Coflnet.Sky.Api.Services;

internal sealed class McpEndpoint;

/// <summary>
/// Read-only tools for Premium and Premium+ users with an approved OAuth grant.
/// </summary>
[McpServerToolType]
public class McpTools(IServiceProvider services, IHttpContextAccessor http, PremiumTierService tiers,
    IOptions<MvcNewtonsoftJsonOptions> json)
{
    private const string Filters = "Item filters like { \"Rarity\": \"LEGENDARY\" }";

    /// <summary>Finds item tags.</summary>
    [McpServerTool(Name = "search_items", ReadOnly = true), Description("Finds item tags by name. Use it first, the other tools take the tag.")]
    public Task<string> SearchItems(string name) => Run(async () => await Controller<SearchController>().SearchItem(name, 10));

    /// <summary>Price summary.</summary>
    [McpServerTool(Name = "item_price", ReadOnly = true), Description("Sale prices and volume of an auction item over the last two days.")]
    public Task<string> ItemPrice(string tag, [Description(Filters)] Dictionary<string, string> filters = null)
        => Run(async () => await Controller<PricesController>().GetSumary(tag, filters ?? new()));

    /// <summary>Price history.</summary>
    [McpServerTool(Name = "price_history", ReadOnly = true), Description("Price history of an item over the last week, or the last month.")]
    public Task<string> PriceHistory(string tag, bool month = false, [Description(Filters)] Dictionary<string, string> filters = null)
        => Run(async () => month
            ? await Controller<PricesController>().GetMonthHistory(tag, filters ?? new())
            : await Controller<PricesController>().GetWeekHistory(tag, filters ?? new()));

    /// <summary>Active auctions.</summary>
    [McpServerTool(Name = "active_auctions", ReadOnly = true), Description("Cheapest active auctions for a text like 'withered hyperion'.")]
    public Task<string> ActiveAuctions(string query, [Description(Filters)] Dictionary<string, string> filters = null, int limit = 20,
        CancellationToken cancellationToken = default) => Run(async () =>
    {
        var parameters = ActiveAuctionQueryService.CleanFilters(filters);
        parameters["q"] = query;
        parameters["pageSize"] = Math.Clamp(limit, 1, 50).ToString();
        return await Controller<AuctionsController>().GetActiveFiltered(parameters, cancellationToken);
    });

    /// <summary>One auction.</summary>
    [McpServerTool(Name = "auction", ReadOnly = true), Description("Details of one auction by its uuid.")]
    public Task<string> Auction(string uuid) => Run(async () => await Controller<AuctionsController>().getAuctionDetails(uuid));

    /// <summary>Bazaar order book.</summary>
    [McpServerTool(Name = "bazaar_price", ReadOnly = true), Description("Current bazaar prices, volume and order book of an item.")]
    public Task<string> BazaarPrice(string tag) => Run(async () => await Controller<BazaarController>().GetSnapshot(tag));

    /// <summary>Bazaar flips.</summary>
    [McpServerTool(Name = "bazaar_flips", ReadOnly = true), Description("Best bazaar flips by profit per hour.")]
    public Task<string> BazaarFlips(int limit = 20)
        => Run(async () => (await Controller<FlipController>().GetBazaarFlipper()).OrderByDescending(f => f.Flip.ProfitPerHour).Take(Math.Clamp(limit, 1, 100)));

    /// <summary>Craft flips.</summary>
    [McpServerTool(Name = "craft_flips", ReadOnly = true), Description("Best craft flips by profit per item, volume is the sales per day.")]
    public Task<string> CraftFlips(int limit = 20)
        => Run(async () => (await Controller<CraftingController>().GetProfitable()).OrderByDescending(c => c.SellPrice - c.CraftCost).Take(Math.Clamp(limit, 1, 100)));

    private T Controller<T>() where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(services);
        // Keep controller cache headers off the MCP response.
        controller.ControllerContext = new()
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = services,
                RequestAborted = http.HttpContext.RequestAborted
            }
        };
        return controller;
    }

    private async Task<string> Run(Func<Task<object>> call)
    {
        var user = new GoogleUser { Id = int.Parse(http.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)) };
        if (await tiers.GetTier(user) is not ("premium" or "premium_plus"))
            throw new McpException("This tool requires Premium or Premium+.");

        try
        {
            var result = await call();
            if (result is IConvertToActionResult convertible)
                result = convertible.Convert();
            if (result is IStatusCodeActionResult { StatusCode: >= 400 } status)
                throw new McpException($"The tool request failed (HTTP {status.StatusCode}).");
            return JsonConvert.SerializeObject(result is ObjectResult response ? response.Value : result, json.Value.SerializerSettings);
        }
        catch (CoflnetException e)
        {
            throw new McpException(e.Message);
        }
    }
}
