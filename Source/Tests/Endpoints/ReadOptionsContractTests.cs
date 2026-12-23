using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Moq;
using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using PortwayApi.Tests.Base;
using Xunit;

namespace PortwayApi.Tests.Endpoints;

/// <summary>
/// Read options and paging rules shared by SQL, static and file list endpoints
/// </summary>
public sealed class ReadOptionsContractTests : ApiTestBase, IDisposable
{
    private const string Env = "500";
    private static readonly string SqlDir = Path.Combine("endpoints", "SQL", "ReadContract");
    private static readonly string FilesDir = Path.Combine("endpoints", "Files", "ReadContract");
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_readcontract_{Guid.NewGuid():N}.db");

    public ReadOptionsContractTests()
    {
        using (var connection = new SqliteConnection($"Data Source={_dbPath}"))
            connection.Execute("""
                CREATE TABLE Countries (Code TEXT PRIMARY KEY, Name TEXT NOT NULL);
                INSERT INTO Countries VALUES ('NL','Netherlands'),('DE','Germany'),('BE','Belgium');
                """);

        Directory.CreateDirectory(Path.Combine(SqlDir, "Countries"));
        File.WriteAllText(Path.Combine(SqlDir, "Countries", "entity.json"), JsonSerializer.Serialize(new
        {
            DatabaseObjectName = "Countries",
            DatabaseObjectType = "Table",
            AllowedEnvironments = new[] { Env },
            AllowedMethods = new[] { "GET", "QUERY" },
            PrimaryKey = "Code",
            AllowedColumns = new[] { "Code", "Name" }
        }));

        Directory.CreateDirectory(Path.Combine(SqlDir, "Generated"));
        File.WriteAllText(Path.Combine(SqlDir, "Generated", "entity.json"), JsonSerializer.Serialize(new
        {
            DatabaseObjectName = "GenerateItems",
            DatabaseObjectType = "TableValuedFunction",
            FunctionParameters = new[] { new { Name = "Since", SqlType = "date", Source = "Query", Required = false } },
            AllowedColumns = new[] { "Id" },
            AllowedEnvironments = new[] { Env }
        }));

        Directory.CreateDirectory(Path.Combine(FilesDir, "Docs"));
        File.WriteAllText(Path.Combine(FilesDir, "Docs", "entity.json"), JsonSerializer.Serialize(new
        {
            StorageType = "Local",
            BaseDirectory = $"read-contract-{Guid.NewGuid():N}",
            AllowedExtensions = new[] { ".csv" },
            AllowedEnvironments = new[] { Env }
        }));

        EndpointHandler.ReloadAllEndpoints();
        SetAllowedEnvironments(Env, "700", "CRM");

        var converter = new ODataToSqlConverter([new SqliteProvider()]);
        _mockODataToSqlConverter
            .Setup(c => c.ConvertToSQL(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<SqlProviderType>(), It.IsAny<IReadOnlyList<EndpointRelationship>?>()))
            .Returns((string e, Dictionary<string, string> o, SqlProviderType p, IReadOnlyList<EndpointRelationship>? r) => converter.ConvertToSQL(e, o, p, r));
        _mockODataToSqlConverter
            .Setup(c => c.ConvertToCountSQL(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<SqlProviderType>()))
            .Returns((string e, Dictionary<string, string> o, SqlProviderType p) => converter.ConvertToCountSQL(e, o, p));
    }

    protected override string ConnectionStringFor(string environment) => $"Data Source={_dbPath}";

    public new void Dispose()
    {
        Directory.Delete(SqlDir, recursive: true);
        Directory.Delete(FilesDir, recursive: true);
        EndpointHandler.ReloadAllEndpoints();
        base.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> Send(string url, string? queryBody = null)
    {
        using var request = new HttpRequestMessage(queryBody is null ? HttpMethod.Get : new HttpMethod("QUERY"), url);
        if (queryBody is not null)
            request.Content = new StringContent(queryBody, Encoding.UTF8, "application/json");
        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, raw.TrimStart().StartsWith('{') ? JsonElement.Parse(raw) : default);
    }

