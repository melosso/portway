using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Tests.Support;
using System.Text.Json;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit;
using System.Reflection;

namespace PortwayApi.Tests.Services;

public class EnvironmentSettingsProviderTests : IDisposable
{
    private readonly TempDirectory _testBaseDir;
    private readonly string _environmentsDir;
    private readonly string _envName;

    public EnvironmentSettingsProviderTests()
    {
        _envName = "test-encrypt-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        _testBaseDir = new TempDirectory("TestEnvironments", Directory.GetCurrentDirectory());
        _environmentsDir = _testBaseDir.Combine("environments");
        Directory.CreateDirectory(_environmentsDir);
    }

    public void Dispose() => _testBaseDir.Dispose();

    private EnvironmentSettingsProvider CreateProvider()
    {
        var provider = new EnvironmentSettingsProvider();
        var fieldBasePath = typeof(EnvironmentSettingsProvider).GetField("_basePath", BindingFlags.NonPublic | BindingFlags.Instance);
        fieldBasePath!.SetValue(provider, _environmentsDir);
        return provider;
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../environments")]
    [InlineData("..\\environments")]
    public async Task GetEnvironmentConfigAsync_RejectsNamesOutsideTheEnvironmentsFolder(string env)
    {
        File.WriteAllText(_testBaseDir.Combine("settings.json"), """{"ServerName":"outside"}""");
        File.WriteAllText(Path.Combine(_environmentsDir, "settings.json"), """{"ServerName":"global"}""");

        var provider = CreateProvider();

        Assert.Null(await provider.GetEnvironmentConfigAsync(env));
        await Assert.ThrowsAnyAsync<Exception>(() => provider.LoadEnvironmentOrThrowAsync(env));
    }

    [Fact]
    public async Task EncryptEnvironmentIfNeeded_EncryptsConnectionStringAndHeaders()
    {
        var provider = CreateProvider();

        var envDir = Path.Combine(_environmentsDir, _envName);
        Directory.CreateDirectory(envDir);
        var settingsPath = Path.Combine(envDir, "settings.json");

        var config = new EnvironmentConfig
        {
            ConnectionString = "Server=myServerAddress;Database=myDataBase;User Id=myUsername;Password=myPassword;",
            ServerName = "TestServer",
            Headers = new Dictionary<string, string>
            {
                { "Authorization", "Bearer my-secret-token" },
                { "Custom-Header", "public-value" }
            },
            Authentication = new AuthenticationSettings
            {
                Enabled = true,
                Methods = new List<AuthenticationMethod>
                {
                    new AuthenticationMethod { Type = "Hmac", Name = "X-Sig", Secret = "hmac-secret-123", Value = "sensitive-val", ClientSecret = "client-secret-abc" }
                }
            }
        };

        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(config, jsonOptions));

        await provider.EncryptEnvironmentIfNeededAsync(_envName);

        var resultJson = File.ReadAllText(settingsPath);
        var resultConfig = JsonSerializer.Deserialize<EnvironmentConfig>(resultJson)!;

        Assert.True(SettingsEncryptionHelper.IsEncrypted(resultConfig.ConnectionString!));
        Assert.True(SettingsEncryptionHelper.IsEncrypted(resultConfig.Headers!["Authorization"]));
        Assert.False(SettingsEncryptionHelper.IsEncrypted(resultConfig.Headers["Custom-Header"]));

        var method = resultConfig.Authentication!.Methods![0];
        Assert.True(SettingsEncryptionHelper.IsEncrypted(method.Secret!));
        Assert.True(SettingsEncryptionHelper.IsEncrypted(method.Value!));
        Assert.True(SettingsEncryptionHelper.IsEncrypted(method.ClientSecret!));
    }

    [Fact]
    public async Task LoadEnvironmentOrThrowAsync_DecryptsSuccessfully()
    {
        var provider = CreateProvider();

        var envDir = Path.Combine(_environmentsDir, _envName);
        Directory.CreateDirectory(envDir);
        var settingsPath = Path.Combine(envDir, "settings.json");

        var config = new EnvironmentConfig
        {
            ConnectionString = "Server=myServer;Database=myDb;User Id=user;Password=pass;",
            ServerName = "TestServer",
            Headers = new Dictionary<string, string>
            {
                { "Authorization", "secret-token" }
            },
            Authentication = new AuthenticationSettings
            {
                Enabled = true,
                Methods = new List<AuthenticationMethod>
                {
                    new AuthenticationMethod { Type = "Hmac", Name = "X-Sig", Secret = "hmac-secret-123" }
                }
            }
        };

        File.WriteAllText(settingsPath, JsonSerializer.Serialize(config));

        await provider.EncryptEnvironmentIfNeededAsync(_envName);

        var result = await provider.LoadEnvironmentOrThrowAsync(_envName);

        Assert.NotNull(result.ConnectionString);
        Assert.Contains("myServer", result.ConnectionString);
        Assert.Equal("TestServer", result.ServerName);

        var fullConfig = await provider.GetEnvironmentConfigAsync(_envName);
        Assert.Equal("secret-token", fullConfig!.Headers!["Authorization"]);
        Assert.Equal("hmac-secret-123", fullConfig.Authentication!.Methods![0].Secret);
    }

