namespace PortwayApi.Tests.Parity;

using Xunit;

// one database per provider for both parity classes, the classes of one collection run in sequence

[CollectionDefinition(nameof(MsSqlParityFixture))]
public sealed class MsSqlParityCollection : ICollectionFixture<MsSqlParityFixture>;

[CollectionDefinition(nameof(PostgreSqlParityFixture))]
public sealed class PostgreSqlParityCollection : ICollectionFixture<PostgreSqlParityFixture>;

[CollectionDefinition(nameof(MySqlParityFixture))]
public sealed class MySqlParityCollection : ICollectionFixture<MySqlParityFixture>;

[CollectionDefinition(nameof(MariaDbParityFixture))]
public sealed class MariaDbParityCollection : ICollectionFixture<MariaDbParityFixture>;

[CollectionDefinition(nameof(SqliteParityFixture))]
public sealed class SqliteParityCollection : ICollectionFixture<SqliteParityFixture>;
