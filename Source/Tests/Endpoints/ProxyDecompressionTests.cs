using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// An upstream that compresses its body must reach the client decoded, since the gateway buffers and re-encodes text
/// </summary>
public sealed class ProxyDecompressionTests
{
    private static string WritePolicy()
    {
        var path = Path.Combine(Path.GetTempPath(), $"portway_test_{Guid.NewGuid():N}_policy.json");
        File.WriteAllText(path, """{ "allowedHosts": ["127.0.0.1"], "blockedIpRanges": [] }""");
        return path;
    }

    private static async Task<TcpListener> ServeGzipOnceAsync(byte[] body, string encoding)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        _ = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            while (await reader.ReadLineAsync() is { Length: > 0 })
            {
            }

            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Encoding: {encoding}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        });

        return listener;
    }

    private static (HttpClient Client, ServiceProvider Services) BuildClient()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new UrlValidator(WritePolicy()));
        services.AddPortwayProxyHttpClient(new ConfigurationBuilder().Build());
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<IHttpClientFactory>().CreateClient(ProxyHttpClientExtensions.Client), provider);
    }

    [Fact]
    public async Task GzipBody_IsDecodedAndContentEncodingDropped()
    {
        const string json = """{"hello":"compressed"}""";
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            await gzip.WriteAsync(Encoding.UTF8.GetBytes(json));
        using var listener = await ServeGzipOnceAsync(buffer.ToArray(), "gzip");
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var (client, services) = BuildClient();
        using (client)
        using (services)
        {
            var response = await ProxyFailoverHelper.SendWithRetryAsync(
                client,
                url => new HttpRequestMessage(HttpMethod.Get, url),
                $"http://127.0.0.1:{port}/x",
                $"http://127.0.0.1:{port}/x",
                null, null, "test", _ => true, TestContext.Current.CancellationToken);

            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Empty(response.Content.Headers.ContentEncoding);
                Assert.Equal(json, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            }
        }
    }

    [Fact]
    public void ContentEncoding_IsStrippedFromUpstreamResponses() =>
        Assert.True(HeaderPolicy.StrippedFromUpstream.Contains("Content-Encoding"));
}