    [Fact]
    public async Task EncryptEnvironmentIfNeeded_SkipsIfInvalidConnectionString()
    {
        var provider = CreateProvider();

        var envDir = Path.Combine(_environmentsDir, _envName);
        Directory.CreateDirectory(envDir);
        var settingsPath = Path.Combine(envDir, "settings.json");

        var config = new EnvironmentConfig
        {
            ConnectionString = "Invalid Connection String format",
        };

        File.WriteAllText(settingsPath, JsonSerializer.Serialize(config));

        await provider.EncryptEnvironmentIfNeededAsync(_envName);

        var resultJson = File.ReadAllText(settingsPath);
        var resultConfig = JsonSerializer.Deserialize<EnvironmentConfig>(resultJson)!;

        Assert.Equal("Invalid Connection String format", resultConfig.ConnectionString);
        Assert.False(SettingsEncryptionHelper.IsEncrypted(resultConfig.ConnectionString!));
    }

    [Fact]
    public async Task EncryptEnvironmentIfNeeded_WaitsForFileStillBeingWritten()
    {
        var provider = CreateProvider();

        var envDir = Path.Combine(_environmentsDir, _envName);
        Directory.CreateDirectory(envDir);
        var settingsPath = Path.Combine(envDir, "settings.json");

        var config = new EnvironmentConfig
        {
            ConnectionString = "Server=myServerAddress;Database=myDataBase;User Id=myUsername;Password=myPassword;"
        };
        var json = JsonSerializer.Serialize(config);

        // Editor truncated the file and keeps it open, the state the watcher reads
        var writer = new FileStream(settingsPath, FileMode.Create, FileAccess.Write, FileShare.None);

        using var readerBlocked = new ManualResetEventSlim();
        var previous = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new LockedReadSink(readerBlocked)).CreateLogger();
        try
        {
            // Dedicated thread, a pooled task can start too late on a loaded CI runner
            var releaseWriter = Task.Factory.StartNew(() =>
            {
                readerBlocked.Wait(TimeSpan.FromSeconds(5));
                writer.Write(System.Text.Encoding.UTF8.GetBytes(json));
                writer.Dispose();
            }, TaskCreationOptions.LongRunning);

            await provider.EncryptEnvironmentIfNeededAsync(_envName);
            await releaseWriter;
        }
        finally
        {
            Log.Logger = previous;
        }

        Assert.True(readerBlocked.IsSet);

        var resultConfig = JsonSerializer.Deserialize<EnvironmentConfig>(File.ReadAllText(settingsPath))!;
        Assert.True(SettingsEncryptionHelper.IsEncrypted(resultConfig.ConnectionString!));
    }

    [Fact]
    public async Task EncryptEnvironmentIfNeeded_LockedFile_DoesNotBlockTheCaller()
    {
        var provider = CreateProvider();
        var envDir = Path.Combine(_environmentsDir, _envName);
        Directory.CreateDirectory(envDir);
        var writer = new FileStream(Path.Combine(envDir, "settings.json"), FileMode.Create, FileAccess.Write, FileShare.None);

        var encrypting = provider.EncryptEnvironmentIfNeededAsync(_envName);
        var returnedWhileWaiting = !encrypting.IsCompleted;
        await writer.DisposeAsync();
        await encrypting;

        Assert.True(returnedWhileWaiting);
    }

    private sealed class LockedReadSink(ManualResetEventSlim readerBlocked) : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith("Settings file {Path} is locked", StringComparison.Ordinal))
                readerBlocked.Set();
        }
    }

    [Fact]
    public async Task EnvironmentName_ResolvesSettingsWithoutCaseMatch()
    {
        var folder = Path.Combine(_environmentsDir, "WMS");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "settings.json"),
            """{"ServerName":"localhost","ConnectionString":"Server=x;Database=y;","Authentication":{"Enabled":true,"OverrideGlobalToken":true,"Methods":[]}}""", TestContext.Current.CancellationToken);
        var provider = CreateProvider();

        Assert.True((await provider.GetEnvironmentConfigAsync("wms"))?.Authentication?.OverrideGlobalToken);
        Assert.Equal("Server=x;Database=y;", (await provider.LoadEnvironmentOrThrowAsync("Wms")).ConnectionString);
        Assert.Null(await provider.GetEnvironmentConfigAsync("wms2"));
    }
}
