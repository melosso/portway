using PortwayApi.Tests.Support;
using Microsoft.Data.Sqlite;
using PortwayApi.Services;
using Xunit;

namespace PortwayApi.Tests.Services;

public class MetricsPersistenceTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"metrics-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_dbPath);
    }

    [Fact]
    public async Task Startup_HydratesPersistedRequests()
    {
        var ct = TestContext.Current.CancellationToken;

        // Creates the schema
        var setup = new MetricsPersistenceService(new MetricsService(), _dbPath);
        await setup.StartAsync(ct);
        await setup.StopAsync(ct);

        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync(ct);
            var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO RequestMetrics (Timestamp, StatusCode, Method, Source, Endpoint, Environment, Version, DurationMs) VALUES ($ts, 200, 'GET', 'api', 'Orders', '500', '', 7)";
            insert.Parameters.AddWithValue("$ts", DateTime.UtcNow.AddMinutes(-5).ToString("o"));
            for (var i = 0; i < 3; i++)
                await insert.ExecuteNonQueryAsync(ct);
        }

        var metrics = new MetricsService();
        var service = new MetricsPersistenceService(metrics, _dbPath);
        await service.StartAsync(ct);
        await Poll.UntilAsync(() => metrics.GetHealth(TimeSpan.FromHours(1), new HealthFilter()).Summary.Total >= 3, TimeSpan.FromSeconds(5), ct);
        await service.StopAsync(ct);

        Assert.Equal(3, metrics.GetHealth(TimeSpan.FromHours(1), new HealthFilter()).Summary.Total);
    }

    [Fact]
    public async Task QueuedRequests_PersistInOneCommit()
    {
        var ct = TestContext.Current.CancellationToken;
        var setup = new MetricsPersistenceService(new MetricsService(), _dbPath);
        await setup.StartAsync(ct);
        await setup.StopAsync(ct);

        await using var observer = new SqliteConnection($"Data Source={_dbPath}");
        await observer.OpenAsync(ct);
        long Scalar(string sql) { using var cmd = observer.CreateCommand(); cmd.CommandText = sql; return (long)cmd.ExecuteScalar()!; }
        var commitsBefore = FileChangeCounter();

        var metrics = new MetricsService();
        for (var i = 0; i < 120; i++)
            metrics.Record(200, "GET", endpoint: "Orders");
        var service = new MetricsPersistenceService(metrics, _dbPath);
        await service.StartAsync(ct);
        Assert.True(await Poll.UntilAsync(() => Scalar("SELECT COUNT(*) FROM RequestMetrics") == 120, TimeSpan.FromSeconds(10), ct));
        await service.StopAsync(ct);

        Assert.Equal(1u, FileChangeCounter() - commitsBefore);
    }

    // header bytes 24 to 27 count commits in rollback journal mode
    private uint FileChangeCounter()
    {
        using var file = new FileStream(_dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var header = new byte[28];
        file.ReadExactly(header);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));
    }
}
