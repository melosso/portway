using System.IO;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using Xunit;

namespace PortwayApi.Tests.Helpers;

public class UrlValidatorTests : IDisposable
{
    private readonly string _configPath;

    public UrlValidatorTests()
    {
        _configPath = Path.GetTempFileName();
    }

    public void Dispose() => File.Delete(_configPath);

    private UrlValidator CreateValidator(string[] allowedHosts, string[]? blockedRanges = null)
    {
        // Provide 3+ hosts so DiscoverAllowedHosts() is skipped (the condition is <= 2)
        var hosts = allowedHosts.Length >= 3
            ? allowedHosts
            : allowedHosts.Concat(["_noop1_", "_noop2_"]).ToArray();

        File.WriteAllText(_configPath, JsonSerializer.Serialize(new
        {
            AllowedHosts = hosts,
            BlockedIpRanges = blockedRanges ?? Array.Empty<string>()
        }));

        return new UrlValidator(_configPath);
    }

    [Fact]
    public void IsUrlSafe_HostWildcardPattern_MatchesSingleSegment()
    {
        var validator = CreateValidator(["*.internal.test", "_noop1_", "_noop2_"]);
        Assert.True(validator.IsUrlSafe("https://svc.internal.test/"));
    }

    [Fact]
    public void IsUrlSafe_HostExactMatch_ReturnsTrue()
    {
        var validator = CreateValidator(["myhost.test", "_noop1_", "_noop2_"]);
        Assert.True(validator.IsUrlSafe("https://myhost.test/"));
    }

    [Fact]
    public void IsUrlSafe_HostCaseInsensitive_ReturnsTrue()
    {
        var validator = CreateValidator(["MyHost.Test", "_noop1_", "_noop2_"]);
        Assert.True(validator.IsUrlSafe("https://myhost.test/"));
        Assert.True(validator.IsUrlSafe("https://MYHOST.TEST/"));
    }

    [Fact]
    public void IsUrlSafe_HostMultipleWildcardPatterns_EachMatchesCorrectly()
    {
        var validator = CreateValidator(["*.prod.test", "*.dev.test", "local.test"]);
        Assert.True(validator.IsUrlSafe("https://app.prod.test/"));
        Assert.True(validator.IsUrlSafe("https://api.prod.test/"));
        Assert.True(validator.IsUrlSafe("https://app.dev.test/"));
        Assert.True(validator.IsUrlSafe("https://local.test/"));
    }

    [Fact]
    public void IsUrlSafe_HostWildcardPattern_DifferentPrefixesAllMatch()
    {
        var validator = CreateValidator(["*.internal.test", "_noop1_", "_noop2_"]);
        Assert.True(validator.IsUrlSafe("https://svc-a.internal.test/"));
        Assert.True(validator.IsUrlSafe("https://svc-b.internal.test/"));
        Assert.True(validator.IsUrlSafe("https://api.internal.test/"));
    }

    [Fact]
    public void IsUrlSafe_AllowedHost_PassesWithoutResolvingDns()
    {
        var validator = CreateValidator(["svc.invalid", "_noop1_", "_noop2_"]);
        Assert.True(validator.IsUrlSafe("http://svc.invalid/api"));
    }

    [Fact]
    public async Task ProxyClient_RefusesToConnectToBlockedAddress()
    {
        var client = ProxyClient(CreateValidator(["127.0.0.1", "_noop1_", "_noop2_"], ["127.0.0.0/8"]));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:1/", TestContext.Current.CancellationToken));

        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public async Task ProxyClient_DialsAllowedAddress()
    {
        var client = ProxyClient(CreateValidator(["127.0.0.1", "_noop1_", "_noop2_"], ["10.0.0.0/8"]));

        // Port 1 has no listener: a refused connection confirms the dial
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:1/", TestContext.Current.CancellationToken));

        Assert.IsType<SocketException>(ex.InnerException);
    }

    private static HttpClient ProxyClient(UrlValidator validator)
    {
        var services = new ServiceCollection().AddSingleton(validator);
        services.AddPortwayProxyHttpClient(new ConfigurationBuilder().Build());
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("ProxyClient");
    }

    [Theory]
    [InlineData("10.0.0.0/33")]
    [InlineData("10.0.0.0/-1")]
    [InlineData("10.0.0.0/8/8")]
    [InlineData("10.0.0/x")]
    [InlineData("fc00::/129")]
    [InlineData("private")]
    [InlineData("")]
    public void MalformedBlockedRange_PreventsStartup(string range)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CreateValidator(["a.test"], ["10.0.0.0/8", range]));

        Assert.Contains($"'{range}'", ex.Message);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData(" 127.0.0.0/8 ")]
    [InlineData("127.9.9.9/8")]
    [InlineData("::ffff:127.0.0.0/104")]
    public async Task BlockedRange_AcceptsEquivalentNotation(string range)
    {
        var client = ProxyClient(CreateValidator(["127.0.0.1"], [range]));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:1/", TestContext.Current.CancellationToken));

        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public async Task EmptyBlockedRanges_UseTheDefaultRanges()
    {
        var client = ProxyClient(CreateValidator(["10.1.2.3"], []));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://10.1.2.3:1/", TestContext.Current.CancellationToken));

        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Fact]
    public async Task McpProviderClient_RefusesToConnectToBlockedAddress()
    {
        var client = McpClient("mcp", CreateValidator(["a.test"], ["127.0.0.0/8"]));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:1/", TestContext.Current.CancellationToken));

        Assert.IsType<UnauthorizedAccessException>(ex.InnerException);
    }

    [Theory]
    [InlineData("mcp")]
    [InlineData("internal")]
    public async Task McpClient_ReturnsRedirectUnfollowed(string name)
    {
        using var listener = new TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync(TestContext.Current.CancellationToken);
            await socket.GetStream().ReadAtLeastAsync(new byte[16], 16, cancellationToken: TestContext.Current.CancellationToken);
            await socket.GetStream().WriteAsync("HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:1/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var client = McpClient(name, CreateValidator(["a.test"], ["10.0.0.0/8"]));
        var response = await client.GetAsync($"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/", TestContext.Current.CancellationToken);

        Assert.Equal(System.Net.HttpStatusCode.Found, response.StatusCode);
        await server;
    }

    private static HttpClient McpClient(string name, UrlValidator validator)
    {
        var services = new ServiceCollection().AddSingleton(validator);
        PortwayApi.Services.Mcp.McpServiceExtensions.AddMcpServices(services,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mcp:Enabled"] = "true" }).Build());
        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient(name);
    }
}
