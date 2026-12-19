using System;
using System.Collections.Generic;
using System.ComponentModel;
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

/// <summary>
/// Read only tools of the MCP server at /api/mcp. Every call needs the api key of a Premium or Premium+ user
/// and runs the existing controller action.
/// </summary>
[McpServerToolType]
public class McpTools(IServiceProvider services, IHttpContextAccessor http, ApiKeyService keys, PremiumTierService tiers,
    SettingsService settings, IOptions<MvcNewtonsoftJsonOptions> json)
{
    private const string Filters = "Item filters like { \"Rarity\": \"LEGENDARY\" }";

    /// <summary>Finds item tags.</summary>
    [McpServerTool(Name = "search_items", ReadOnly = true), Description("Finds item tags by name. Use it first, the other tools take the tag.")]
    public Task<string> SearchItems(string name) => Run(async _ => await Controller<SearchController>().SearchItem(name, 10));

    /// <summary>Price summary.</summary>
    [McpServerTool(Name = "item_price", ReadOnly = true), Description("Sale prices and volume of an auction item over the last two days.")]
    public Task<string> ItemPrice(string tag, [Description(Filters)] Dictionary<string, string> filters = null)
        => Run(async _ => await Controller<PricesController>().GetSumary(tag, filters ?? new()));

    /// <summary>Price history.</summary>
    [McpServerTool(Name = "price_history", ReadOnly = true), Description("Price history of an item over the last week, or the last month.")]
    public Task<string> PriceHistory(string tag, bool month = false, [Description(Filters)] Dictionary<string, string> filters = null)
        => Run(async _ => month
            ? await Controller<PricesController>().GetMonthHistory(tag, filters ?? new())
            : await Controller<PricesController>().GetWeekHistory(tag, filters ?? new()));

    /// <summary>Active auctions.</summary>
    [McpServerTool(Name = "active_auctions", ReadOnly = true), Description("Cheapest active auctions for a text like 'withered hyperion'.")]
    public Task<string> ActiveAuctions(string query, [Description(Filters)] Dictionary<string, string> filters = null, int limit = 20)
        => Run(async _ => await Controller<AuctionsController>().GetActiveFiltered(
            new Dictionary<string, string>(filters ?? new()) { ["q"] = query, ["pageSize"] = Math.Clamp(limit, 1, 50).ToString() }));

    /// <summary>One auction.</summary>
    [McpServerTool(Name = "auction", ReadOnly = true), Description("Details of one auction by its uuid.")]
    public Task<string> Auction(string uuid) => Run(async _ => await Controller<AuctionsController>().getAuctionDetails(uuid));

    /// <summary>Bazaar order book.</summary>
    [McpServerTool(Name = "bazaar_price", ReadOnly = true), Description("Current bazaar prices, volume and order book of an item.")]
    public Task<string> BazaarPrice(string tag) => Run(async _ => await Controller<BazaarController>().GetSnapshot(tag));

    /// <summary>Bazaar flips.</summary>
    [McpServerTool(Name = "bazaar_flips", ReadOnly = true), Description("Best bazaar flips by profit per hour.")]
    public Task<string> BazaarFlips(int limit = 20)
        => Run(async _ => (await Controller<FlipController>().GetBazaarFlipper()).OrderByDescending(f => f.Flip.ProfitPerHour).Take(Math.Clamp(limit, 1, 100)));

    /// <summary>Craft flips.</summary>
    [McpServerTool(Name = "craft_flips", ReadOnly = true), Description("Best craft flips by profit per item, volume is the sales per day.")]
    public Task<string> CraftFlips(int limit = 20)
        => Run(async _ => (await Controller<CraftingController>().GetProfitable()).OrderByDescending(c => c.SellPrice - c.CraftCost).Take(Math.Clamp(limit, 1, 100)));

    /// <summary>Flips of the user.</summary>
    [McpServerTool(Name = "my_flips", ReadOnly = true), Description("The user's auction flips of the last 7 days: total profit, count and the latest ones.")]
    public Task<string> MyFlips(int limit = 20) => Run(async key =>
    {
        var stats = await Controller<FlipController>().GetStats(key.MinecraftUuid, default, default);
        return new { stats.TotalProfit, count = stats.Flips.Length, flips = stats.Flips.OrderByDescending(f => f.SellTime).Take(Math.Clamp(limit, 1, 100)) };
    });

    /// <summary>Flip filter of the user.</summary>
    [McpServerTool(Name = "my_flip_filter", ReadOnly = true), Description("The user's flip filter. Lists are cut to the limit, those of a bought config are not included.")]
    public Task<string> MyFlipFilter(int limit = 50) => Run(async key =>
    {
        var filter = await settings.GetCurrentValue<FlipSettings>(key.UserId, "flipSettings", () => new());
        return new
        {
            filter.MinProfit, filter.MinProfitPercent, filter.MinVolume, filter.MaxCost, filter.OnlyBin,
            finders = filter.AllowedFinders.ToString(),
            boughtConfig = filter.BlockExport,
            blacklistCount = filter.BlackList?.Count ?? 0,
            whitelistCount = filter.WhiteList?.Count ?? 0,
            blacklist = filter.BlockExport ? null : filter.BlackList?.Take(Math.Clamp(limit, 1, 200)),
            whitelist = filter.BlockExport ? null : filter.WhiteList?.Take(Math.Clamp(limit, 1, 200))
        };
    });

    private T Controller<T>() where T : ControllerBase
    {
        var controller = ActivatorUtilities.CreateInstance<T>(services);
        // an own context, the cache headers actions set are not for the mcp response
        controller.ControllerContext = new() { HttpContext = new DefaultHttpContext { RequestServices = services } };
        return controller;
    }

    private async Task<string> Run(Func<ModCommands.Client.Model.ApiKeyInfoResponse, Task<object>> call)
    {
        try
        {
            var result = await call(await Authorize());
            if (result is IConvertToActionResult convertible)
                result = convertible.Convert();
            if (result is ObjectResult response)
                result = response.StatusCode is null or < 400 ? response.Value : throw new McpException(Serialize(response.Value));
            return Serialize(result);
        }
        catch (CoflnetException e)
        {
            throw new McpException(e.Message);
        }
    }

    private async Task<ModCommands.Client.Model.ApiKeyInfoResponse> Authorize()
    {
        ModCommands.Client.Model.ApiKeyInfoResponse key;
        try
        {
            key = await keys.GetKeyInfo(http.HttpContext.Request);
        }
        catch (Exception e) when (e is not CoflnetException)
        {
            // not passed on, the message may contain the request url with the key
            throw new McpException("The api key could not be checked, try again later");
        }
        if (key?.IsActive != true || !int.TryParse(key.UserId, out var id))
            throw new McpException("The api key is not active, create a new one with /cofl api new");
        if (await tiers.GetTier(new GoogleUser { Id = id }) is not ("premium" or "premium_plus"))
            throw new McpException("This needs Premium or Premium+, see https://sky.coflnet.com/premium");
        return key;
    }

    private string Serialize(object value) => JsonConvert.SerializeObject(value, json.Value.SerializerSettings);
}
