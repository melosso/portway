using PortwayApi.Helpers;
using Xunit;

namespace PortwayApi.Tests.Helpers;

public sealed class FileSecretPathsTests
{
    private static string InProcessDirectory(params string[] parts) =>
        Path.GetFullPath(Path.Combine([Directory.GetCurrentDirectory(), .. parts]));

    [Theory]
    [InlineData("auth.db")]
    [InlineData("auth.db-wal")]
    [InlineData("mcp.db")]
    [InlineData("metrics.db")]
    [InlineData("portway.key")]
    [InlineData(".env")]
    [InlineData(".core/recovery.binlz4")]
    [InlineData(".backups/endpoints/SQL/Orders/entity.json")]
    [InlineData("environments/500/settings.json")]
    [InlineData("tokens/admin.txt")]
    public void ReservedFiles_AreReserved(string relative) =>
        Assert.True(FileSecretPaths.IsReserved(InProcessDirectory(relative)));

    [Theory]
    [InlineData("endpoints/SQL/Orders/entity.json")]
    [InlineData("log/portwayapi-20260101.log")]
    [InlineData("wwwroot/index.html")]
    [InlineData("appsettings.json")]
    public void OtherFiles_AreNotReserved(string relative) =>
        Assert.False(FileSecretPaths.IsReserved(InProcessDirectory(relative)));

    [Fact]
    public void FilesOutsideTheProcessDirectory_AreNotReserved() =>
        Assert.False(FileSecretPaths.IsReserved(Path.Combine(Path.GetTempPath(), "auth.db")));

    [Fact]
    public void ReservedNamesAreMatchedCaseInsensitively() =>
        Assert.True(FileSecretPaths.IsReserved(InProcessDirectory("AUTH.DB")));
}
