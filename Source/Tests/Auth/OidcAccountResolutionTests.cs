using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PortwayApi.Auth;
using PortwayApi.Endpoints;
using Xunit;

namespace PortwayApi.Tests.Auth;

public sealed class OidcAccountResolutionTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"portway_oidc_{Guid.NewGuid():N}.db");
    private AuthDbContext _db = null!;

    public async ValueTask InitializeAsync()
    {
        _db = new AuthDbContext(new DbContextOptionsBuilder<AuthDbContext>().UseSqlite($"Data Source={_dbPath}").Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public ValueTask DisposeAsync()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    private static OidcProvider Provider(bool createAccounts = false) => new() { Slug = "corp", Name = "Corp", CreateAccounts = createAccounts };

    private static OidcIdentity Identity(string subject, string username = "someone") => new(subject, username, "user@example.com", true, []);

    private async Task<AdminUser> Account(string role, string? externalId = null)
    {
        var account = new AdminUser
        {
            Username = "existing",
            PasswordHash = "hash",
            Email = "user@example.com",
            Role = role,
            Provider = externalId is null ? AdminUserProviders.Local : "corp",
            ExternalId = externalId
        };
        _db.AdminUsers.Add(account);
        await _db.SaveChangesAsync();
        return account;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifiedEmail_DoesNotLinkAnAdministrator(bool createAccounts)
    {
        var admin = await Account(AdminUserRoles.Administrator);

        var (account, problem) = await WebUiEndpointExtensions.ResolveAccountAsync(_db, Provider(createAccounts), Identity("s1"));

        Assert.Null(account);
        Assert.Equal(OidcFlow.NoAccount, problem);
        Assert.Null(admin.ExternalId);
    }

    [Fact]
    public async Task VerifiedEmail_LinksAViewer()
    {
        var viewer = await Account(AdminUserRoles.Viewer);

        var (account, _) = await WebUiEndpointExtensions.ResolveAccountAsync(_db, Provider(), Identity("s1"));

        Assert.Same(viewer, account);
        Assert.Equal("s1", viewer.ExternalId);
    }

    [Fact]
    public async Task VerifiedEmail_WithAnotherSubject_DoesNotOpenALinkedAccount()
    {
        await Account(AdminUserRoles.Viewer, "s1");

        var (account, _) = await WebUiEndpointExtensions.ResolveAccountAsync(_db, Provider(), Identity("s2"));

        Assert.Null(account);
    }

    [Fact]
    public async Task LinkedAdministrator_SignsInBySubject()
    {
        var admin = await Account(AdminUserRoles.Administrator, "s1");

        var (account, _) = await WebUiEndpointExtensions.ResolveAccountAsync(_db, Provider(), Identity("s1"));

        Assert.Same(admin, account);
    }

    [Fact]
    public async Task ProvisionedUsername_IsUniqueWithinTheMaximumLength()
    {
        var longName = new string('a', AdminUserService.UsernameMax);
        foreach (var (subject, name) in new[] { ("s1", longName), ("s2", longName), ("s3", "Existing"), ("s4", "existing") })
        {
            WebUiEndpointExtensions.Provision(_db, Provider(true), new OidcIdentity(subject, name, "", false, []));
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var names = await _db.AdminUsers.Select(u => u.Username).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Contains("existing-2", names);
        Assert.Equal(4, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n => Assert.Null(AdminUserService.ValidateUsername(n)));
    }
}
