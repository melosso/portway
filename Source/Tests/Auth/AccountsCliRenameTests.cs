using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PortwayApi.Auth;
using PortwayApi.Startup;
using Xunit;

namespace PortwayApi.Tests.Auth;

public sealed class AccountsCliRenameTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_rename_{Guid.NewGuid():N}.db");
    private AuthDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = new AuthDbContext(new DbContextOptionsBuilder<AuthDbContext>().UseSqlite($"Data Source={_dbPath}").Options);
        await _db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        await AccountsCli.CreateAsync(_db, "alice", "Cli-Pass-2026!long", AdminUserRoles.Administrator);
        await AccountsCli.CreateAsync(_db, "bob", "Cli-Pass-2026!long", AdminUserRoles.Viewer);
    }

    public ValueTask DisposeAsync()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Rename_ChangesOnlyTheUsername()
    {
        var before = await _db.AdminUsers.AsNoTracking().SingleAsync(u => u.Username == "alice", TestContext.Current.CancellationToken);

        Assert.Equal(0, await AccountsCli.RenameAsync(_db, "alice", "carol"));

        var after = await _db.AdminUsers.AsNoTracking().SingleAsync(u => u.Id == before.Id, TestContext.Current.CancellationToken);
        Assert.Equal(("carol", before.PasswordHash, before.Role), (after.Username, after.PasswordHash, after.Role));
    }

    [Theory]
    [InlineData("nobody", "carol")]
    [InlineData("alice", "bob")]
    [InlineData("alice", "")]
    public async Task Rename_RejectedInput_ChangesNothing(string username, string newName)
    {
        Assert.Equal(1, await AccountsCli.RenameAsync(_db, username, newName));
        Assert.Equal(["alice", "bob"], await _db.AdminUsers.AsNoTracking().Select(u => u.Username).Order().ToListAsync(TestContext.Current.CancellationToken));
    }
}
