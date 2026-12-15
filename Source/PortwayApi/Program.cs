using Microsoft.Extensions.Options;
using PortwayApi.Api;
using PortwayApi.Auth;
using PortwayApi.Classes;
using PortwayApi.Classes.OpenApi;
using PortwayApi.Services.Configuration;
using PortwayApi.Endpoints;
using PortwayApi.Interfaces;
using PortwayApi.Services;
using PortwayApi.Services.Files;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using PortwayApi.Services.Caching;
using PortwayApi.Services.Database;
using PortwayApi.Services.Health;
using PortwayApi.Services.Mcp;
using PortwayApi.Services.Providers;
using PortwayApi.Services.Telemetry;
using PortwayApi.Services.Telemetry.Prometheus;
using Serilog;
using System.Reflection;

// Account recovery without the console; runs instead of the web host
if (args.Length > 0 && args[0] == "accounts")
    return await PortwayApi.Startup.AccountsCli.RunAsync(args);

// Create log directory
Directory.CreateDirectory("log");

// bootstrap logger for startup errors
Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger();

// Spawn the main application
try
{
    var builder = WebApplication.CreateBuilder(args);
    EnvAliases.ApplyConfigAliases(builder.Configuration);

    SettingsWriteService.EnsureExists();
    builder.Configuration.AddConsoleOverrides();

    Log.Logger = new LoggerConfiguration()
        .ReadFrom.Configuration(builder.Configuration)
        .Filter.ByExcluding(logEvent =>
            logEvent.Properties.ContainsKey("RequestPath") &&
            (logEvent.Properties["RequestPath"].ToString().Contains("/docs") ||
                logEvent.Properties["RequestPath"].ToString().Contains("/index.html")))
        .CreateLogger();

    builder.Host.UseSerilog();

    // before any database or endpoint file is opened
    if (BackupArchive.ApplyPendingRestore(Directory.GetCurrentDirectory()) is { } restored)
        Log.Warning("Restored backup {Backup}; the replaced files are in .backups/pre-restore-*", restored);

    EnvAliases.WarnOnLegacyUsage();
    ConfigAliases.ReportFormerNames(builder.Configuration);
    builder.Configuration.ValidateConsoleSettings();

    builder.Services.Configure<HostOptions>(opts =>
        {
            opts.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
        }
    );

    var assemblyVersion = typeof(Program).Assembly
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion?.Split('+')[0] ?? "0.0.0";

    StartupLogHelper.LogApplicationBanner(assemblyVersion);

    // Kestrel hardening, HTTPS opt-in detection and response compression
    builder.ConfigurePortwayWebHost();

    // Add services
    builder.Services.AddControllers(o => o.Filters.Add<ProblemJsonResultFilter>())
        .ConfigureApiBehaviorOptions(o => o.InvalidModelStateResponseFactory = PortwayResults.InvalidModelState);
    builder.Services.AddEndpointVersioning();

    // Add caching services (Redis and/or memory cache)
    builder.Services.AddCachingServices(builder.Configuration);
    builder.Services.AddRequestTrafficLogging(builder.Configuration);
    builder.Services.AddHttpContextAccessor();

    // CORS allowlist from Console:CorsOrigins; never AllowAnyOrigin in production
    builder.AddPortwayCors();

    builder.Services.AddPortwayTelemetry(builder.Configuration, assemblyVersion);

    // Define server name
    string serverName = Environment.MachineName;

    // Register Serilog logger for dependency injection
    builder.Services.AddSingleton<Serilog.ILogger>(sp => Log.Logger);

    // Authentication and configuration reload
    builder.Services.AddPortwayAuth();
    builder.Services.AddPortwayConfigurationReload(builder.Configuration);

    // Nightly SQLite self-tuning for auth, metrics, MCP and traffic databases
    builder.Services.AddPortwayDatabaseMaintenance(builder.Configuration);

    builder.Services.Configure<FileStorageOptions>(builder.Configuration.GetSection("FileStorage"));

    // HTTP client and SQL/OData services
    builder.Services.AddPortwayProxyHttpClient(builder.Configuration);
    builder.Services.AddPortwaySqlServices(builder.Configuration);

    // MCP services (conditionally enabled)
    builder.Services.AddMcpServices(builder.Configuration);

    // Initialize endpoints directories
    DirectoryHelper.EnsureDirectoryStructure();

    builder.Services.AddSingleton<CompositeEndpointHandler>(provider =>
        new CompositeEndpointHandler(
            provider.GetRequiredService<IHttpClientFactory>(),
            serverName,
            provider.GetRequiredService<UrlValidator>(),
            provider.GetRequiredService<CacheManager>(),
            provider.GetRequiredService<IEnvironmentSettingsProvider>()
        )
    );

    // Central endpoint resolution and per-type request handlers
    builder.Services.AddSingleton<EndpointResolver>();
    builder.Services.AddSingleton<CompositeRequestHandler>();
    builder.Services.AddSingleton<StaticRequestHandler>();
    builder.Services.AddSingleton<SqlRequestHandler>();
    builder.Services.AddSingleton<WebhookRequestHandler>();
    builder.Services.AddSingleton<ProxyRequestHandler>();

    // Configure Rate Limiting
    builder.Services.AddRateLimiting(builder.Configuration);

    // Configure SSRF protection
    var urlValidatorPath = NetworkAccessPolicy.EnsurePolicyFile();
    var urlValidator = new UrlValidator(urlValidatorPath);
    builder.Services.AddSingleton(urlValidator);
    builder.Services.AddPortwayHealthServices();

    OpenApiConfiguration.ConfigureOpenApi(builder);

    // Build the application
    var app = builder.Build();

    // Pre-flight: fail on a taken port before database, cache and endpoint initialisation
    var ports = app.Services.GetRequiredService<PortRouting>();
    if (!StartupLogHelper.TryReservePorts(app, ports))
        return 1;

    // legacy seed key, Console:Enabled takes precedence
    var adminApiKey = AdminApiKeyValidator.Resolve(builder.Configuration, app.Environment);
    var webUiEnabled = AdminApiKeyValidator.IsEnabled(builder.Configuration, adminApiKey);

    // Fixed password for the seeded admin account; demo/non-production instances only, never required
    var seedPassword = builder.Configuration.GetValue<string>("Console:SeedPassword");
    var seedToken = builder.Configuration.GetValue<string>("Console:SeedToken");

    // Refuse to start outside Development without a proper encryption key
    SettingsEncryptionHelper.EnsureEncryptionKeyConfigured(app.Environment);

    var publicOrigins = builder.Configuration.GetSection("Console:PublicOrigins").Get<string[]>() ?? [];
    var enableLandingPage = builder.Configuration.GetValue<bool>("Console:Customization:LandingPageEnabled", true);

    // Path base from ASPNETCORE_PATHBASE or PathBase config
    app.UsePortwayPathBase();

    // Middleware configuration
    app.UseResponseCompression();
    app.UseExceptionHandlingMiddleware();
    app.UseSecurityHeaders();
    app.UseContentNegotiation();

    // Forwarded headers for reverse proxies plus Cloudflare client IP and scheme restoration
    app.UseProxyForwardedHeaders();

    app.UsePortRouting();

    // Configure unified documentation
    var openApiMonitor = app.Services.GetRequiredService<IOptionsMonitor<OpenApiSettings>>();
    OpenApiConfiguration.ConfigureDocs(app, openApiMonitor);

    // Always registered; the middleware itself denies when the UI is not enabled
    app.UseWebUiAuth(webUiEnabled);

    // Record request metrics for all non-health paths (UI and API tracked separately)
    app.UsePortwayRequestMetrics();

    // Root path, legacy /swagger and docs redirects; before default files, which serve index.html at /
    app.UsePortwayRootRedirects(webUiEnabled, publicOrigins, enableLandingPage);

    app.UseDefaultFilesWithOptions();

    // Inject PathBase into index.html before static files can serve it
    app.UseIndexHtmlPathBaseInjection();

    app.UseStaticFilesWithCaching();

    app.UsePortwayCors();

    RateLimiterExtensions.UseRateLimiter(app, webUiEnabled);

    app.UseTokenAuthentication();
    app.UseAuthorization();

    // Removed UseResponseCaching() to prevent ASP.NET Core from intercepting requests before they reach CacheManager!

    app.UseAuthenticatedCaching();

    app.UseRequestTrafficLogging();
    app.UseIdempotencyKeys();
    app.UseConditionalRequests();

    // Strong ETags on GET /api responses; If-None-Match revalidation returns 304
    app.UseETagCaching();
    app.UseRouting();

    // Initialise mcp.db unconditionally so the setup wizard works before Mcp:Enabled is true
    await app.InitializeMcpConfigDatabaseAsync();

    // Initialise auth.db; without webui, write a default token file if none exist
    await app.InitializeAuthDatabaseAsync(serverName, adminApiKey, webUiEnabled, seedPassword, seedToken);

    // Log cache configuration
    app.LogCacheConfiguration();

    // Get environment settings services and log endpoint summary
    var environmentSettings = app.Services.GetRequiredService<EnvironmentSettings>();
    var sqlEnvironmentProvider = app.Services.GetRequiredService<IEnvironmentSettingsProvider>();

    var sqlEndpointList = EndpointHandler.GetSqlEndpoints();
    var webhookEndpoints = EndpointHandler.GetSqlWebhookEndpoints();
    var fileEndpoints = EndpointHandler.GetFileEndpoints();
    var staticEndpoints = EndpointHandler.GetStaticEndpoints();
    var proxyEndpointMap = EndpointHandler.GetEndpoints(EndpointHandler.DirectoryOf(EndpointType.Proxy));

    EndpointSummaryHelper.LogEndpointSummary(sqlEndpointList, proxyEndpointMap, webhookEndpoints, fileEndpoints, staticEndpoints);

    // Disable antiforgery: the Bearer-authenticated data plane must not inherit CSRF marking meant for form/cookie clients
    app.MapControllers().DisableAntiforgery();

    // Register Composite middleware
    app.MapCompositeEndpoint();

    // Map health check endpoints
    HealthCheckEndpointExtensions.MapHealthCheckEndpoints(app);

    // Map Prometheus scrape endpoint (conditionally enabled)
    app.MapPortwayPrometheusScraping();

    // Map MCP endpoints (conditionally enabled)
    var mcpEnabled = builder.Configuration.GetValue<bool>("Mcp:Enabled", false);
    if (mcpEnabled)
        app.MapMcpRegistry();

    app.MapMcpEndpoints(builder.Configuration);
    if (mcpEnabled)
        app.MapMcpChatEndpoints();

    // Web UI Routes
    app.MapWebUiEndpoints();

    // Fallback for unmatched routes; HTML 404 for browsers, JSON for API clients
    app.MapPortwayFallback();

    // Feature status, then hosting
    Log.Information("Console: {Status}", webUiEnabled ? "Enabled" : "Disabled");
    OpenApiConfiguration.LogDocsStatus(app, openApiMonitor.CurrentValue);
    app.LogRateLimitStatus();
    StartupLogHelper.LogHostingSummary(app, builder.Configuration, ports);

    app.Lifetime.ApplicationStopping.Register(() =>
    {
        Log.Information("");
        Log.Information("Application shutting down...");
    });

    // Run the application
    app.Run();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal("");
    Log.Fatal(ex, "Application failed to start.");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}


public sealed partial class Program { }
