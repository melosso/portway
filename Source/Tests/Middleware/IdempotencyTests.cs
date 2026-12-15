using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using PortwayApi.Services.Caching;
using PortwayApi.Tests.Base;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace PortwayApi.Tests.Middleware;

public sealed class IdempotencyTests : ApiTestBase
{
    private int _executions;

    [Fact]
    public async Task RetryWithTheSameKey_ReplaysTheFirstResponse()
    {
        using var host = await HostAsync();
        var client = host.GetTestClient();

        var first = await Send(client, "k-1", "{\"a\":1}");
        var second = await Send(client, "k-1", "{\"a\":1}");

        Assert.Equal(1, _executions);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("/api/500/Items/1", second.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task QuotedKey_IsTheSameKeyAsTheBareKey()
    {
        using var host = await HostAsync();
        var client = host.GetTestClient();

        await Send(client, "\"k-2\"", "{}");
        await Send(client, "k-2", "{}");

        Assert.Equal(1, _executions);
    }

    [Theory]
    [InlineData("{\"a\":2}", "/api/500/Items")]
    [InlineData("{\"a\":1}", "/api/500/Other")]
    public async Task ReusedKeyForAnotherRequest_Returns422(string body, string path)
    {
        using var host = await HostAsync();
        var client = host.GetTestClient();
        await Send(client, "k-3", "{\"a\":1}");

        var response = await Send(client, "k-3", body, path);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(ProblemJson.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, _executions);
    }

    [Fact]
    public async Task KeysAreIsolatedPerToken()
    {
        using var host = await HostAsync();
        var client = host.GetTestClient();

        await Send(client, "k-4", "{}", token: "token-a");
        await Send(client, "k-4", "{}", token: "token-b");

        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task ConcurrentRequestWithTheSameKey_Returns409()
    {
        var release = new TaskCompletionSource();
        using var host = await HostAsync(async context =>
        {
            Interlocked.Increment(ref _executions);
            await release.Task;
            context.Response.StatusCode = 201;
        });
        var client = host.GetTestClient();

        var first = Send(client, "k-5", "{}");
        Assert.True(await PortwayApi.Tests.Support.Poll.UntilAsync(() => Volatile.Read(ref _executions) == 1, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var second = await Send(client, "k-5", "{}");
        release.SetResult();

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await first).StatusCode);
    }

    [Fact]
    public async Task ServerError_IsNotStored()
    {
        using var host = await HostAsync(context =>
        {
            Interlocked.Increment(ref _executions);
            context.Response.StatusCode = 503;
            return Task.CompletedTask;
        });
        var client = host.GetTestClient();

        await Send(client, "k-6", "{}");
        await Send(client, "k-6", "{}");

        Assert.Equal(2, _executions);
    }

    [Theory]
    [InlineData("has space")]
    [InlineData("\"\"")]
    public async Task InvalidKey_Returns400(string key)
    {
        using var host = await HostAsync();

        var response = await Send(host.GetTestClient(), key, "{}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, _executions);
    }

    [Fact]
    public async Task OversizedKey_Returns400()
    {
        using var host = await HostAsync();

        var response = await Send(host.GetTestClient(), new string('k', IdempotencyMiddleware.MaxKeyLength + 1), "{}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RequestWithoutKey_IsNotStored()
    {
        using var host = await HostAsync();
        var client = host.GetTestClient();

        await Send(client, null, "{}");
        await Send(client, null, "{}");

        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task GatewayPipeline_RejectsAReusedKeyForAnotherBody()
    {
        SetAllowedEnvironments("500");

        await Send(_client, "pipeline-key", "{\"a\":1}", "/api/500/nonexistent-xyz-unknown", token: "test-token");
        var response = await Send(_client, "pipeline-key", "{\"a\":2}", "/api/500/nonexistent-xyz-unknown", token: "test-token");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.False(body.RootElement.GetProperty("success").GetBoolean());
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, string? key, string body, string path = "/api/500/Items", string token = "token-a")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        if (key is not null)
            request.Headers.TryAddWithoutValidation(IdempotencyMiddleware.HeaderName, key);
        return await client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private async Task<WebApplication> HostAsync(RequestDelegate? handler = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.UseMiddleware<IdempotencyMiddleware>(_factory.Services.GetRequiredService<CacheManager>());
        app.Run(handler ?? (async context =>
        {
            var id = Interlocked.Increment(ref _executions);
            context.Response.StatusCode = 201;
            context.Response.Headers.Location = "/api/500/Items/1";
            await context.Response.WriteAsJsonAsync(new { success = true, id, nonce = Guid.NewGuid() });
        }));
        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }
}
