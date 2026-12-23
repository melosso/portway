using Moq;
using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using PortwayApi.Interfaces;
using SqlKata.Compilers;
using Xunit;

namespace PortwayApi.Tests.Services;

public class ODataToSqlConverterTests
{
    private readonly ODataToSqlConverter _converter;

    public ODataToSqlConverterTests()
    {
        // Provide all registered providers (mirroring Program.cs registration)
        var providers = new ISqlProvider[]
        {
            new MsSqlProvider(),
            new PostgreSqlProvider(),
            new MySqlProvider(),
            new SqliteProvider()
        };

        _converter = new ODataToSqlConverter(providers);
    }

    [Fact]
    public void ConvertToSQL_BasicSelect_GeneratesCorrectSql()
    {
        // Arrange
        string entityName = "dbo.Items"; // Use the actual database object name (Items), not the endpoint name
        var odataParams = new Dictionary<string, string>
        {
            { "select", "ItemCode,Description" }
        };

        // Act
        var (sqlQuery, parameters) = _converter.ConvertToSQL(entityName, odataParams, SqlProviderType.SqlServer);

        // Assert
        Assert.NotNull(sqlQuery);
        Assert.Contains("SELECT", sqlQuery);
        Assert.Contains("[ItemCode]", sqlQuery);
        Assert.Contains("[Description]", sqlQuery);
        Assert.Contains("FROM", sqlQuery);
        Assert.Contains("[dbo].[Items]", sqlQuery); // Check for Items, not Products
    }

    [Fact]
    public void ConvertToSQL_WithFilter_GeneratesWhereClause()
    {
        // Arrange
        string entityName = "dbo.Items"; // Use the actual database object name
        var odataParams = new Dictionary<string, string>
        {
            { "filter", "ItemCode eq 'TEST001'" }
        };

        // Act
        var (sqlQuery, parameters) = _converter.ConvertToSQL(entityName, odataParams, SqlProviderType.SqlServer);

        // Assert
        Assert.NotNull(sqlQuery);
        Assert.Contains("WHERE", sqlQuery);
        Assert.True(parameters.Count > 0);
    }

    [Fact]
    public void ConvertToSQL_WithOrderBy_GeneratesOrderByClause()
    {
        // Arrange
        string entityName = "dbo.Items"; // Use the actual database object name
        var odataParams = new Dictionary<string, string>
        {
            { "orderby", "Description desc" }
        };

        // Act
        var (sqlQuery, parameters) = _converter.ConvertToSQL(entityName, odataParams, SqlProviderType.SqlServer);

        // Assert
        Assert.NotNull(sqlQuery);
        Assert.Contains("ORDER BY", sqlQuery);
        Assert.Contains("DESC", sqlQuery);
    }

    [Theory]
    [InlineData("tolower(Code) eq 'a_1'", "a_1")]
    [InlineData("contains(Code,'5%')", "%5!%%")]
    [InlineData("startswith(Code,'A_')", "A!_%")]
    [InlineData("endswith(Code,'x!')", "%x!")]
    [InlineData("contains(Code,'!_')", "%!!!_%")]
    [InlineData("not (contains(Code,'_'))", "%!_%")]
    public void StringFunction_EscapesWildcardsOnEveryProvider(string filter, string expected)
    {
        foreach (var type in new[] { SqlProviderType.SqlServer, SqlProviderType.PostgreSql, SqlProviderType.MySql, SqlProviderType.Sqlite })
        {
            var (_, parameters) = _converter.ConvertToSQL("dbo.Items", new Dictionary<string, string> { ["filter"] = filter }, type);
            Assert.Equal(expected, parameters.Values.OfType<string>().Single());
        }
    }

    [Theory]
    [InlineData("tolower(Code) ne 'a'")]
    [InlineData("toupper(Code) gt 'a'")]
    [InlineData("indexof(Code,'a') eq 2")]
    [InlineData("indexof(Code,'a') ne -1")]
    [InlineData("-1 lt indexof(Code,'a')")]
    [InlineData("Id eq 1 or not (indexof(Code,'a') gt 0)")]
    public void StringFunction_WithUnsupportedComparison_Throws(string filter) =>
        Assert.Throws<NotSupportedException>(() => _converter.ConvertToSQL("dbo.Items", new Dictionary<string, string> { ["filter"] = filter }, SqlProviderType.SqlServer));

    [Theory]
    [InlineData("indexof(Code,'a') eq -1", "like")]
    [InlineData("indexof(Code,'a') ge 0", "CHARINDEX")]
    [InlineData("0 le indexof(Code,'a')", "CHARINDEX")]
    public void IndexOf_ContainmentComparison_IsAccepted(string filter, string expected) =>
        Assert.Contains(expected, _converter.ConvertToSQL("dbo.Items", new Dictionary<string, string> { ["filter"] = filter }, SqlProviderType.SqlServer).Item1);
}
