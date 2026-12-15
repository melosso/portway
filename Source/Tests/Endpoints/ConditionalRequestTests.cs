using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Moq;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Middleware;
using PortwayApi.Services.Providers;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

public sealed class ConditionalRequestTests : ApiTestBase, IDisposable
{
    private const string Env = "COND";
    private const string Orders = $"/api/{Env}/CondTest/Orders";
    private const string Docs = $"/api/{Env}/files/CondDocs";

    private static readonly string[] EndpointDirs =
    [
        Path.Combine("endpoints", "SQL", "CondTest"),
        Path.Combine("endpoints", "Files", "CondDocs"),
    ];

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_conditional_{Guid.NewGuid():N}.db");

    public ConditionalRequestTests()
    {
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
        {
            connection.Execute("""
                CREATE TABLE Orders (Id INTEGER PRIMARY KEY, Total INTEGER NOT NULL);
                INSERT INTO Orders VALUES (1, 10), (2, 20);
                """);
        }

        WriteEndpoint(EndpointDirs[0], "Orders", new
        {
            DatabaseObjectName = "Orders",
            DatabaseObjectType = "Table",
            AllowedEnvironments = new[] { Env },
            AllowedMethods = new[] { "GET", "POST", "PUT", "PATCH", "MERGE", "DELETE" },
            WriteMode = "Table",
            PrimaryKey = "Id",
            AllowedColumns = new[] { "Id", "Total" },
        });
        WriteEndpoint(EndpointDirs[1], null, new
        {
            StorageType = "Local",
            BaseDirectory = $"cond-docs-{Guid.NewGuid():N}",
            AllowedEnvironments = new[] { Env },
        });
        EndpointHandler.ReloadAllEndpoints();

        SetAllowedEnvironments(Env);
        _mockEnvironmentSettingsProvider
            .Setup(p => p.LoadEnvironmentOrThrowAsync(It.IsAny<string>()))
            .ReturnsAsync(($"Data Source={_dbPath}", "localhost", new Dictionary<string, string>()));

        var converter = new ODataToSqlConverter([new SqliteProvider()]);
        _mockODataToSqlConverter
            .Setup(c => c.ConvertToSQL(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<SqlProviderType>(), It.IsAny<IReadOnlyList<EndpointRelationship>?>()))
            .Returns((string e, Dictionary<string, string> o, SqlProviderType p, IReadOnlyList<EndpointRelationship>? r) => converter.ConvertToSQL(e, o, p, r));
        _mockODataToSqlConverter
            .Setup(c => c.ConvertToSQL(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<SqlProviderType>(), It.IsAny<IReadOnlyList<EndpointRelationship>?>(), It.IsAny<IReadOnlyList<TenantPredicate>>()))
            .Returns((string e, Dictionary<string, string> o, SqlProviderType p, IReadOnlyList<EndpointRelationship>? r, IReadOnlyList<TenantPredicate> t) => converter.ConvertToSQL(e, o, p, r, t));
        _mockODataToSqlConverter
            .Setup(c => c.ConvertToCountSQL(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<SqlProviderType>(), It.IsAny<IReadOnlyList<TenantPredicate>>()))
            .Returns((string e, Dictionary<string, string> o, SqlProviderType p, IReadOnlyList<TenantPredicate> t) => converter.ConvertToCountSQL(e, o, p, t));
    }

