using System.Net;
using System.Security.Cryptography;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// A file endpoint rooted at the process directory must not serve the gateway's own key material
/// </summary>
public sealed class FileSecretScopeTests : ApiTestBase, IDisposable
{
    private const string Env = "500";
    private static readonly string FixtureRoot = Path.Combine("endpoints", "Files", "ZzProcessRoot");
    private static readonly string ProcessRoot = Directory.GetCurrentDirectory();
    private static readonly string EntityPath = Path.Combine(FixtureRoot, "entity.json");

    public FileSecretScopeTests()
    {
        EnsureReservedFile();
        Directory.CreateDirectory(FixtureRoot);
        File.WriteAllText(EntityPath, $$"""
            {
              "StorageType": "Local",
              "BaseDirectory": {{JsonSerializer.Serialize(ProcessRoot)}},
              "AllowedExtensions": [".db", ".json", ".key"],
              "AllowedEnvironments": ["{{Env}}"]
            }
            """);
        EndpointHandler.ReloadAllEndpoints();
    }

    public new void Dispose()
    {
        if (Directory.Exists(FixtureRoot))
            Directory.Delete(FixtureRoot, recursive: true);
        var leak = Path.Combine("endpoints", "Static", "ZzLeak");
        if (Directory.Exists(leak))
            Directory.Delete(leak, recursive: true);
        RestoreSessionKey();
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
    }

    // the upload test replaces the process key file with junk, and later classes need a usable one
    private static void RestoreSessionKey()
    {
        var path = Path.Combine(ProcessRoot, "portway.key");
        try
        {
            if (Convert.FromBase64String(File.ReadAllText(path).Trim()).Length >= 32)
                return;
        }
        catch (FormatException)
        {
        }

        File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
    }

    // the host may point auth.db elsewhere, so keep a reserved file at the process root for these tests
    private static void EnsureReservedFile()
    {
        var path = Path.Combine(ProcessRoot, "auth.db");
        if (!File.Exists(path))
            File.WriteAllText(path, string.Empty);
    }

    private string ListUrl => $"/api/{Env}/files/ZzProcessRoot/list";

    private static string IdOf(string path) => FileIdProtector.Protect(Env, path);

    [Fact]
    public async Task List_HidesSecretFiles()
    {
        var response = await _client.GetAsync(ListUrl, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var names = body.RootElement.GetProperty("value").EnumerateArray()
            .Select(v => v.GetProperty("fileName").GetString()!)
            .ToList();

        Assert.Contains(names, name => name.StartsWith("endpoints/", StringComparison.Ordinal));
        Assert.DoesNotContain("auth.db", names);
        Assert.DoesNotContain("portway.key", names);
        Assert.DoesNotContain(names, name => name.StartsWith("tokens/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Download_SecretFile_ReturnsNotFound()
    {
        Assert.True(File.Exists(Path.Combine(ProcessRoot, "auth.db")));

        var response = await _client.GetAsync($"/api/{Env}/files/ZzProcessRoot/{IdOf(Path.Combine(ProcessRoot, "auth.db"))}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Download_AllowedFile_Succeeds()
    {
        var allowed = Path.Combine(ProcessRoot, "endpoints", "SQL", "WMS", "Bins", "entity.json");

        var response = await _client.GetAsync($"/api/{Env}/files/ZzProcessRoot/{IdOf(allowed)}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Bins", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Delete_SecretFile_ReturnsNotFound()
    {
        var response = await _client.DeleteAsync($"/api/{Env}/files/ZzProcessRoot/{IdOf(Path.Combine(ProcessRoot, "auth.db"))}",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task StaticContentFile_TraversingToASecret_ReturnsNotFound()
    {
        var dir = Path.Combine("endpoints", "Static", "ZzLeak");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "entity.json"),
            $$"""{ "ContentType": "text/plain", "ContentFile": "../../../auth.db", "AllowedEnvironments": ["{{Env}}"] }""");
        EndpointHandler.ReloadAllEndpoints();

        var response = await _client.GetAsync($"/api/{Env}/ZzLeak", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Upload_OntoSecretFileName_Conflicts()
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("not a real key"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "portway.key");

        var response = await _client.PostAsync($"/api/{Env}/files/ZzProcessRoot?overwrite=true", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
}
