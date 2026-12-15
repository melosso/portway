using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PortwayApi.Classes;
using PortwayApi.Middleware;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// Idempotency-Key and If-Match through the gateway for proxy, composite, webhook and file endpoints
/// </summary>
public sealed class EndpointTypeStandardsTests : ApiTestBase, IDisposable
{
    private const string Env = "500";
    private const int UpstreamPort = 8051;
    private const string Proxy = $"/api/{Env}/StdTypes/Items";
    private const string Composite = $"/api/{Env}/StdTypes/Flow";
    private const string Webhook = $"/api/{Env}/StdHooks/Hooks/Payments";
    private const string Files = $"/api/{Env}/files/StdDocs";

    private static readonly string[] EndpointDirs =
    [
        Path.Combine("endpoints", "Proxy", "StdTypes"),
        Path.Combine("endpoints", "Webhooks", "StdHooks"),
        Path.Combine("endpoints", "Files", "StdDocs"),
    ];

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_std_{Guid.NewGuid():N}.db");
    private readonly UpstreamCapture _upstream = new(UpstreamPort);

    public EndpointTypeStandardsTests()
    {
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
            connection.Execute("CREATE TABLE WebhookData (Id INTEGER PRIMARY KEY, WebhookId TEXT, Payload TEXT, ReceivedAt TEXT)");

        SetAllowedEnvironments(Env);
        Write(EndpointDirs[0], "Items", new { Url = $"http://localhost:{UpstreamPort}/items", Methods = new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }, AllowedEnvironments = new[] { Env } });
        Write(EndpointDirs[0], "Step", new { Url = $"http://localhost:{UpstreamPort}/step", Methods = new[] { "POST" }, AllowedEnvironments = new[] { Env } });
        Write(EndpointDirs[0], "Flow", new
        {
            Type = "Composite",
            Url = $"http://localhost:{UpstreamPort}/flow",
            Methods = new[] { "POST" },
            AllowedEnvironments = new[] { Env },
            CompositeConfig = new { Name = "Flow", Steps = new[] { new { Name = "Only", Endpoint = "StdTypes/Step", Method = "POST" } } },
        });
        Write(EndpointDirs[1], "Hooks", new { DatabaseObjectName = "WebhookData", AllowedColumns = new[] { "Payments" }, AllowedEnvironments = new[] { Env } });
        Write(EndpointDirs[2], null, new { StorageType = "Local", BaseDirectory = $"std-docs-{Guid.NewGuid():N}", AllowedEnvironments = new[] { Env } });
        EndpointHandler.ReloadAllEndpoints();
    }

    public new void Dispose()
    {
        foreach (var dir in EndpointDirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        _upstream.Dispose();
        base.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    protected override string ConnectionStringFor(string environment) =>
        environment == Env ? $"Data Source={_dbPath}" : base.ConnectionStringFor(environment);

    [Fact]
    public async Task ProxyPost_RepeatedKey_ReachesTheUpstreamOnce()
    {
        var first = await Send(HttpMethod.Post, Proxy, Json("{\"a\":1}"), key: "proxy-key");
        var second = await Send(HttpMethod.Post, Proxy, Json("{\"a\":1}"), key: "proxy-key");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Single(_upstream.Requests);
    }

    [Fact]
    public async Task CompositePost_RepeatedKey_RunsTheStepsOnce()
    {
        var first = await Send(HttpMethod.Post, Composite, Json("{\"a\":1}"), key: "composite-key");
        var second = await Send(HttpMethod.Post, Composite, Json("{\"a\":1}"), key: "composite-key");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(await Body(first), await Body(second));
        Assert.Single(_upstream.Requests);
    }

    [Fact]
    public async Task WebhookPost_RepeatedKey_StoresOneRow()
    {
        var first = await Send(HttpMethod.Post, Webhook, Json("{\"a\":1}"), key: "webhook-key");
        var second = await Send(HttpMethod.Post, Webhook, Json("{\"a\":1}"), key: "webhook-key");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await Body(first), await Body(second));
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        Assert.Equal(1, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM WebhookData"));
    }

    [Fact]
    public async Task FileUpload_RepeatedKey_StoresOneFile()
    {
        var first = await Send(HttpMethod.Post, Files, Upload(), key: "file-key");
        var second = await Send(HttpMethod.Post, Files, Upload(), key: "file-key");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await Body(first), await Body(second));
        using var list = JsonDocument.Parse(await Body(await _client.GetAsync($"{Files}/list", TestContext.Current.CancellationToken)));
        Assert.Equal(1, list.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task FileUpload_RepeatedKeyWithAnotherFile_Returns422()
    {
        await Send(HttpMethod.Post, Files, Upload(), key: "file-key-2");

        var response = await Send(HttpMethod.Post, Files, Upload("v2"), key: "file-key-2");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task MalformedMultipart_WithKey_ReachesTheHandler()
    {
        var body = new StringContent("--x\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\nabc", Encoding.UTF8);
        body.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("multipart/form-data; boundary=x");

        var response = await Send(HttpMethod.Post, Files, body, key: "broken-key");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ProxyWrite_CurrentETag_IsSentWithoutConditionalHeaders()
    {
        var etag = await ETag(Proxy);

        var response = await Send(HttpMethod.Put, Proxy, Json("{\"a\":2}"), ifMatch: etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("PUT", _upstream.Method);
        Assert.False(_upstream.Headers.ContainsKey("If-Match"));
        Assert.False(_upstream.Headers.ContainsKey("If-None-Match"));
    }

    [Fact]
    public async Task ProxyWrite_StaleETag_Returns412WithoutCallingTheUpstreamWrite()
    {
        var response = await Send(HttpMethod.Put, Proxy, Json("{\"a\":2}"), ifMatch: "\"stale\"");

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Equal("GET", _upstream.Method);
    }

    [Theory]
    [InlineData(Composite)]
    [InlineData(Webhook)]
    public async Task IfMatchOnAResourceWithoutAGetRepresentation_Returns412(string url)
    {
        var response = await Send(HttpMethod.Post, url, Json("{\"a\":1}"), ifMatch: "*");

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        Assert.Equal(0, connection.ExecuteScalar<int>("SELECT COUNT(*) FROM WebhookData"));
        Assert.DoesNotContain(_upstream.Requests, r => r.StartsWith("/step"));
    }

    [Fact]
    public async Task ProxyUpstreamRefusal_IsProblemJson()
    {
        _upstream.ResponseStatus = 401;

        var response = await _client.GetAsync(Proxy, TestContext.Current.CancellationToken);

        await AssertProblem(response, HttpStatusCode.BadGateway);
    }

    [Fact]
    public async Task CompositeStepFailure_IsProblemJson()
    {
        _upstream.ResponseStatus = 500;
        _upstream.ResponseBody = "{}";

        var response = await Send(HttpMethod.Post, Composite, Json("{\"a\":1}"));

        using var body = await AssertProblem(response, HttpStatusCode.InternalServerError);
        Assert.Equal("Only", body.RootElement.GetProperty("step").GetString());
    }

    [Theory]
    [InlineData($"/api/{Env}/StdHooks/Hooks/Unknown", "POST", HttpStatusCode.NotFound)]
    [InlineData($"{Files}/missing-file-id", "GET", HttpStatusCode.BadRequest)]
    [InlineData($"/api/{Env}/Masterdata/CostCenters?$search=x", "GET", HttpStatusCode.BadRequest)]
    public async Task EndpointTypeErrors_AreProblemJson(string url, string method, HttpStatusCode status)
    {
        var response = await Send(new HttpMethod(method), url, Json("{\"a\":1}"));

        await AssertProblem(response, status);
    }

    [Fact]
    public async Task PortwayBuiltSuccessBodies_HaveSuccessTrue()
    {
        var bodies = new[]
        {
            await Send(HttpMethod.Post, Composite, Json("{\"a\":1}")),
            await Send(HttpMethod.Post, Webhook, Json("{\"a\":1}")),
            await Send(HttpMethod.Post, Files, Upload()),
            await _client.GetAsync($"{Files}/list", TestContext.Current.CancellationToken),
        };

        foreach (var response in bodies)
        {
            Assert.True(response.IsSuccessStatusCode, response.RequestMessage?.RequestUri?.ToString());
            using var body = JsonDocument.Parse(await Body(response));
            Assert.True(body.RootElement.GetProperty("success").GetBoolean(), response.RequestMessage?.RequestUri?.ToString());
        }
    }

    private static async Task<JsonDocument> AssertProblem(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(PortwayApi.Helpers.ProblemJson.MediaType, response.Content.Headers.ContentType?.MediaType);
        var body = JsonDocument.Parse(await Body(response));
        Assert.Equal((int)status, body.RootElement.GetProperty("status").GetInt32());
        Assert.False(body.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(body.RootElement.GetProperty("error").GetString(), body.RootElement.GetProperty("detail").GetString());
        return body;
    }

    private async Task<string> ETag(string url)
    {
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.ToString();
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, HttpContent body, string? key = null, string? ifMatch = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body };
        if (key is not null)
            request.Headers.TryAddWithoutValidation(IdempotencyMiddleware.HeaderName, key);
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static Task<string> Body(HttpResponseMessage response) => response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static MultipartFormDataContent Upload(string content = "v1") => new() { { new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", "a.txt" } };

    private static void Write(string dir, string? name, object content)
    {
        var target = name is null ? dir : Path.Combine(dir, name);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "entity.json"), JsonSerializer.Serialize(content));
    }
}
