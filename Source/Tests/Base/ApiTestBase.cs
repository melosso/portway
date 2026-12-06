using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Moq;
using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using PortwayApi.Helpers;
using PortwayApi.Interfaces;
using PortwayApi.Services;
using PortwayApi.Auth;
using System.Net.Http.Headers;
using System.Reflection;
using Microsoft.Extensions.Caching.Memory;

namespace PortwayApi.Tests.Base;

/// <summary>
/// xUnit collection that serializes all integration tests sharing WebApplicationFactory. Without this, parallel factory creation races on SQLite file access and the MCP HTTP transport
/// </summary>
[CollectionDefinition("Integration")]
public class IntegrationTestCollection { }

/// <summary>
/// Sets a fixed key so the test host never fails the encryption key check
/// </summary>
internal static class TestEncryptionKeySetup
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void SetEncryptionKey() =>
        Environment.SetEnvironmentVariable("PORTWAY_ENCRYPTION_KEY", "test-only-fixed-encryption-key-0123456789-0123456789");
}

/// <summary>
/// One test host per test class: the first test builds it and xUnit disposes it after the last test of the class
/// </summary>
public sealed class ApiHostFixture : IDisposable
{
    public Mock<IEnvironmentSettingsProvider> EnvironmentSettingsProvider { get; } = new();
    private static readonly string UrlPolicyPath = WriteUrlPolicy();

    private static string WriteUrlPolicy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"portway_test_{Guid.NewGuid():N}_url_policy.json");
        File.WriteAllText(path, "{}");
        return path;
    }

    public Mock<UrlValidator> UrlValidator { get; } = new(MockBehavior.Loose, UrlPolicyPath);
    public Mock<IODataToSqlConverter> ODataToSqlConverter { get; } = new();
    public Mock<TokenService> TokenService { get; } = new((AuthDbContext)null!, (ITokenVerificationCache)null!);
    public TestEnvironmentSettings EnvironmentSettings { get; } = new();
    public string AuthDbPath { get; } = Path.Combine(Path.GetTempPath(), $"portway_test_{Guid.NewGuid():N}_auth.db");
    public string McpDbPath { get; } = Path.Combine(Path.GetTempPath(), $"portway_test_{Guid.NewGuid():N}_mcp.db");

    public Mock<SqlConnectionPoolService> ConnectionPoolService { get; private set; } = null!;
    public Mock<SqlMetadataService> SqlMetadataService { get; private set; } = null!;
    public WebApplicationFactory<Program>? Factory { get; private set; }

    internal void EnsureStarted(int connectTimeoutSeconds, bool mcpEnabled)
    {
        if (Factory is not null)
            return;

        // 1s connect timeout; no SQL Server runs under test so the default 15s wait would dominate the suite
        var poolingOptions = new SqlPoolingOptions(5, 100, connectTimeoutSeconds, true, "PortwayAPI");

        // Real factory (this is not a mock) so the WMS SQLite demo.db resolves to SqliteProvider
        var providerFactory = new SqlProviderFactory(
            [new MsSqlProvider(), new PostgreSqlProvider(), new MySqlProvider(), new SqliteProvider()]);

        ConnectionPoolService = new Mock<SqlConnectionPoolService>(poolingOptions, providerFactory);
        SqlMetadataService = new Mock<SqlMetadataService>(ConnectionPoolService.Object, providerFactory);

        Factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration(config =>
                {
                    // Disable the MCP HTTP server: its hosted service conflicts when parallel WebApplicationFactory instances start
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Mcp:Enabled"] = mcpEnabled ? "true" : "false",
                        ["Console:CorsOrigins:0"] = "https://console.example",
                        // pinned so a local console save cannot change the generated document
                        ["OpenApi:ShowNamespaces"] = "true",
                        ["OpenApi:DefaultGroup"] = "General"
                    });
                });

                builder.ConfigureTestServices(services =>
                {
                    // Isolate SQLite databases per test class to prevent file-lock races
                    services.AddDbContext<PortwayApi.Auth.AuthDbContext>(opts =>
                        opts.UseSqlite($"Data Source={AuthDbPath}"),
                        ServiceLifetime.Scoped, ServiceLifetime.Scoped);
                    services.AddDbContextFactory<PortwayApi.Services.Mcp.McpConfigDbContext>(opts =>
                        opts.UseSqlite($"Data Source={McpDbPath}"));

                    services.AddSingleton(EnvironmentSettingsProvider.Object);
                    services.AddSingleton<EnvironmentSettings>(EnvironmentSettings);
                    services.AddSingleton(UrlValidator.Object);
                    services.AddSingleton(ODataToSqlConverter.Object);
                    services.AddSingleton(ConnectionPoolService.Object);
                    services.AddSingleton(SqlMetadataService.Object);
                    services.AddSingleton(TokenService.Object);

                    // limiter reads the settings singleton bound at startup
                    services.AddSingleton(new PortwayApi.Middleware.RateLimitSettings { Enabled = false });

                    services.AddLogging(logging =>
                    {
                        logging.ClearProviders();
                        logging.AddConsole();
                        logging.SetMinimumLevel(LogLevel.Warning);
                    });
                });
            });
    }

    public void Dispose()
    {
        Factory?.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(AuthDbPath)) File.Delete(AuthDbPath);
        if (File.Exists(McpDbPath)) File.Delete(McpDbPath);
    }
}

