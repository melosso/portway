using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PortwayApi.Classes;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

public sealed class TableWriteResponseTests : ApiTestBase, IDisposable
{
    private const string Env = "TWR";
    private static readonly string EndpointDir = Path.Combine("endpoints", "SQL", "WriteResponse");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_twr_{Guid.NewGuid():N}.db");

    public TableWriteResponseTests()
    {
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
            connection.Execute("CREATE TABLE People (Id INTEGER PRIMARY KEY, NM TEXT, IBAN TEXT, Salary INTEGER DEFAULT 5000)");

        Directory.CreateDirectory(Path.Combine(EndpointDir, "People"));
        File.WriteAllText(Path.Combine(EndpointDir, "People", "entity.json"), JsonSerializer.Serialize(new
        {
            DatabaseObjectName = "People",
            AllowedEnvironments = new[] { Env },
            AllowedMethods = new[] { "GET", "POST", "PUT" },
            WriteMode = "Table",
            PrimaryKey = "Id",
            AllowedColumns = new[] { "Id;id", "NM;name", "IBAN;iban" },
            ResponseTransforms = new { Mask = new[] { "iban" } }
        }));
        EndpointHandler.ReloadAllEndpoints();
        SetAllowedEnvironments(Env);
    }

    public new void Dispose()
    {
        Directory.Delete(EndpointDir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    protected override string ConnectionStringFor(string environment) =>
        environment == Env ? $"Data Source={_dbPath}" : base.ConnectionStringFor(environment);

    [Fact]
    public async Task WriteResponse_ContainsAllowedColumnsByPublicName()
    {
        foreach (var (method, status) in new[] { (HttpMethod.Post, HttpStatusCode.Created), (HttpMethod.Put, HttpStatusCode.OK) })
        {
            using var request = new HttpRequestMessage(method, $"/api/{Env}/WriteResponse/People")
            {
                Content = new StringContent("""{"id":7,"name":"Ada","iban":"NL00BANK0123456789"}""", Encoding.UTF8, "application/json")
            };
            var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
            var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.True(status == response.StatusCode, raw);
            Assert.DoesNotContain("5000", raw);
            Assert.DoesNotContain("Salary", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"NM\"", raw);
            Assert.DoesNotContain("NL00BANK0123456789", raw);
            Assert.Contains("\"name\":\"Ada\"", raw);
        }
    }
}
