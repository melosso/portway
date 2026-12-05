using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text;
using Moq;
using PortwayApi.Tests.Base;
using PortwayApi.Tests.Support;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// Captures what the proxy actually sends upstream, one request at a time
/// </summary>
internal sealed class UpstreamCapture : IDisposable
{
    private readonly WebApplication _app;

    public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();
    public string? Method { get; private set; }
    public string? PathAndQuery { get; private set; }
    public string? Body { get; private set; }
    public string? ContentType { get; private set; }
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Extra response headers for the next reply, e.g. Set-Cookie
    /// </summary>
    public Dictionary<string, string> ResponseHeaders { get; } = new();

    public int? ResponseStatus { get; set; }

    public string? ResponseBody { get; set; }

    public UpstreamCapture(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.ListenLocalhost(port));
        _app = builder.Build();
        _app.Run(Capture);
        _app.StartAsync().GetAwaiter().GetResult();
    }

    private async Task Capture(HttpContext ctx)
    {
        Method = ctx.Request.Method;
        PathAndQuery = ctx.Request.Path + ctx.Request.QueryString;
        Requests.Enqueue(PathAndQuery);
        ContentType = ctx.Request.ContentType;
        Headers.Clear();
        foreach (var (key, value) in ctx.Request.Headers)
            Headers[key] = value.ToString();

        using (var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8))
            Body = await reader.ReadToEndAsync();

        foreach (var (k, v) in ResponseHeaders)
            ctx.Response.Headers.Append(k, v);

        if (ResponseStatus is { } status)
        {
            ctx.Response.StatusCode = status;
            if (ResponseBody is null)
                return;
        }

        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(ResponseBody is null
            ? """{"ok":true}"""
            : System.Text.RegularExpressions.Regex.Replace(ResponseBody, @"\{header:([^}]+)\}", m => Headers.GetValueOrDefault(m.Groups[1].Value, "")));
    }

    public void Dispose() => _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>
/// Protocol compatibility for proxy passthrough (JSON-RPC, XML, GraphQL, headers, cookies) via the demo endpoint targeting localhost:8020
/// </summary>
public class ProxyProtocolCompatibilityTests : ApiTestBase, IDisposable
{
    private const string ApiPath = "/api/500/CRM/Accounts";
    private readonly UpstreamCapture _upstream;

    public ProxyProtocolCompatibilityTests()
    {
        SetAllowedEnvironments("500", "700");
        _upstream = new UpstreamCapture(8020);
    }

    private void SetEnvironmentHeaders(Dictionary<string, string> headers)
    {
        _mockEnvironmentSettingsProvider
            .Setup(p => p.LoadEnvironmentOrThrowAsync(It.IsAny<string>()))
            .ReturnsAsync(("Server=localhost;Database=test;Trusted_Connection=True", "localhost", headers));
    }

    // Body passthrough

