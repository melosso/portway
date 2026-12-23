using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using Xunit;

namespace PortwayApi.Tests.Helpers;

public sealed class ODataLikeGuardTests
{
    private static readonly ODataToSqlConverter Converter = new([new MsSqlProvider(), new PostgreSqlProvider(), new MySqlProvider(), new SqliteProvider()]);

    [Theory]
    [InlineData(SqlProviderType.SqlServer, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.PostgreSql, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.MySql, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.Sqlite, "a_b", "%a!_b%")]
    [InlineData(SqlProviderType.Sqlite, "50%!", "%50!%!!%")]
    [InlineData(SqlProviderType.SqlServer, "x[1]", "%x![1]%")]
    [InlineData(SqlProviderType.Sqlite, "plain", "%plain%")]
    public void ContainsValueIsEscapedOnce(SqlProviderType provider, string value, string expected)
    {
        var (_, parameters) = Converter.ConvertToSQL("dbo.Items", new() { ["filter"] = $"contains(Name,'{value}')" }, provider);

        Assert.Contains(expected, parameters.Values);
    }
}