/// <summary>
/// Integration test base: shares one host per class and resets its mocks and allowed environments before each test
/// </summary>
[Collection("Integration")]
public class ApiTestBase : IDisposable, IClassFixture<ApiHostFixture>
{
    protected readonly HttpClient _client;
    protected readonly Mock<IEnvironmentSettingsProvider> _mockEnvironmentSettingsProvider;
    protected readonly Mock<UrlValidator> _mockUrlValidator;
    protected readonly Mock<IODataToSqlConverter> _mockODataToSqlConverter;
    protected readonly Mock<SqlConnectionPoolService> _mockConnectionPoolService;
    protected readonly Mock<SqlMetadataService> _mockSqlMetadataService;
    protected readonly Mock<TokenService> _mockTokenService;
    protected readonly WebApplicationFactory<Program> _factory;
    protected readonly TestEnvironmentSettings _testEnvironmentSettings;
    protected readonly string _authDbPath;

    public ApiTestBase() : this(connectTimeoutSeconds: 1)
    {
    }

    protected ApiTestBase(int connectTimeoutSeconds, bool mcpEnabled = false)
    {
        var host = TestContext.Current.GetFixture<ApiHostFixture>().GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"{GetType().Name} has no {nameof(ApiHostFixture)}");
        host.EnsureStarted(connectTimeoutSeconds, mcpEnabled);

        _mockEnvironmentSettingsProvider = host.EnvironmentSettingsProvider;
        _mockUrlValidator = host.UrlValidator;
        _mockODataToSqlConverter = host.ODataToSqlConverter;
        _mockConnectionPoolService = host.ConnectionPoolService;
        _mockSqlMetadataService = host.SqlMetadataService;
        _mockTokenService = host.TokenService;
        _testEnvironmentSettings = host.EnvironmentSettings;
        _authDbPath = host.AuthDbPath;
        _factory = host.Factory!;

        _mockEnvironmentSettingsProvider.Reset();
        _mockUrlValidator.Reset();
        _mockODataToSqlConverter.Reset();
        _mockConnectionPoolService.Reset();
        _mockSqlMetadataService.Reset();
        _mockTokenService.Reset();

        _mockTokenService.Setup(s => s.VerifyTokenAsync("test-token"))
            .ReturnsAsync(true);

        // A non-empty list will skip onboarding/token creation at startup; GenerateTokenAsync is not mockable
        _mockTokenService.Setup(s => s.GetActiveTokensAsync())
            .ReturnsAsync(new List<AuthToken> { new() { Username = "test-user", TokenHash = "hash", TokenSalt = "salt" } });

        _mockTokenService.Setup(s => s.GetTokenDetailsByTokenAsync("test-token"))
            .ReturnsAsync(new AuthToken
            {
                Username = "test-user",
                TokenHash = "hash",
                TokenSalt = "salt",
                AllowedEnvironments = "*",
                AllowedScopes = "*"
            });

        _testEnvironmentSettings.SetAllowedEnvironments(new List<string> { "500", "700" });

        // WMS maps to the SQLite demo database; other environments keep the unreachable SQL Server string
        _mockEnvironmentSettingsProvider.Setup(p => p.LoadEnvironmentOrThrowAsync(It.IsAny<string>()))
            .ReturnsAsync((string env) => (ConnectionStringFor(env), "localhost", new Dictionary<string, string>()));

        _mockEnvironmentSettingsProvider.Setup(p => p.GetEnvironmentConfigAsync(It.IsAny<string>()))
            .ReturnsAsync((string env) => new EnvironmentConfig
            {
                ConnectionString = ConnectionStringFor(env),
                ServerName = "localhost"
            });

        _mockUrlValidator.Setup(v => v.IsUrlSafe(It.IsAny<string>())).Returns(true);

        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");

        // the shared host keeps cached responses and token checks between tests
        (_factory.Services.GetService<IMemoryCache>() as MemoryCache)?.Clear();
        var responseCache = _factory.Services.GetService<PortwayApi.Services.Caching.MemoryCacheProvider>();
        (typeof(PortwayApi.Services.Caching.MemoryCacheProvider).GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(responseCache) as MemoryCache)?.Clear();
    }

    public void Dispose()
    {
        _client.Dispose();
    }

    // Helper method to add authorization header
    protected void AddAuthorizationHeader(string token = "test-token")
    {
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    // Helper method to set allowed environments for a test
    protected void SetAllowedEnvironments(params string[] environments)
    {
        _testEnvironmentSettings.SetAllowedEnvironments(environments.ToList());
    }

    /// <summary>
    /// Absolute path to the WMS SQLite demo database copied next to the test assembly
    /// </summary>
    protected static string WmsDemoDbPath =>
        Path.Combine(AppContext.BaseDirectory, "environments", "WMS", "demo.db");

    /// <summary>
    /// True when the WMS demo database is present, so shape tests can assert instead of skipping
    /// </summary>
    protected static bool WmsDemoDbAvailable => File.Exists(WmsDemoDbPath);

    protected virtual string ConnectionStringFor(string environment) =>
        string.Equals(environment, "WMS", StringComparison.OrdinalIgnoreCase)
            ? $"Data Source={WmsDemoDbPath}"
            : "Server=localhost;Database=test;Trusted_Connection=True";
}

// Test implementation that we can control directly without mocking
public class TestEnvironmentSettings : EnvironmentSettings
{
    private List<string> _allowedEnvironments = new List<string> { "500", "700" };

    public void SetAllowedEnvironments(List<string> environments)
    {
        _allowedEnvironments = environments.ToList();
    }

    public override bool IsEnvironmentAllowed(string environment)
    {
        return _allowedEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase);
    }

    public override List<string> GetAllowedEnvironments()
    {
        return _allowedEnvironments.ToList();
    }

}