    public new void Dispose()
    {
        foreach (var dir in EndpointDirs.Where(Directory.Exists))
            Directory.Delete(dir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    [Fact]
    public async Task SqlUpdateWithTheCurrentETag_Succeeds()
    {
        var etag = await ETag($"{Orders}/1");

        var response = await Send(HttpMethod.Put, $"{Orders}/1", etag, Json(new { Id = 1, Total = 11 }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(11, await Total(1));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task SqlWriteWithAStaleETag_Returns412AndChangesNothing(string method)
    {
        var stale = await ETag($"{Orders}/1");
        await Send(HttpMethod.Put, $"{Orders}/1", null, Json(new { Id = 1, Total = 12 }));

        var response = await Send(new HttpMethod(method), $"{Orders}/1", stale, method == "DELETE" ? null : Json(new { Id = 1, Total = 99 }));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
        Assert.Equal(ProblemJson.MediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(12, await Total(1));
    }

    [Fact]
    public async Task SecondWriterWithTheSameETag_Returns412()
    {
        var etag = await ETag($"{Orders}/2");

        var first = await Send(HttpMethod.Put, $"{Orders}/2", etag, Json(new { Id = 2, Total = 21 }));
        var second = await Send(HttpMethod.Put, $"{Orders}/2", etag, Json(new { Id = 2, Total = 22 }));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, second.StatusCode);
        Assert.Equal(21, await Total(2));
    }

    [Fact]
    public async Task IfMatchAnyOnAMissingResource_Returns412()
    {
        var response = await Send(HttpMethod.Delete, $"{Orders}/404", "*");

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task IfMatchAnyOnAnExistingResource_Succeeds()
    {
        var response = await Send(HttpMethod.Put, $"{Orders}/1", "*", Json(new { Id = 1, Total = 13 }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task WeakETag_NeverMatches()
    {
        var etag = await ETag($"{Orders}/1");

        var response = await Send(HttpMethod.Put, $"{Orders}/1", "W/" + etag, Json(new { Id = 1, Total = 14 }));

        Assert.Equal(HttpStatusCode.PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task FileDeleteFollowsTheSameRule()
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes("v1")), "file", "a.txt" } };
        var upload = await _client.PostAsync(Docs, form, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
        using var created = JsonDocument.Parse(await upload.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var file = $"{Docs}/{created.RootElement.GetProperty("fileId").GetString()}";
        var etag = await ETag(file);

        var stale = await Send(HttpMethod.Delete, file, "\"0000\"");
        var current = await Send(HttpMethod.Delete, file, etag);

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task SqlPost_RepeatedKey_InsertsOneRow()
    {
        var first = await Send(HttpMethod.Post, Orders, null, Json(new { Total = 50 }), key: "sql-post");
        var second = await Send(HttpMethod.Post, Orders, null, Json(new { Total = 50 }), key: "sql-post");

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), await second.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await Count(50));
    }

    [Theory]
    [InlineData("PATCH")]
    [InlineData("MERGE")]
    public async Task SqlUpdate_RepeatedKey_IsReplayedWithoutWriting(string method)
    {
        var first = await Send(new HttpMethod(method), $"{Orders}/1", null, Json(new { Id = 1, Total = 30 }), key: $"sql-{method}");
        await using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
            await connection.ExecuteAsync("UPDATE Orders SET Total = 31 WHERE Id = 1");

        var second = await Send(new HttpMethod(method), $"{Orders}/1", null, Json(new { Id = 1, Total = 30 }), key: $"sql-{method}");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(first.StatusCode, second.StatusCode);
        Assert.Equal(31, await Total(1));
    }

    [Fact]
    public async Task IdempotencyReplay_PrecedesTheIfMatchCheck()
    {
        var etag = await ETag($"{Orders}/2");
        var first = await Send(HttpMethod.Patch, $"{Orders}/2", etag, Json(new { Id = 2, Total = 25 }), key: "sql-replay-if-match");

        var retry = await Send(HttpMethod.Patch, $"{Orders}/2", etag, Json(new { Id = 2, Total = 25 }), key: "sql-replay-if-match");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
    }

    [Theory]
    [InlineData("\"a\"", "\"a\"", true)]
    [InlineData("\"b\", \"a\"", "\"a\"", true)]
    [InlineData("*", "\"a\"", true)]
    [InlineData("*", null, false)]
    [InlineData("W/\"a\"", "\"a\"", false)]
    [InlineData("\"b\"", "\"a\"", false)]
    public void IfMatchUsesStrongComparison(string ifMatch, string? current, bool expected) =>
        Assert.Equal(expected, ConditionalRequestMiddleware.Matches(ifMatch, current));

    [Fact]
    public void ProxyDoesNotForwardConditionalHeaders()
    {
        Assert.True(HeaderPolicy.StrippedFromClient.Contains("If-Match"));
        Assert.True(HeaderPolicy.StrippedFromClient.Contains("If-None-Match"));
    }

    private async Task<string> ETag(string url)
    {
        var response = await _client.GetAsync(url, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.ETag!.ToString();
    }

    private async Task<int> Total(int id)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        return await connection.ExecuteScalarAsync<int>("SELECT Total FROM Orders WHERE Id = @id", new { id });
    }

    private async Task<int> Count(int total)
    {
        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        return await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Orders WHERE Total = @total", new { total });
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string url, string? ifMatch, HttpContent? body = null, string? key = null)
    {
        using var request = new HttpRequestMessage(method, url) { Content = body };
        if (ifMatch is not null)
            request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        if (key is not null)
            request.Headers.TryAddWithoutValidation(IdempotencyMiddleware.HeaderName, key);
        return await _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static StringContent Json(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static void WriteEndpoint(string dir, string? name, object content)
    {
        var target = name is null ? dir : Path.Combine(dir, name);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "entity.json"), JsonSerializer.Serialize(content));
    }
}
