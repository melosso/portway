using System.Net;
using System.Text;
using System.Text.Json;
using PortwayApi.Classes;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// An upstream 401 or 403 returns 502
/// </summary>
public sealed class UpstreamRefusalTests : ApiTestBase, IDisposable
{
    private const string Env = "500";
    private const int UpstreamPort = 8046;
    private static readonly string Dir = Path.Combine("endpoints", "Proxy", "UpstreamRefusal");
    private readonly UpstreamCapture _upstream = new(UpstreamPort);

    public UpstreamRefusalTests()
    {
        SetAllowedEnvironments(Env);
        Write("Accounts", new { Url = $"http://localhost:{UpstreamPort}/accounts", Methods = new[] { "GET", "POST" }, AllowedEnvironments = new[] { Env } });
        Write("Flow", new
        {
            Type = "Composite",
            Url = $"http://localhost:{UpstreamPort}/flow",
            Methods = new[] { "POST" },
            AllowedEnvironments = new[] { Env },
            CompositeConfig = new { Name = "Flow", Steps = new[] { new { Name = "Create", Endpoint = "UpstreamRefusal/Accounts", Method = "POST" } } }
        });
        EndpointHandler.ReloadAllEndpoints();
    }

    private static void Write(string name, object entity)
    {
        Directory.CreateDirectory(Path.Combine(Dir, name));
        File.WriteAllText(Path.Combine(Dir, name, "entity.json"), JsonSerializer.Serialize(entity));
    }

    public new void Dispose()
    {
        Directory.Delete(Dir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        _upstream.Dispose();
        base.Dispose();
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task ProxyUpstreamRefusal_Returns502(int upstreamStatus)
    {
        _upstream.ResponseStatus = upstreamStatus;
        _upstream.ResponseHeaders["WWW-Authenticate"] = "Basic realm=\"erp\"";
        _upstream.ResponseBody = """{"upstream":"secret detail"}""";

        var response = await _client.GetAsync($"/api/{Env}/UpstreamRefusal/Accounts", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.False(response.Headers.Contains("WWW-Authenticate"));
        Assert.DoesNotContain("secret detail", body);
        Assert.Contains($"HTTP {upstreamStatus}", JsonElement.Parse(body).GetProperty("error").GetString());
    }

    [Fact]
    public async Task ProxyUpstreamNotFound_KeepsStatus()
    {
        _upstream.ResponseStatus = 404;

        var response = await _client.GetAsync($"/api/{Env}/UpstreamRefusal/Accounts", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task CompositeUpstreamRefusal_Returns502WithUpstreamStatus(int upstreamStatus)
    {
        _upstream.ResponseStatus = upstreamStatus;

        var response = await _client.PostAsync($"/api/{Env}/UpstreamRefusal/Flow",
            new StringContent("{}", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal(upstreamStatus, body.GetProperty("statusCode").GetInt32());
    }
}
