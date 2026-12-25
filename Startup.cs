using System;
using System.IO;
using System.Reflection;
using Coflnet.Sky.Api.Models;
using Coflnet.Sky.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Microsoft.OpenApi;
using Prometheus;
using Coflnet.Sky.Commands.Shared;
using Newtonsoft.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Coflnet.Payments.Client.Api;
using System.Net;
using StackExchange.Redis;
using AspNetCoreRateLimit;
using AspNetCoreRateLimit.Redis;
using Coflnet.Sky.Api.Services;
using Coflnet.Sky.Filter;
using AutoMapper;
using System.Net.Http;
using Coflnet.Sky.Bazaar.Client.Api;
using System.Linq;
using Coflnet.Sky.ModCommands.Client.Api;
using Coflnet.Sky.ModCommands.Client.Extensions;
using Coflnet.Sky.Api.Helper;
using Coflnet.Sky.Api.Services.Ai;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Trace;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Coflnet.Sky.Api
{
    /// <summary>
    /// The asp.net core startup code
    /// </summary>
    public class Startup
    {
        /// <summary>
        /// Creates a new instance of <see cref="Startup"/>
        /// </summary>
        /// <param name="configuration"></param>
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        private IConfiguration Configuration { get; }
        private static string CORS_PLICY_NAME = "defaultCorsPolicy";


        /// <summary>
        /// This method gets called by the runtime. Use this method to add services to the container.
        /// </summary>
        /// <param name="services"></param>
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddControllers().AddNewtonsoftJson(options => options.AllowInputFormatterExceptionMessages = false);
            services.PostConfigure<MvcOptions>(options => options.InputFormatters.Insert(0, new PlaySubscriptionPurchaseInputFormatter()));
            services.AddSwaggerGenNewtonsoftSupport();
            
            // Add Custom Authentication that integrates with existing Google token system
            services.AddAuthentication("CustomScheme")
                .AddScheme<CustomAuthenticationSchemeOptions, CustomAuthenticationHandler>("CustomScheme", options => { });

            services.AddAuthorization();
            services.AddExceptionHandler<PublicErrorHandler>();
            
            services.AddSwaggerGen(c =>
            {
                // object values are written as a null-only schema, which the client generator turns into an empty enum
                c.DocumentFilter<Coflnet.OpenApi.NullOnlySchemaDocumentFilter>();
                c.SwaggerDoc("v1", new OpenApiInfo
                {
                    Title = "SkyApi",
                    Version = "v1",
                    Description = "Notes: PET, RUNE and POTION item tags (somtimes called ids) are expanded to include the type, eg PET_LION.<br>"
                                + " All other Tags match with hypixel and can be found via the search endpoint, also see our <a href=\"https://sky.coflnet.com/wiki/api\">api docs</a>.<br>"
                                + "Most of these endpoints are used for our <a href=\"https://sky.coflnet.com/flips\">Hypixel skyblock ah and bazaar flipping service</a> and may need you to have a premium account token<br>"
                                + "Also if you use the api for a public project you are responsible for complying with our <a href=\"https://sky.coflnet.com/wiki/api#attribution\">api attribution</a>."
                });
                
                // Add JWT Authorization to Swagger
                c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
                {
                    Description = "SkyCofl session or delegated OAuth access token. Example: \"Authorization: Bearer {token}\"",
                    Name = "Authorization",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.ApiKey,
                    Scheme = "Bearer"
                });
                
                // Add Google Token Authorization to Swagger (for existing endpoints)
                c.AddSecurityDefinition("GoogleToken", new OpenApiSecurityScheme
                {
                    Description = "Google Token Authorization header. Example: \"GoogleToken: {token}\"",
                    Name = "GoogleToken",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.ApiKey
                });
                
                c.AddSecurityDefinition("ApiKey", new OpenApiSecurityScheme
                {
                    Description = "Prefer X-Api-Key for player API keys generated in game with /cofl api new.",
                    Name = "X-Api-Key",
                    In = ParameterLocation.Header,
                    Type = SecuritySchemeType.ApiKey
                });

                // Apply authorization only to endpoints with [Authorize] attribute
                c.OperationFilter<AuthorizeCheckOperationFilter>();
                
                // Set the comments path for the Swagger JSON and UI.
                var xmlFile = $"{Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);

                c.SchemaFilter<RequireNonNullablePropertiesSchemaFilter>();
                c.IncludeXmlComments(xmlPath, true);
                // c.CustomSchemaIds(t => t.FullName[12..].Replace("Models.","").Replace("Model.","").Replace("Client.",""));
            });
            services.AddAutoMapper(_ => { }, typeof(OrganizationProfile).Assembly);
            services.AddCors(o =>
            {
                o.AddPolicy(CORS_PLICY_NAME, p => p
                    .AllowAnyHeader()
                    .AllowAnyMethod()
                    .AllowAnyOrigin());
            });

            // registered before the exporter so the url is redacted before it is exported
            services.AddOpenTelemetry().WithTracing(builder => builder.AddProcessor(new Services.UrlRedactionProcessor()));
            services.AddJaeger(Configuration, 0.001, 60);
            services.AddOpenTelemetry().WithTracing(builder => builder
                .AddSource(DeepSeekChatService.ActivitySourceName)
                .AddSource(ModDescriptionService.ActivitySourceName)
                .AddSource(BazaarTelemetry.SourceName));
            services.AddScoped<PricesService>();
            services.AddSingleton<OAuthTokens>();
            services.AddSingleton<GoogletokenService>();
            services.AddSingleton<PlayCheckoutAccountLabel>();
            services.AddSingleton<IAccountDeletionClient, IndexerAccountDeletionClient>();
            services.AddSingleton<AccountDeletionService>();
            services.AddSingleton<ApiKeyService>();
            services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<McpTools>();
            services.AddMemoryCache();
            services.AddSingleton<Services.Mod.IModUserResolver, Services.Mod.ModUserResolver>();
            services.AddSingleton<Services.Mod.IModUserPublisher, Services.Mod.ModUserPublisher>();
            services.AddSingleton<Services.Mod.IBoosterCookieService, Services.Mod.BoosterCookieService>();
            services.AddSingleton<Services.Mod.IPendingBazaarSearchService, Services.Mod.PendingBazaarSearchService>();
            services.AddSingleton<Coflnet.Sky.Commands.Shared.Goals.GoalPlanner>();
            services.AddSingleton<Services.Mod.GoalService>();
            services.AddSingleton<AuctionService>();
            services.AddDbContext<HypixelContext>();
            services.AddTransient<KatService>();
            services.AddSingleton<PetLevelingService>();
            services.AddSingleton<PremiumTierService>();
            services.AddSingleton<Core.Services.HypixelItemService>();
            services.AddSingleton<Core.Services.IHypixelItemStore>(di => di.GetRequiredService<Core.Services.HypixelItemService>());
            services.AddSingleton<Core.Services.ExoticColorService>();
            services.AddSingleton<HttpClient>();
            services.AddHttpClient(nameof(LegalManifestService));
            services.AddKeyedSingleton<IConnectionMultiplexer>("bazaar", (sp, key) => {
                var options = ConfigurationOptions.Parse(Configuration["EVENTS_REDIS_HOST"] ?? "sky-event-broker-redis");
                options.AbortOnConnectFail = false;
                options.ConnectTimeout = 1000;
            options.AsyncTimeout = 1000;
                options.ConnectRetry = 0;
                return ConnectionMultiplexer.Connect(options);
            });
            services.AddHttpClient("BazaarOrders", client => {
                client.BaseAddress = new Uri(Configuration["BAZAAR_BASE_URL"].TrimEnd('/') + "/");
                client.Timeout = TimeSpan.FromSeconds(3);
            });
            services.AddScoped<BazaarUserOrders>();
            services.AddScoped<IBazaarUserOrders>(sp => sp.GetRequiredService<BazaarUserOrders>());
            services.AddScoped<IVerifiedAccountResolver, VerifiedAccountResolver>();
            services.AddSingleton<IPurseLoader, PurseLoader>();
            services.AddScoped<BazaarPlanService>();
            services.AddSingleton<LegalManifestService>();
            services.AddHostedService(service =>
                service.GetRequiredService<LegalManifestService>());
            services.AddSingleton<FilterPobularityService>();
            services.AddSingleton<NetworthService>();
            services.AddSingleton<MinionCompactionService>();
            services.AddSingleton<MinionMarketService>();
            services.AddSingleton<IScrapingDetectionService, ScrapingDetectionService>();
            services.AddScoped<AiRateLimitFilter>();
            services.AddSingleton<EmbeddingService>();
            services.AddSingleton<KnowledgeService>();
            services.AddSingleton<AiConversationStore>();
            services.AddScoped<DeepSeekChatService>();

            services.AddSingleton<ItemSkinHandler>();
            services.AddHostedService<ItemSkinHandler>(di => di.GetService<ItemSkinHandler>());
            services.AddSingleton<FlipUpdateTimeService>();
            services.AddHostedService(di => di.GetRequiredService<FlipUpdateTimeService>());
            services.AddHttpClient(ModRatCheckService.HttpClientName, client =>
            {
                client.BaseAddress = new Uri(Configuration["RATCHECK_BASE_URL"] ?? "https://isthisarat.com");
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("SkyApi/1.0 (+https://sky.coflnet.com; mod rat check proxy)");
            });
            services.AddSingleton<ModRatCheckService>();
            services.AddResponseCaching();
            services.AddResponseCompression();
            var redisOptions = ConfigurationOptions.Parse(Configuration["REDIS_HOST"]);
            if (redisOptions.SyncTimeout < 2000)
                redisOptions.SyncTimeout = 2000;
            redisOptions.AbortOnConnectFail = false;

            services.AddStackExchangeRedisCache(options =>
            {
                options.ConfigurationOptions = redisOptions;
                options.InstanceName = "skyapi";
            });
            services.AddSingleton<IConnectionMultiplexer>(provider => ConnectionMultiplexer.Connect(redisOptions));

            // Rate limiting 
            services.Configure<EndpointIpRateLimitOptions>(Configuration.GetSection("EndpointIpRateLimiting"));
            // IP Rate Limiting (for public/anonymous requests)
            services.Configure<IpRateLimitOptions>(Configuration.GetSection("IpRateLimiting"));
            services.Configure<IpRateLimitPolicies>(Configuration.GetSection("IpRateLimitPolicies"));
            
            // Client Rate Limiting (for authenticated/premium clients with higher quotas)
            // Premium client IDs can be configured via PREMIUM_CLIENT_IDS environment variable (comma-separated)
            // Example: PREMIUM_CLIENT_IDS=client-id-1,client-id-2,client-id-3
            var bypassToken = Configuration["IP_WHITELIST_BYPASS_TOKEN"];
            if (string.IsNullOrWhiteSpace(bypassToken))
                bypassToken = $"internal-{Guid.NewGuid():N}";
            services.Configure<ClientRateLimitOptions>(options =>
            {
                Configuration.GetSection("ClientRateLimiting").Bind(options);
                // Ensure ClientWhitelist is initialized
                options.ClientWhitelist ??= new System.Collections.Generic.List<string>();
                // Add premium client IDs from environment variable to whitelist
                var premiumClientIds = Configuration["PREMIUM_CLIENT_IDS"];
                if (!string.IsNullOrEmpty(premiumClientIds))
                {
                    var clientIds = premiumClientIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var clientId in clientIds)
                    {
                        if (!options.ClientWhitelist.Contains(clientId))
                        {
                            options.ClientWhitelist.Add(clientId);
                        }
                    }
                }
                if (!options.ClientWhitelist.Contains(bypassToken))
                {
                    options.ClientWhitelist.Add(bypassToken);
                }
            });
            services.Configure<ClientRateLimitPolicies>(options =>
            {
                Configuration.GetSection("ClientRateLimitPolicies").Bind(options);
                // Ensure ClientRules is initialized
                options.ClientRules ??= new System.Collections.Generic.List<ClientRateLimitPolicy>();
                // Configure premium client rules from environment variable
                // PREMIUM_CLIENT_RULES format: clientId1:period1=limit1,period2=limit2;clientId2:period1=limit1
                // Example: PREMIUM_CLIENT_RULES=premium-client:1s=20,1m=500;vip-client:1s=50,1m=1000
                var premiumRulesConfig = Configuration["PREMIUM_CLIENT_RULES"];
                if (!string.IsNullOrEmpty(premiumRulesConfig))
                {
                    var clientConfigs = premiumRulesConfig.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var clientConfig in clientConfigs)
                    {
                        var parts = clientConfig.Split(':', 2);
                        if (parts.Length != 2) continue;
                        
                        var clientId = parts[0].Trim();
                        var rulesStr = parts[1].Trim();
                        var rules = new System.Collections.Generic.List<RateLimitRule>();
                        
                        foreach (var ruleStr in rulesStr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var ruleParts = ruleStr.Split('=');
                            if (ruleParts.Length == 2 && int.TryParse(ruleParts[1], out var limit))
                            {
                                rules.Add(new RateLimitRule
                                {
                                    Endpoint = "*",
                                    Period = ruleParts[0].Trim(),
                                    Limit = limit
                                });
                            }
                        }
                        
                        if (rules.Count > 0)
                        {
                            options.ClientRules.Add(new ClientRateLimitPolicy
                            {
                                ClientId = clientId,
                                Rules = rules
                            });
                        }
                    }
                }
            });
            
            services.AddRedisRateLimiting();
            services.AddHttpContextAccessor();
            services.AddSingleton<IIpPolicyStore, DistributedCacheIpPolicyStore>();
            services.AddSingleton<IClientPolicyStore, DistributedCacheClientPolicyStore>();
            services.AddSingleton<IRateLimitCounterStore, DistributedCacheRateLimitCounterStore>();
            // Use custom rate limit configuration that falls back to IP when no client ID is provided
            services.AddSingleton<IRateLimitConfiguration>(sp => new Helper.CustomRateLimitConfiguration(
                sp.GetRequiredService<IHttpContextAccessor>(),
                sp.GetRequiredService<IOptions<IpRateLimitOptions>>(),
                sp.GetRequiredService<IOptions<ClientRateLimitOptions>>(),
                sp.GetRequiredService<IOptions<ClientRateLimitPolicies>>(),
                sp.GetRequiredService<IOptions<EndpointIpRateLimitOptions>>(),
                bypassToken));
            services.AddSingleton<DiscordBot.Client.Api.IMessageApi>(new DiscordBot.Client.Api.MessageApi(Configuration["DISCORD_BOT_BASE_URL"]));
            services.AddCoflService();
            services.AddPaymentSingleton<IGooglePlaySubscriptionApi>(url => new GooglePlaySubscriptionApi(url));
            services.AddSingleton<ItemFilterSearchService>();
            services.AddActiveAuctions();
            services.AddSingleton<ActiveAuctionDetails>();
            services.AddPlayerOptOut(required: false, onLoaded: (sp, _) =>
            {
                sp.GetRequiredService<ActiveAuctionDetails>().OptOutLoaded();
                return Task.CompletedTask;
            });
            services.AddSingleton<ActiveAuctionHintService>();
            services.AddSingleton<Coflnet.Sky.Indexer.Client.Api.IUserApi>(
                new Coflnet.Sky.Indexer.Client.Api.UserApi(Configuration["INDEXER_BASE_URL"]));
            services.AddSingleton<Mayor.Client.Api.IElectionPeriodsApi>(a =>
            {
                return new Mayor.Client.Api.ElectionPeriodsApi(Configuration["MAYOR_BASE_URL"]);
            });
            services.AddSingleton<Proxy.Client.Api.IBaseApi>(a =>
            {
                return new Proxy.Client.Api.BaseApi(Configuration["PROXY_BASE_URL"]);
            });
            services.AddSingleton<Subscriptions.Client.Api.ISubscriptionApi>(a =>
            {
                return new Subscriptions.Client.Api.SubscriptionApi(Configuration["SUBSCRIPTION_BASE_URL"]);
            });
            services.AddApi(options => options.AddApiHttpClients(c =>
                {
                    c.BaseAddress = new Uri(Configuration["MOD_BASE_URL"]);
                }));
            services.AddHttpClient("ModCommands", c =>
            {
                c.BaseAddress = new Uri(Configuration["MOD_BASE_URL"]);
            });
            services.AddSingleton<Coflnet.Sky.Api.Services.Description.IInstanceSettingsClient, Coflnet.Sky.Api.Services.Description.InstanceSettingsClient>();

            services.AddSingleton<Trade.Client.Api.ITradeApi>(p =>
            {
                return new Trade.Client.Api.TradeApi(Configuration["TRADE_BASE_URL"]);
            });
            services.AddSingleton<PlayerState.Client.Api.IPlayerStateApi>(p =>
                new PlayerState.Client.Api.PlayerStateApi(Configuration["PLAYERSTATE_BASE_URL"]));
            services.AddSingleton<PlayerState.Client.Api.ITaskApi>(p =>
                new PlayerState.Client.Api.TaskApi(Configuration["PLAYERSTATE_BASE_URL"]));
            services.AddSingleton<PlayerState.Client.Api.ITaskGearApi>(p =>
                new PlayerState.Client.Api.TaskGearApi(Configuration["PLAYERSTATE_BASE_URL"]));
            services.AddSingleton<PlayerState.Client.Api.IRecommendationApi>(p =>
                new PlayerState.Client.Api.RecommendationApi(Configuration["PLAYERSTATE_BASE_URL"]));
            services.AddSingleton<Coflnet.Sky.Api.Services.Description.IAdvisorPurchases, Coflnet.Sky.Api.Services.Description.AdvisorPurchases>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Description.IVerifiedMcNames, Coflnet.Sky.Api.Services.Description.VerifiedMcNames>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.IPublicTaskService, Coflnet.Sky.Api.Services.Tasks.PublicTaskService>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.IItemPriceSource, Coflnet.Sky.Api.Services.Tasks.Setups.PricesServiceSource>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.IItemResaleService, Coflnet.Sky.Api.Services.Tasks.Setups.ItemResaleService>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.IGearSetupService, Coflnet.Sky.Api.Services.Tasks.Setups.GearSetupService>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.IGearModelService, Coflnet.Sky.Api.Services.Tasks.Setups.GearModelService>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.Measured.IMeasuredSetupPricer, Coflnet.Sky.Api.Services.Tasks.Setups.Measured.MeasuredSetupPricer>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.ITaskSetupsService, Coflnet.Sky.Api.Services.Tasks.Setups.TaskSetupsService>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.IGearListingSource, Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.ActiveAuctionGearListingSource>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.IGearPriceBook, Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.ModDescriptionPriceBook>();
            services.AddSingleton<Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.IGearAcquisitionService, Coflnet.Sky.Api.Services.Tasks.Setups.Acquisition.GearAcquisitionService>();
            services.AddSingleton<Coflnet.Sky.Bazaar.Flipper.Client.Api.IFleetApi>(p => new Coflnet.Sky.Bazaar.Flipper.Client.Api.FleetApi(Configuration["BAZAARFLIPPER_BASE_URL"]));
            services.AddSingleton<AhListChecker>();

            services.AddSingleton<TfmService>();
            services.AddSingleton<ModDescriptionService>();
            services.AddSingleton<AuctionConverter>();
            services.AddHttpClient<IArchivedAuctionsReader, HttpArchivedAuctionsReader>(c => c.Timeout = Timeout.InfiniteTimeSpan);
            services.AddSingleton<Auctions.Client.Api.IExportApi>(p => new Auctions.Client.Api.ExportApi(Configuration["AUCTIONS_BASE_URL"]));
            services.AddSingleton<MappingCenter>(di =>
            {

                return new MappingCenter(di.GetRequiredService<Core.Services.HypixelItemService>(), async (id) =>
                {
                    if (id == "SKYBLOCK_COIN")
                        return new Dictionary<DateTime, long>() { { DateTime.UtcNow.Date.AddDays(-400), 1 } };
                    var bazaarItems = di.GetRequiredService<ModDescriptionService>().DeserializedCache.BazaarItems;
                    if (bazaarItems.ContainsKey(id))
                    {
                        var history = await di.GetRequiredService<IBazaarApi>().GetHistoryGraphAsync(id); ;
                        return history.GroupBy(a => a.Timestamp.Date).Select(s => s.First()).ToDictionary(h => h.Timestamp.Date, h => (long)h.Sell);
                    }
                    using var dbcontext = new HypixelContext();
                    var itemDetails = di.GetRequiredService<ItemDetails>();
                    var dbId = itemDetails.GetItemIdForTag(id, false);
                    if (dbId == 0)
                    {
                        Console.WriteLine("Item not found in db " + id);
                        return new Dictionary<DateTime, long>();
                    }
                    var all = dbcontext.Prices.Where(p => p.ItemId == dbId).ToList();
                    return all.GroupBy(a => a.Date.Date).Select(s => s.First()).ToDictionary(a => a.Date.Date, a => (long)a.Avg);
                });
            });
        }

        internal static bool ShouldCaptureRequestBody(HttpContext context) =>
            !context.Request.Path.StartsWithSegments("/api/oauth") &&
            !context.Request.Path.StartsWithSegments("/api/mcp") &&
            !Controller.PremiumController.IsPlaySubscriptionCompletion(context.Features.Get<IExceptionHandlerFeature>()?.Endpoint);

        /// <summary>
        /// This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        /// </summary>
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env, ILogger<Startup> logger, IMapper mapper)
        {
            app.UseExceptionHandler(errorApp =>
            {
                // The shared handler captures short request bodies by default.
                ErrorHandler.Add(logger, errorApp, "api", ShouldCaptureRequestBody);
            });
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
                mapper.ConfigurationProvider.AssertConfigurationIsValid();
            }
            app.UseSwagger(a =>
            {
                a.RouteTemplate = "api/swagger/{documentName}/swagger.json";
            });
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/api/swagger/v1/swagger.json", "SkyApi v1");
                c.RoutePrefix = "api";
            });

            app.UseRouting();

            app.Use(async (context, next) =>
            {
                if (context.GetEndpoint()?.Metadata.GetMetadata<McpEndpoint>() != null
                    && context.Request.Headers.TryGetValue("Origin", out var origin)
                    && origin != "https://sky.coflnet.com")
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next();
            });

            app.UseCors(CORS_PLICY_NAME);

            app.UseAuthentication();
            app.UseAuthorization();

            app.UseResponseCaching();
            app.UseResponseCompression();
            // Rate limiting: Uses client ID if provided via X-ClientId header, otherwise falls back to IP
            // Premium clients with valid IDs get higher limits as configured in ClientRateLimitPolicies
            // Whitelisted clients (via PREMIUM_CLIENT_IDS env var) bypass rate limiting entirely
            // Note: We only use ClientRateLimiting (not IpRateLimiting) because our CustomRateLimitConfiguration
            // falls back to "ip:{clientIp}" when no X-ClientId header is provided, effectively giving us
            // IP-based limiting for anonymous users while allowing premium clients to use their higher quotas
            app.Use(async (context, next) =>
            {
                var scrapingDetector = context.RequestServices.GetService<IScrapingDetectionService>();
                if (scrapingDetector != null && scrapingDetector.IsBanned(context))
                {
                    var ipRateLimitOptions = context.RequestServices.GetService<IOptions<IpRateLimitOptions>>()?.Value;
                    var realIpHeader = ipRateLimitOptions?.RealIpHeader ?? "CF-Connecting-IP";
                    var clientIp = RequestIpUtility.ResolveClientIp(context, realIpHeader);

                    // Premium+ users can bypass the ban and get auto-unbanned
                    if (await scrapingDetector.IsPremiumPlusAsync(context))
                    {
                        if (!string.IsNullOrEmpty(clientIp))
                        {
                            scrapingDetector.UnbanIp(clientIp);
                            logger.LogInformation("Premium+ user auto-unbanned IP {Ip}", clientIp);
                        }
                    }
                    else
                    {
                        context.Response.StatusCode = 403;
                        context.Response.ContentType = "application/json";
                        var banResponse = new
                        {
                            error = "blocked",
                            message = $"Your IP ({clientIp}) has been blocked for exceeding rate limits.",
                            resolution = "Subscribe to Premium+ to unblock your IP and get higher rate limits.",
                            premiumUrl = "https://sky.coflnet.com/premium",
                            docsUrl = "https://sky.coflnet.com/wiki/api-access"
                        };
                        await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(banResponse));
                        return;
                    }
                }

                if (scrapingDetector != null)
                {
                    scrapingDetector.TrackRequest(context);
                }

                await next();

                if (context.Response.StatusCode == 429)
                {
                    if (scrapingDetector != null)
                    {
                        // Fire and forget
                        _ = System.Threading.Tasks.Task.Run(() => scrapingDetector.RecordRateLimitExceededAsync(context));
                    }
                }
            });

            app.UseWhen(context => !Controller.PremiumController.IsPlaySubscriptionCompletion(context.GetEndpoint()),
                branch => branch.UseClientRateLimiting());
          /*  app.Use(async (context, next) =>
            {
                if (context.Request.Method == HttpMethods.Post)
                {
                    context.Request.EnableBuffering();
                    context.Request.Body.Position = 0;
                    using (var reader = new StreamReader(context.Request.Body, leaveOpen: true))
                    {
                        var body = await reader.ReadToEndAsync();
                        context.Request.Body.Position = 0;
                        logger.LogInformation($"POST Body: {body}");
                    }
                }
                await next();
            });*/

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMetrics();
                endpoints.MapControllers();
                endpoints.MapMcp("/api/mcp").WithMetadata(new McpEndpoint()).RequireAuthorization();
            });
        }
    }
}
