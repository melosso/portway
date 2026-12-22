using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Moq;
using PortwayApi.Auth;
using PortwayApi.Classes;
using PortwayApi.Middleware;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

public sealed class FileAndCompositeScopeTests : ApiTestBase, IDisposable
{
    private const string Env = "500";
    private static readonly string FilesDir = Path.Combine("endpoints", "Files", "ScopeNs");
    private static readonly string RootFileDir = Path.Combine("endpoints", "Files", "ScopeRoot");
    private static readonly string StorageRoot = Path.Combine(Path.GetTempPath(), "portway-file-scope-tests");

    public FileAndCompositeScopeTests()
    {
        WriteFile(Path.Combine(FilesDir, "Documents"), "documents");
        WriteFile(Path.Combine(FilesDir, "Sub", "Deep"), "deep");
        WriteFile(RootFileDir, "root");
        WriteFile(Path.Combine(RootFileDir, "list"), "root-list");
        EndpointHandler.ReloadAllEndpoints();
        SetAllowedEnvironments(Env);

        Token("documents", "files/ScopeNs/Documents");
        Token("deep", "files/ScopeNs/Sub/Deep");
        Token("wildcard", "files/ScopeNs/*");
        Token("namespace", "files/ScopeNs");
        Token("root", "files/ScopeRoot");
        Token("root-list", "files/ScopeRoot/list");
        Token("invoices", "Sales/Invoices");
        Token("composite-invoices", "composite/Sales/Invoices");
        Token("other", "CRM/Accounts");
    }

    public new void Dispose()
    {
        foreach (var dir in new[] { FilesDir, RootFileDir, StorageRoot }.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
    }

    private static void WriteFile(string dir, string baseDirectory)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "entity.json"), JsonSerializer.Serialize(new
        {
            StorageType = "Local",
            BaseDirectory = Path.Combine(StorageRoot, baseDirectory),
            AllowedEnvironments = new[] { Env }
        }));
    }

    private void Token(string token, string scopes) =>
        _mockTokenService.Setup(s => s.GetTokenDetailsByTokenAsync(token)).ReturnsAsync(new AuthToken
        {
            Username = token,
            TokenHash = "hash",
            TokenSalt = "salt",
            AllowedScopes = scopes,
            AllowedEnvironments = "*"
        });

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string token, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, $"/api/{Env}/{path}") { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("documents", "ScopeNs/Documents", true)]
    [InlineData("documents", "ScopeNs/Sub/Deep", false)]
    [InlineData("deep", "ScopeNs/Sub/Deep", true)]
    [InlineData("deep", "ScopeNs/Documents", false)]
    [InlineData("wildcard", "ScopeNs/Documents", true)]
    [InlineData("wildcard", "ScopeNs/Sub/Deep", true)]
    [InlineData("wildcard", "ScopeRoot", false)]
    [InlineData("namespace", "ScopeNs/Documents", true)]
    [InlineData("namespace", "ScopeRoot", false)]
    [InlineData("root", "ScopeRoot", true)]
    [InlineData("root", "ScopeRoot/list", false)]
    [InlineData("root-list", "ScopeRoot/list", true)]
    [InlineData("root-list", "ScopeRoot", false)]
    public async Task FileList_RequiresTheScopeOfTheEndpoint(string token, string endpoint, bool allowed)
    {
        var path = endpoint == "ScopeRoot" ? "files/ScopeRoot/some-file-id" : $"files/{endpoint}/list";

        var response = await Send(HttpMethod.Get, path, token);

        Assert.Equal(allowed, response.StatusCode != HttpStatusCode.Forbidden);
        if (allowed && endpoint != "ScopeRoot")
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task NestedFileEndpoint_RoundTripsThroughItsDownloadUrl()
    {
        var form = new MultipartFormDataContent { { new StringContent("deep content"), "file", "a.txt" } };
        var created = await Send(HttpMethod.Post, "files/ScopeNs/Sub/Deep", "deep", form);
        var body = await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(created.StatusCode == HttpStatusCode.Created, body);

        var url = created.Headers.Location!.OriginalString;
        Assert.StartsWith($"/api/{Env}/files/ScopeNs/Sub/Deep/", url);
        var download = await Send(HttpMethod.Get, url[$"/api/{Env}/".Length..], "deep");

        Assert.Equal("deep content", await download.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("invoices", "composite/Sales/Invoices", true)]
    [InlineData("composite-invoices", "composite/Sales/Invoices", true)]
    [InlineData("invoices", "Sales/Invoices", true)]
    [InlineData("composite-invoices", "Sales/Invoices", false)]
    [InlineData("other", "composite/Sales/Invoices", false)]
    [InlineData("other", "composite/Missing/Name", false)]
    public async Task CompositeRoute_UsesTheScopeOfTheEndpoint(string token, string path, bool allowed)
    {
        var response = await Send(HttpMethod.Post, path, token, new StringContent("{}", Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(allowed, response.StatusCode != HttpStatusCode.Forbidden);
        Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
        if (allowed)
            Assert.Contains("step", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CompositeRoute_WithUnknownName_Returns404() =>
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "composite/Missing/Name", "test-token",
            new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);

    [Fact]
    public async Task CompositeRoute_WithGet_Returns405() =>
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await Send(HttpMethod.Get, "composite/Sales/Invoices", "test-token")).StatusCode);

    [Theory]
    [InlineData("/api/500/composite/Sales/Invoices", "Sales/Invoices")]
    [InlineData("/api/500/Sales/Invoices", "Sales/Invoices")]
    [InlineData("/api/500/files/ScopeNs/Sub/Deep/list", "files/ScopeNs/Sub/Deep")]
    public void MetricsLabel_IsTheResolvedEndpoint(string path, string expected) =>
        Assert.Equal(expected, RequestMetricsExtensions.Label(path, _ => true).Endpoint);
}
