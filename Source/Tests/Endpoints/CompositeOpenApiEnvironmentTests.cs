using System.Text.Json;
using PortwayApi.Classes;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// A composite endpoint without AllowedEnvironments documents the global allowlist
/// </summary>
public sealed class CompositeOpenApiEnvironmentTests : ApiTestBase, IDisposable
{
    private static readonly string Dir = Path.Combine("endpoints", "Proxy", "CompositeEnv", "Flow");

    public CompositeOpenApiEnvironmentTests()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(Path.Combine(Dir, "entity.json"), JsonSerializer.Serialize(new
        {
            Type = "Composite",
            Url = "http://localhost:8047/flow",
            Methods = new[] { "POST" },
            CompositeConfig = new { Name = "Flow", Steps = new[] { new { Name = "Create", Endpoint = "CompositeEnv/Other", Method = "POST" } } }
        }));
        EndpointHandler.ReloadAllEndpoints();
    }

    public new void Dispose()
    {
        Directory.Delete(Path.GetDirectoryName(Dir)!, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
    }

    [Fact]
    public async Task CompositeWithoutAllowedEnvironments_ListsGlobalAllowlist()
    {
        using var doc = JsonDocument.Parse(await _client.GetStringAsync("/docs/openapi.json", TestContext.Current.CancellationToken));

        var post = doc.RootElement.GetProperty("paths").EnumerateObject().Single(p => p.Name.EndsWith("/CompositeEnv/Flow")).Value.GetProperty("post");
        var env = post.GetProperty("parameters").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "env");

        Assert.Equal(["500", "700"], env.GetProperty("schema").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
    }
}