    private const string Sql = "/api/500/ReadContract/Countries";
    private const string Static = "/api/500/Masterdata/Countries";
    private const string FileEndpoint = "/api/500/files/ReadContract/Docs";
    private const string FileList = FileEndpoint + "/list";

    [Theory]
    [InlineData(Sql + "?$search=x")]
    [InlineData(Sql + "?$apply=aggregate(Code with countdistinct as N)")]
    [InlineData(Sql + "?$compute=Secret as S")]
    [InlineData(Sql + "?$format=xml")]
    [InlineData(Sql + "?$foo=1")]
    [InlineData("/api/500/ReadContract/Generated?$count=true")]
    [InlineData(Static + "?$expand=x")]
    [InlineData(Static + "?$search=x")]
    [InlineData(FileList + "?$filter=x")]
    [InlineData(FileList + "?$orderby=x")]
    public async Task UnsupportedOption_Returns400(string url)
    {
        var (status, body) = await Send(url);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("not supported", body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(Sql + "?$top=1&$top=3")]
    [InlineData(Sql + "?$filter=Code eq 'NL'&$FILTER=Code eq 'DE'")]
    [InlineData(Static + "?$top=1&$top=3")]
    [InlineData(FileList + "?$skip=1&$skip=2")]
    public async Task RepeatedOption_Returns400(string url)
    {
        var (status, body) = await Send(url);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("repeated", body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(Static + "?$top=-1")]
    [InlineData(Static + "?$skip=-5")]
    [InlineData(FileList + "?$top=-1")]
    [InlineData(Sql + "?$skip=-1")]
    public async Task NegativePaging_Returns400(string url)
    {
        var (status, _) = await Send(url);

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData(Sql + "?$count=yes")]
    [InlineData(Static + "?$count=1")]
    public async Task CountWithInvalidValue_Returns400(string url)
    {
        var (status, _) = await Send(url);

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData(Sql, """{"search":"x"}""")]
    [InlineData(Sql, """{"top":1,"$top":2}""")]
    [InlineData(Static, """{"expand":"x"}""")]
    public async Task QueryBodyWithUnsupportedOrRepeatedKey_Returns400(string url, string body)
    {
        var (status, _) = await Send(url, body);

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Proxy_ForwardsUnknownAndRepeatedOptions()
    {
        // proxy forwards these options to the connected service
        var (status, _) = await Send("/api/500/CRM/Accounts?$foo=1&$top=1&$top=2&$count=yes");

        Assert.NotEqual(HttpStatusCode.BadRequest, status);
        Assert.NotEqual(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task StaticWithoutFiltering_RefusesODataOptions()
    {
        // csv endpoint without filtering
        var (status, _) = await Send("/api/500/Production/Lines?$top=1");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData(Sql + "?$top=0")]
    [InlineData(Static + "?$top=0&$orderby=name")]
    public async Task ZeroTop_ReturnsNoNextLink(string url)
    {
        var (status, body) = await Send(url);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, body.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextLink").ValueKind);
    }

    [Fact]
    public async Task SqlPageWithoutOrderBy_IsOrderedByPrimaryKey()
    {
        var (status, body) = await Send(Sql + "?$top=2");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["BE", "DE"], body.GetProperty("value").EnumerateArray().Select(r => r.GetProperty("Code").GetString()));
    }

    [Fact]
    public async Task StaticFilteredPage_ReturnsNextLinkToFollowingPage()
    {
        var (status, body) = await Send(Static + "?$orderby=name&$select=name");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(10, body.GetProperty("count").GetInt32());
        var nextLink = body.GetProperty("nextLink").GetString()!;
        Assert.Equal("/api/500/Masterdata/Countries?$top=10&$skip=10&$select=name&$orderby=name", nextLink);

        var (nextStatus, next) = await Send(nextLink);
        Assert.Equal(HttpStatusCode.OK, nextStatus);
        Assert.Equal(10, next.GetProperty("count").GetInt32());
        Assert.NotEqual(body.GetProperty("value")[0].GetProperty("name").GetString(), next.GetProperty("value")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task StaticFilterableJsonWithoutOptions_ReturnsFirstPageEnvelope()
    {
        var (status, body) = await Send(Static);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(10, body.GetProperty("count").GetInt32());
        Assert.Equal("/api/500/Masterdata/Countries?$top=10&$skip=10", body.GetProperty("nextLink").GetString());
    }

    [Fact]
    public async Task StaticFilterableJsonHead_HasNoRawFileLength()
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, Static);
        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Content.Headers.ContentLength);
    }

    [Fact]
    public async Task StaticLastPage_ReturnsNoNextLink()
    {
        var (status, body) = await Send(Static + "?$top=100&$skip=200");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(39, body.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("nextLink").ValueKind);
    }

    [Fact]
    public async Task StaticCount_ReturnsTotalCountInBody()
    {
        var (status, body) = await Send(Static + "?$count=true&$top=1");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(239, body.GetProperty("totalCount").GetInt64());
        Assert.Contains("$count=true", body.GetProperty("nextLink").GetString());
    }

    [Fact]
    public async Task StaticQueryBodyWithTopOnly_ReturnsPage()
    {
        var (status, body) = await Send(Static, """{"top":2}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, body.GetProperty("count").GetInt32());
    }

    private async Task Upload(string name)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent("a,b"u8.ToArray()), "file", name } };
        var response = await _client.PostAsync(FileEndpoint, form, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task FileList_PagesByNameWithNextLink()
    {
        await Upload("c.csv");
        await Upload("a.csv");
        await Upload("b.csv");

        var (status, page) = await Send(FileList + "?$top=2");
        var (_, all) = await Send(FileList);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["a.csv", "b.csv"], page.GetProperty("value").EnumerateArray().Select(f => Path.GetFileName(f.GetProperty("fileName").GetString())));
        Assert.Equal("/api/500/files/ReadContract/Docs/list?$top=2&$skip=2", page.GetProperty("nextLink").GetString());
        Assert.Equal(3, all.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, all.GetProperty("nextLink").ValueKind);

        foreach (var file in all.GetProperty("value").EnumerateArray())
            await _client.DeleteAsync(file.GetProperty("url").GetString(), TestContext.Current.CancellationToken);
    }

    private static IEnumerable<string?> ParameterNames(JsonElement paths, string path, string method) =>
        paths.GetProperty(path).GetProperty(method).GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString());

    [Fact]
    public async Task OpenApiDocument_ListsAcceptedReadOptions()
    {
        var response = await _client.GetAsync("/docs/openapi.json", TestContext.Current.CancellationToken);
        var paths = JsonElement.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).GetProperty("paths");

        Assert.Contains("$count", ParameterNames(paths, "/api/{env}/Masterdata/Countries", "get"));
        Assert.True(paths.GetProperty("/api/{env}/Masterdata/Countries").GetProperty("query")
            .GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties").TryGetProperty("count", out _));
        Assert.DoesNotContain("$top", ParameterNames(paths, "/api/{env}/Production/Lines", "get"));
        var staticSchema = paths.GetProperty("/api/{env}/Masterdata/Countries").GetProperty("get").GetProperty("responses").GetProperty("200")
            .GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("properties");
        Assert.True(staticSchema.TryGetProperty("value", out _));
        Assert.True(staticSchema.TryGetProperty("nextLink", out _));
        var fileListParameters = ParameterNames(paths, "/api/{env}/files/ReadContract/Docs/list", "get").ToList();
        Assert.Contains("$top", fileListParameters);
        Assert.Contains("$skip", fileListParameters);
    }
}
