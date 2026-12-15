using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using PortwayApi.Services.Telemetry;
using PortwayApi.Tests.Base;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

public partial class HttpStandardsGuardTests : ApiTestBase
{
    [Fact]
    public void EveryResponseRecord_HasSuccessFlag()
    {
        var records = typeof(ErrorResponse).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(ErrorResponse).Namespace && t.Name.Split('`')[0].EndsWith("Response") && t.GetMethod("<Clone>$") is not null)
            .ToList();

        Assert.True(records.Count >= 8, $"expected the response records of Helpers, found {records.Count}");
        Assert.All(records, t => Assert.Contains(t.GetProperties(), p =>
            p.PropertyType == typeof(bool) && p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name == "success"));
    }

    public static TheoryData<string, string> ApiRequests => new()
    {
        { "GET", "/api/notallowed/SomeEndpoint" },
        { "POST", "/api/500/nonexistent-xyz-unknown" },
        { "GET", "/api/500/Sales/Invoices" },
        { "GET", "/api/500/files/CustomerData/list" }
    };

    [Theory]
    [MemberData(nameof(ApiRequests))]
    public async Task EveryApiJsonBody_HasSuccessFlagMatchingTheStatus(string method, string path)
    {
        SetAllowedEnvironments("500");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(response.IsSuccessStatusCode, body.RootElement.GetProperty("success").GetBoolean());
        if (response.IsSuccessStatusCode)
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        else
            AssertProblem(response, body.RootElement);
    }

    public static TheoryData<string, string> ErrorRequests => new()
    {
        { "GET", "/api/notallowed/SomeEndpoint" },
        { "POST", "/api/500/nonexistent-xyz-unknown" },
        { "GET", "/api/500/Sales/Invoices" },
        { "GET", "/no/such/route" },
        { "GET", "/docs/openapi/v9/openapi.json" }
    };

    [Theory]
    [MemberData(nameof(ErrorRequests))]
    public async Task EveryErrorBody_IsProblemJson(string method, string path)
    {
        SetAllowedEnvironments("500");
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.False(response.IsSuccessStatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertProblem(response, body.RootElement);
    }

    [Fact]
    public async Task MissingToken_IsProblemJson()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        var response = await _client.GetAsync("/api/500/Sales/Invoices", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertProblem(response, body.RootElement);
    }

    private static void AssertProblem(HttpResponseMessage response, JsonElement body)
    {
        Assert.Equal(ProblemJson.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("about:blank", body.GetProperty("type").GetString());
        Assert.Equal((int)response.StatusCode, body.GetProperty("status").GetInt32());
        Assert.Equal(response.ReasonPhrase ?? Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase((int)response.StatusCode), body.GetProperty("title").GetString());
        Assert.Equal(body.GetProperty("error").GetString(), body.GetProperty("detail").GetString());
        Assert.False(body.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task RateLimitedResponse_SendsRateLimitPolicyAndRateLimit()
    {
        using var host = await RateLimitedHostAsync(ipLimit: 5);

        var response = await host.GetTestClient().GetAsync("/api/500/anything", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"ip\";q=5;w=60", Header(response, "RateLimit-Policy"));
        Assert.Matches(RateLimitField(), Header(response, "RateLimit"));
        Assert.StartsWith("\"ip\";r=4;", Header(response, "RateLimit"));
    }

    [Fact]
    public async Task TooManyRequests_SendsDeltaSecondsRetryAfterAndRateLimitFields()
    {
        using var host = await RateLimitedHostAsync(ipLimit: 1);
        var client = host.GetTestClient();
        await client.GetAsync("/api/500/anything", TestContext.Current.CancellationToken);

        var response = await client.GetAsync("/api/500/anything", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Matches("^[0-9]+$", Header(response, "Retry-After"));
        Assert.Equal("\"ip\";q=1;w=60", Header(response, "RateLimit-Policy"));
        Assert.StartsWith("\"ip\";r=0;", Header(response, "RateLimit"));
        Assert.Matches(RateLimitField(), Header(response, "RateLimit"));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        AssertProblem(response, body.RootElement);
    }

    [Fact]
    public async Task OpenApiDocument_DocumentsTheRateLimitHeaders()
    {
        var response = await _client.GetAsync("/docs/openapi.json", TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var headers = doc.RootElement.GetProperty("components").GetProperty("responses").GetProperty("TooManyRequests").GetProperty("headers");
        Assert.True(headers.TryGetProperty("Retry-After", out _));
        Assert.True(headers.TryGetProperty("RateLimit-Policy", out _));
        Assert.True(headers.TryGetProperty("RateLimit", out _));
    }

    [Fact]
    public async Task OpenApiDocument_DocumentsIdempotencyKeyOnEveryPostPatchAndMerge()
    {
        SetAllowedEnvironments("500", "700", "Synergy", "WMS");
        var response = await _client.GetAsync("/docs/openapi.json", TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var operations = doc.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject().SelectMany(o => o.Name == "additionalOperations" ? o.Value.EnumerateObject().ToArray() : new[] { o }).Where(o => o.Name.ToUpperInvariant() is "POST" or "PATCH" or "MERGE").Select(o => (Path: p.Name, Operation: o.Value)))
            .ToList();

        Assert.NotEmpty(operations);
        Assert.All(operations, o =>
        {
            Assert.Contains(o.Operation.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == IdempotencyMiddleware.HeaderName && p.GetProperty("in").GetString() == "header");
            Assert.True(o.Operation.GetProperty("responses").TryGetProperty("409", out _), o.Path);
            Assert.True(o.Operation.GetProperty("responses").TryGetProperty("422", out _), o.Path);
        });
    }

    [Fact]
    public async Task OpenApiDocument_DocumentsIfMatchOnEveryUnsafeOperation()
    {
        SetAllowedEnvironments("500", "700", "Synergy", "WMS");
        var response = await _client.GetAsync("/docs/openapi.json", TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var operations = doc.RootElement.GetProperty("paths").EnumerateObject()
            .SelectMany(p => p.Value.EnumerateObject()
                .SelectMany(o => o.Name == "additionalOperations" ? o.Value.EnumerateObject().ToArray() : new[] { o })
                .Where(o => o.Name.ToUpperInvariant() is "POST" or "PUT" or "PATCH" or "DELETE" or "MERGE")
                .Select(o => (Path: p.Name, Method: o.Name, Operation: o.Value)))
            .ToList();

        Assert.Contains(operations, o => o.Method.ToUpperInvariant() == "MERGE");
        Assert.All(operations, o =>
        {
            Assert.Contains(o.Operation.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "If-Match" && p.GetProperty("in").GetString() == "header");
            Assert.True(o.Operation.GetProperty("responses").TryGetProperty("412", out _), $"{o.Method} {o.Path}");
        });
    }

    [Fact]
    public async Task CorsResponse_ExposesTheStandardHeaders()
    {
        SetAllowedEnvironments("500");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/500/files/CustomerData/list");
        request.Headers.Add("Origin", "https://console.example");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        var exposed = string.Join(",", response.Headers.GetValues("Access-Control-Expose-Headers")).Split(',', StringSplitOptions.TrimEntries);
        Assert.All(new[] { "ETag", "Location", "Retry-After", "RateLimit", "RateLimit-Policy", "Deprecation", "Sunset", "Link" }, h => Assert.Contains(h, exposed, StringComparer.OrdinalIgnoreCase));
    }

    private static string Header(HttpResponseMessage response, string name) =>
        Assert.Single(response.Headers.GetValues(name));

    [GeneratedRegex("^\"(ip|token)\";r=[0-9]+;t=[0-9]+$")]
    private static partial Regex RateLimitField();

    private static async Task<WebApplication> RateLimitedHostAsync(int ipLimit)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        var settings = new RateLimitSettings { Enabled = true, IpLimit = ipLimit, IpWindowSeconds = 60, TokenLimit = 1000, TokenWindowSeconds = 60 };
        app.UseMiddleware<RateLimiter>(settings, new InMemoryRateLimiterStore(TimeProvider.System), new RateLimiterState(), TimeProvider.System, NullLogger<RateLimiter>.Instance, new TelemetryOptions(), false);
        app.Run(context => context.Response.WriteAsync("ok"));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