    [Fact]
    public async Task JsonRpcBody_ReachesUpstreamVerbatim()
    {
        var envelope = """{"jsonrpc":"2.0","method":"call","params":{"service":"common","method":"authenticate","args":["db","user","key",{}]}}""";

        var response = await _client.PostAsync(ApiPath, new StringContent(envelope, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("POST", _upstream.Method);
        Assert.Equal(envelope, _upstream.Body);
        Assert.Contains("application/json", _upstream.ContentType);
    }

    [Fact]
    public async Task GraphQlStylePost_QueryBodyReachesUpstreamVerbatim()
    {
        var query = """{"query":"{ getProductListing(first: 25) { edges { node { id name } } } }"}""";

        var response = await _client.PostAsync(ApiPath, new StringContent(query, Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(query, _upstream.Body);
    }

    [Fact]
    public async Task XmlBody_ReachesUpstreamWithContentTypePreserved()
    {
        var xml = """<?xml version="1.0"?><methodCall><methodName>execute</methodName></methodCall>""";

        var response = await _client.PostAsync(ApiPath, new StringContent(xml, Encoding.UTF8, "application/xml"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(xml, _upstream.Body);
        Assert.Contains("application/xml", _upstream.ContentType);
    }

    [Theory]
    [InlineData(StatusCodes.Status204NoContent)]
    [InlineData(StatusCodes.Status304NotModified)]
    public async Task BodylessStatus_WritesNoBody(int status)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Response.StatusCode = status;

        await PortwayApi.Services.ProxyRequestHandler.WriteBodyAsync(context.Response, "{\"ok\":true}");

        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task NoContentUpstream_Returns204WithoutBody()
    {
        _upstream.ResponseStatus = 204;
        // testserver passes a written body through, so a body on 204 fails the empty assertion
        var metrics = _factory.Services.GetRequiredService<PortwayApi.Services.MetricsService>();
        long ServerErrors() => metrics.GetSnapshot("24h").Errors.GetValueOrDefault("500");
        var serverErrorsBefore = ServerErrors();

        var response = await _client.DeleteAsync(ApiPath + "/1", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(serverErrorsBefore, ServerErrors());
    }

    // Query string passthrough

    [Fact]
    public async Task QueryParameters_PassThroughUntouched()
    {
        var response = await _client.GetAsync(ApiPath + "?filterfieldids=ItemCode&filtervalues=A0001&take=100", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("filterfieldids=ItemCode", _upstream.PathAndQuery);
        Assert.Contains("filtervalues=A0001", _upstream.PathAndQuery);
        Assert.Contains("take=100", _upstream.PathAndQuery);
    }

    // Environment header injection

    [Fact]
    public async Task EnvironmentHeaders_AreInjectedUpstream()
    {
        SetEnvironmentHeaders(new() { ["xc-token"] = "nocodb-secret-token" });

        var response = await _client.GetAsync(ApiPath, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nocodb-secret-token", _upstream.Headers["xc-token"]);
    }

    // Shared proxy cache

    private async Task<int> UpstreamCallsForTwoGets(string query, string firstCookie = "session=a", string secondCookie = "session=a")
    {
        foreach (var cookie in new[] { firstCookie, secondCookie })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ApiPath + query);
            request.Headers.Add("Cookie", cookie);
            var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        return _upstream.Requests.Count(r => r.EndsWith(query, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProxyCache_ReusesIdenticalRequest()
    {
        Assert.Equal(1, await UpstreamCallsForTwoGets($"?cache={Guid.NewGuid():N}"));
    }

    [Fact]
    public async Task ProxyCache_SeparatesCallersByCookie()
    {
        Assert.Equal(2, await UpstreamCallsForTwoGets($"?cache={Guid.NewGuid():N}", "session=a", "session=b"));
    }

    [Theory]
    [InlineData("Set-Cookie", "session=upstream; HttpOnly")]
    [InlineData("Cache-Control", "private, max-age=60")]
    [InlineData("Cache-Control", "no-store")]
    [InlineData("Vary", "X-User")]
    [InlineData("Vary", "*")]
    public async Task ProxyCache_SkipsPersonalizedResponse(string header, string value)
    {
        _upstream.ResponseHeaders[header] = value;

        Assert.Equal(2, await UpstreamCallsForTwoGets($"?cache={Guid.NewGuid():N}"));
    }

    [Fact]
    public async Task ProxyCache_StoresResponseVaryingOnKeyedHeader()
    {
        _upstream.ResponseHeaders["Vary"] = "Accept-Language, Cookie";

        Assert.Equal(1, await UpstreamCallsForTwoGets($"?cache={Guid.NewGuid():N}"));
    }

    // Authorization collision (basis of the Teable/AFAS auth-swap guidance)

    [Fact]
    public async Task AcceptedAuthorization_IsNotForwardedUpstream()
    {
        var response = await _client.GetAsync(ApiPath, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(_upstream.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task EnvironmentAuthorizationReplacesClientBearer()
    {
        SetEnvironmentHeaders(new() { ["Authorization"] = "Bearer upstream_token" });

        var response = await _client.GetAsync(ApiPath, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Bearer upstream_token", _upstream.Headers["Authorization"]);
    }

    [Fact]
    public async Task ClientCannotReplaceEnvironmentHeader()
    {
        SetEnvironmentHeaders(new() { ["DatabaseName"] = "500" });
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiPath);
        request.Headers.Add("databasename", "999");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("500", _upstream.Headers["DatabaseName"]);
    }

    // Cookie passthrough (basis of the SAP B1 session pattern)

    [Fact]
    public async Task ClientCookies_ReachUpstream()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ApiPath);
        request.Headers.Add("Cookie", "B1SESSION=abc123; ROUTEID=.node1");

        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("B1SESSION=abc123", _upstream.Headers["Cookie"]);
    }

    [Fact]
    public async Task UpstreamSetCookie_ReturnsToClient()
    {
        _upstream.ResponseHeaders["Set-Cookie"] = "B1SESSION=xyz789; Path=/; HttpOnly";

        var response = await _client.GetAsync(ApiPath, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(response.Headers, h =>
            h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) &&
            h.Value.Any(v => v.Contains("B1SESSION=xyz789")));
    }

    // Method translation (basis of the QUERY read-only GraphQL recipe)

    [Fact]
    public async Task PutMethod_TranslatesToMergeUpstream()
    {
        // Demo endpoint config: HttpMethodTranslation "PUT:MERGE" plus X-Custom-Original-Method append header
        var response = await _client.PutAsync(ApiPath + "(guid'11111111-1111-1111-1111-111111111111')", new StringContent("""{"Name":"Updated"}""", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("MERGE", _upstream.Method);
        Assert.Equal("PUT", _upstream.Headers["X-Custom-Original-Method"]);
    }

    public new void Dispose()
    {
        _upstream.Dispose();
        base.Dispose();
    }
}

/// <summary>
/// Content negotiation gates by endpoint type: proxy-family paths skip the JSON-only check, SQL paths keep it
/// </summary>
public class ContentNegotiationByEndpointTypeTests : ApiTestBase
{
    public ContentNegotiationByEndpointTypeTests()
    {
        SetAllowedEnvironments("500", "700");
    }

    [Fact]
    public async Task XmlPost_ToSqlEndpoint_Returns415()
    {
        var response = await _client.PostAsync("/api/700/Inventory/Products", new StringContent("<item/>", System.Text.Encoding.UTF8, "application/xml"), TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task JsonPost_ToSqlEndpoint_PassesContentGate()
    {
        var response = await _client.PostAsync("/api/700/Inventory/Products", new StringContent("""{"x":1}""", System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        // Downstream SQL failure is fine; the content gate specifically is what must not fire
        Assert.NotEqual(System.Net.HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }
}

/// <summary>
/// Pins URL construction for endpoint Urls with a baked query: paths join the path, queries merge with '&'
/// </summary>
public class QueryBearingUrlEndpointTests : ApiTestBase, IDisposable
{
    private const string EndpointDir = "endpoints/Proxy/QueryUrlTest";
    private readonly UpstreamCapture _upstream;

    public QueryBearingUrlEndpointTests()
    {
        SetAllowedEnvironments("500", "700");
        _upstream = new UpstreamCapture(8021);

        // Temporary endpoint fixture with a query baked into the Url; removed in Dispose
        Directory.CreateDirectory(EndpointDir);
        File.WriteAllText(Path.Combine(EndpointDir, "entity.json"), """
            {
              "Url": "http://localhost:8021/graphql?apikey=SECRET",
              "Methods": ["GET", "POST"]
            }
            """);
        PortwayApi.Classes.EndpointHandler.ReloadAllEndpoints();
    }

    [Fact]
    public async Task BakedQuery_TravelsWithPlainPost()
    {
        var response = await _client.PostAsync("/api/500/QueryUrlTest", new StringContent("""{"query":"{ ping }"}""", System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/graphql?apikey=SECRET", _upstream.PathAndQuery);
    }

    [Fact]
    public async Task ClientQuery_MergesAfterBakedQuery()
    {
        var response = await _client.GetAsync("/api/500/QueryUrlTest?x=1", TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/graphql?apikey=SECRET&x=1", _upstream.PathAndQuery);
    }

    [Fact]
    public async Task ClientParameter_CannotOverrideBakedParameter()
    {
        var response = await _client.GetAsync("/api/500/QueryUrlTest?apikey=evil&x=1", TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/graphql?apikey=SECRET&x=1", _upstream.PathAndQuery);
    }

    [Fact]
    public async Task RemainingPath_AppendsToPathNotQuery()
    {
        var response = await _client.GetAsync("/api/500/QueryUrlTest/sub/path", TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("/graphql/sub/path?apikey=SECRET", _upstream.PathAndQuery);
    }

    public new void Dispose()
    {
        _upstream.Dispose();
        TempDirectory.TryDelete(EndpointDir);
        PortwayApi.Classes.EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
    }
}
