namespace PortwayApi.Tests.Parity;

using Dapper;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using SqlKata;
using Xunit;

/// <summary>
/// Parity oracle: the same scenarios run against every provider's real database (issue #29)
/// </summary>
[Trait("Category", "Parity")]
public abstract class ProviderParityTests<TFixture>(TFixture fixture)
    where TFixture : ParityDatabaseFixture
{
    private readonly TFixture _fixture = fixture;

    protected TFixture Fixture => _fixture;

    private ODataToSqlConverter CreateConverter() => new(
        [new PortwayApi.Services.Providers.MsSqlProvider(), new PortwayApi.Services.Providers.PostgreSqlProvider(),
         new PortwayApi.Services.Providers.MySqlProvider(), new PortwayApi.Services.Providers.SqliteProvider()]);

    [DockerFact]
    public async Task HealthQuery_Executes()
    {
        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var result = await connection.ExecuteScalarAsync<int>(_fixture.Provider.HealthCheckQuery);

        Assert.Equal(1, result);
    }

    [DockerFact]
    public async Task OData_FilterOrderAndPaging_ReturnsExpectedRows()
    {
        var odataParams = new Dictionary<string, string>
        {
            ["filter"] = "Price gt 20",
            ["orderby"] = "Price desc",
            ["top"] = "2",
            ["skip"] = "1",
        };

        var (sql, parameters) = CreateConverter().ConvertToSQL(
            _fixture.QualifiedProductsTable, odataParams, _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(sql, new DynamicParameters(parameters))).ToList();

        // Price > 20 leaves 149.50, 79.99, 33.10, 25.00; skip 1 take 2 = 79.99 and 33.10
        Assert.Equal(2, rows.Count);
        Assert.Equal("Rocket Skates", (string)rows[0].Name);
        Assert.Equal("Tornado Kit", (string)rows[1].Name);
    }

    [DockerFact]
    public async Task OData_ContainsFilter_MatchesRows()
    {
        var odataParams = new Dictionary<string, string> { ["filter"] = "contains(Name,'Kit')" };

        var (sql, parameters) = CreateConverter().ConvertToSQL(
            _fixture.QualifiedProductsTable, odataParams, _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(sql, new DynamicParameters(parameters))).ToList();

        Assert.Single(rows);
        Assert.Equal("Tornado Kit", (string)rows[0].Name);
    }

    [DockerFact]
    public async Task OData_StringFunctions_MatchWildcardsLiterally()
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            foreach (var (id, name) in new[] { (81, "Zq_1!"), (82, "ZqX1!"), (83, "Zq%1!"), (84, "Zq[1]") })
            {
                var insert = SqlTableWriteBuilder.BuildInsert(provider, _fixture.QualifiedProductsTable,
                    new Dictionary<string, object?> { ["Id"] = id, ["Name"] = name, ["Price"] = 999m });
                await connection.ExecuteAsync(insert.Sql, insert.Parameters);
            }

            async Task<List<int>> Ids(string filter)
            {
                var (sql, parameters) = CreateConverter().ConvertToSQL(_fixture.QualifiedProductsTable,
                    new Dictionary<string, string> { ["select"] = "Id", ["filter"] = $"Id gt 80 and Id lt 85 and ({filter})", ["orderby"] = "Id" }, _fixture.ProviderType);
                return (await connection.QueryAsync<int>(sql, new DynamicParameters(parameters))).ToList();
            }

            Assert.Equal([81], await Ids("tolower(Name) eq 'zq_1!'"));
            Assert.Equal([83], await Ids("contains(Name,'%')"));
            Assert.Equal([81], await Ids("startswith(Name,'Zq_')"));
            Assert.Equal([84], await Ids("endswith(Name,'[1]')"));
            Assert.Equal([82, 83, 84], await Ids("indexof(Name,'_') eq -1"));
        }
        finally
        {
            foreach (var id in new[] { 81, 82, 83, 84 })
            {
                var delete = SqlTableWriteBuilder.BuildDelete(provider, _fixture.QualifiedProductsTable, "Id", id);
                await connection.ExecuteAsync(delete.Sql, delete.Parameters);
            }
        }
    }

    [DockerFact]
    public async Task OData_CountSql_MatchesFilter()
    {
        var odataParams = new Dictionary<string, string> { ["filter"] = "Price lt 50" };

        var (sql, parameters) = CreateConverter().ConvertToCountSQL(
            _fixture.QualifiedProductsTable, odataParams, _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var count = await connection.ExecuteScalarAsync<long>(sql, new DynamicParameters(parameters));

        // 25.00, 5.25 and 33.10 fall under 50
        Assert.Equal(3, count);
    }

    [DockerFact]
    public async Task TvfColumns_AreDiscovered_OrEmptyWhenUnsupported()
    {
        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        if (!_fixture.Provider.SupportsTvf)
        {
            var none = await _fixture.Provider.GetTvfColumnsAsync(connection, _fixture.ProcedureSchema, "does_not_matter", CancellationToken.None);
            Assert.Empty(none);
            return;
        }

        var columns = await _fixture.Provider.GetTvfColumnsAsync(
            connection, _fixture.ProcedureSchema, _fixture.TvfName, CancellationToken.None);

        Assert.Equal(_fixture.TvfColumnCount, columns.Count);
        var price = columns.Single(c => c.DatabaseColumnName.Equals("Price", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("System.Decimal", price.ClrType);
    }

    [DockerFact]
    public async Task OData_TemplateDboSchema_ResolvesPerProvider()
    {
        // Copied entity.json templates say dbo; the resolver maps that to each provider's own schema
        var (sql, parameters) = CreateConverter().ConvertToSQL(
            "dbo.Products", new Dictionary<string, string>(), _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(sql, new DynamicParameters(parameters))).ToList();

        Assert.Equal(5, rows.Count);
    }

    [DockerFact]
    public async Task OData_YearFunction_FiltersByDatePart()
    {
        var odataParams = new Dictionary<string, string> { ["filter"] = "year(ReleasedAt) eq 2024" };

        var (sql, parameters) = CreateConverter().ConvertToSQL(
            _fixture.QualifiedProductsTable, odataParams, _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(sql, new DynamicParameters(parameters))).ToList();

        Assert.Equal(3, rows.Count);
    }

    [DockerFact]
    public async Task OData_StartsWithFilter_MatchesRow()
    {
        var odataParams = new Dictionary<string, string> { ["filter"] = "startswith(Name,'Bird')" };

        var (sql, parameters) = CreateConverter().ConvertToSQL(
            _fixture.QualifiedProductsTable, odataParams, _fixture.ProviderType);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(sql, new DynamicParameters(parameters))).ToList();

        Assert.Single(rows);
        Assert.Equal("Bird Seed", (string)rows[0].Name);
    }

    [DockerFact]
    public async Task WriteProcedure_InsertsAndReturnsRow_WithDialectInvocation()
    {
        Assert.SkipUnless(_fixture.Provider.SupportsProcedures, "provider has no stored procedures");
        // Mirrors SqlRequestHandler's write path: DynamicParameters plus BuildProcedureInvocation
        var parameters = new DynamicParameters();
        parameters.Add("@Method", "INSERT");
        parameters.Add("@Id", 60);
        parameters.Add("@Name", "Dynamite");
        parameters.Add("@Price", 9.75m);

        var (commandText, commandType) = _fixture.Provider.BuildProcedureInvocation(
            _fixture.ProcedureSchema, _fixture.WriteProcedureName, parameters.ParameterNames.ToList());

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            var rows = (await connection.QueryAsync(commandText, parameters, commandType: commandType)).ToList();

            var row = Assert.Single(rows);
            Assert.Equal("Dynamite", (string)row.Name);
            Assert.Equal(60, Convert.ToInt32(row.Id));
        }
        finally
        {
            // Leave the seed data untouched for the read scenarios
            await connection.ExecuteAsync(_fixture.DeleteProductByIdSql, new { Id = 60 });
        }
    }

    [DockerFact]
    public async Task TableWrite_InsertUpdateDelete_Roundtrip()
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            var insert = PortwayApi.Helpers.SqlTableWriteBuilder.BuildInsert(provider, _fixture.QualifiedProductsTable,
                new Dictionary<string, object?> { ["Id"] = 80, ["Name"] = "Detonator", ["Price"] = 3.50m });
            await connection.ExecuteAsync(insert.Sql, insert.Parameters);

            var update = PortwayApi.Helpers.SqlTableWriteBuilder.BuildUpdate(provider, _fixture.QualifiedProductsTable, "Id", 80,
                new Dictionary<string, object?> { ["Price"] = 4.25m });
            Assert.Equal(1, await connection.ExecuteAsync(update.Sql, update.Parameters));

            var select = PortwayApi.Helpers.SqlTableWriteBuilder.BuildSelectByKey(provider, _fixture.QualifiedProductsTable, ["Price"], "Id", 80);
            var row = (await connection.QueryAsync(select.Sql, select.Parameters)).Single();
            Assert.Equal(4.25m, Convert.ToDecimal(row.Price));
        }
        finally
        {
            var delete = PortwayApi.Helpers.SqlTableWriteBuilder.BuildDelete(provider, _fixture.QualifiedProductsTable, "Id", 80);
            await connection.ExecuteAsync(delete.Sql, delete.Parameters);
        }
    }

    [DockerFact]
    public Task GuidKey_MatchesNativeColumn() => AssertGuidKeyRoundtrip(_fixture.QualifiedGuidKeysTable);

    [DockerFact]
    public Task GuidKey_MatchesTextColumn() => AssertGuidKeyRoundtrip(_fixture.QualifiedTextKeysTable);

    [DockerFact]
    public Task GuidValue_InsertsAndUpdatesNativeColumn() => AssertGuidValueWrites(_fixture.QualifiedGuidKeysTable);

    [DockerFact]
    public Task GuidValue_InsertsAndUpdatesTextColumn() => AssertGuidValueWrites(_fixture.QualifiedTextKeysTable);

    private async Task AssertGuidValueWrites(string table)
    {
        const string inserted = "11111111-2222-4333-8444-555555555555";
        const string updated = "66666666-2222-4333-8444-555555555555";
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var insert = SqlTableWriteBuilder.BuildInsert(provider, table, new Dictionary<string, object?> { ["Id"] = inserted, ["Name"] = "New" });
        Assert.Equal(1, await connection.ExecuteAsync(insert.Sql, insert.Parameters));

        var update = SqlTableWriteBuilder.BuildUpdate(provider, table, "Id", inserted, new Dictionary<string, object?> { ["Id"] = updated });
        Assert.Equal(1, await connection.ExecuteAsync(update.Sql, update.Parameters));

        var delete = SqlTableWriteBuilder.BuildDelete(provider, table, "Id", updated);
        Assert.Equal(1, await connection.ExecuteAsync(delete.Sql, delete.Parameters));
    }

    [DockerFact]
    public async Task TypeMismatch_IsClassifiedWhenRaised()
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        foreach (var (table, key) in new (string Table, object Key)[]
        {
            (_fixture.QualifiedGuidKeysTable, "abc"),
            (_fixture.QualifiedGuidKeysTable, "3f2a1b4c111142228333444455556666x"),
            (_fixture.QualifiedGuidKeysTable, 123),
            (_fixture.QualifiedProductsTable, "abc"),
            (_fixture.QualifiedProductsTable, ParityDatabaseFixture.GuidKey),
        })
        {
            var select = SqlTableWriteBuilder.BuildSelectByKey(provider, table, ["Id"], "Id", key);
            try
            {
                Assert.Empty(await connection.QueryAsync(select.Sql, select.Parameters));
            }
            catch (System.Data.Common.DbException ex)
            {
                Assert.True(SqlErrorClassifier.IsTypeMismatch(ex), $"{table} {key}: {SqlErrorClassifier.DescribeForLog(ex)}");
            }
        }
    }

    private async Task AssertGuidKeyRoundtrip(string table)
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        // rolled back on dispose, the http parity class reads the same rows
        await using var transaction = await connection.BeginTransactionAsync();

        var (sql, parameters) = CreateConverter().ConvertToSQL(table, new Dictionary<string, string> { ["select"] = "Name" },
            _fixture.ProviderType, null, [new TenantPredicate("Id", ParityDatabaseFixture.GuidKey)]);
        Assert.Equal("Kept", Assert.Single(await connection.QueryAsync<string>(sql, new DynamicParameters(parameters), transaction)));

        var update = SqlTableWriteBuilder.BuildUpdate(provider, table, "Id", ParityDatabaseFixture.GuidKey,
            new Dictionary<string, object?> { ["Name"] = "Changed" });
        Assert.Equal(1, await connection.ExecuteAsync(update.Sql, update.Parameters, transaction));

        var select = SqlTableWriteBuilder.BuildSelectByKey(provider, table, ["Name"], "Id", ParityDatabaseFixture.GuidKey);
        Assert.Equal("Changed", (string)Assert.Single(await connection.QueryAsync(select.Sql, select.Parameters, transaction)).Name);

        var delete = SqlTableWriteBuilder.BuildDelete(provider, table, "Id", ParityDatabaseFixture.RemovableGuidKey);
        Assert.Equal(1, await connection.ExecuteAsync(delete.Sql, delete.Parameters, transaction));
    }

    private async Task<List<int>> TenantIds(string column, string value, string? filter = null)
    {
        var odata = new Dictionary<string, string> { ["select"] = "Id" };
        if (filter is not null)
            odata["filter"] = filter;
        var (sql, parameters) = CreateConverter().ConvertToSQL(_fixture.QualifiedProductsTable, odata, _fixture.ProviderType, null, [new TenantPredicate(column, value)]);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        return (await connection.QueryAsync<int>(sql, new DynamicParameters(parameters))).Order().ToList();
    }

    [DockerFact]
    public async Task Tenant_IntegerColumnConfinesRead() =>
        Assert.Equal([1, 2], await TenantIds("CategoryId", "10", "Id eq 4 or Price gt 0"));

    [DockerFact]
    public async Task Tenant_TextColumnConfinesRead() =>
        Assert.Equal([1], await TenantIds("Name", "Anvil", "Name ne 'Anvil' or Id gt 0"));

    [DockerFact]
    public async Task Tenant_CountConfined()
    {
        var (sql, parameters) = CreateConverter().ConvertToCountSQL(_fixture.QualifiedProductsTable,
            new Dictionary<string, string> { ["filter"] = "Price gt 0 or Id gt 0" }, _fixture.ProviderType, [new TenantPredicate("CategoryId", "10")]);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.Equal(2L, Convert.ToInt64(await connection.ExecuteScalarAsync(sql, new DynamicParameters(parameters))));
    }

    [DockerFact]
    public async Task Tenant_TableWritesConfined()
    {
        var provider = _fixture.Provider;
        var table = _fixture.QualifiedProductsTable;
        TenantPredicate[] tools = [new("CategoryId", "10")];
        TenantPredicate[] toys = [new("CategoryId", "20")];
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            var insert = SqlTableWriteBuilder.BuildInsert(provider, table,
                new Dictionary<string, object?> { ["Id"] = 90, ["Name"] = "Catapult", ["Price"] = 9.00m, ["CategoryId"] = TenantSql.Literal("20") });
            await connection.ExecuteAsync(insert.Sql, insert.Parameters);

            var otherUpdate = SqlTableWriteBuilder.BuildUpdate(provider, table, "Id", 90, new Dictionary<string, object?> { ["Price"] = 1m }, tools);
            Assert.Equal(0, await connection.ExecuteAsync(otherUpdate.Sql, otherUpdate.Parameters));
            var otherDelete = SqlTableWriteBuilder.BuildDelete(provider, table, "Id", 90, tools);
            Assert.Equal(0, await connection.ExecuteAsync(otherDelete.Sql, otherDelete.Parameters));
            Assert.Empty(await connection.QueryAsync(SqlTableWriteBuilder.BuildSelectByKey(provider, table, ["Id"], "Id", 90, tools).Sql,
                SqlTableWriteBuilder.BuildSelectByKey(provider, table, ["Id"], "Id", 90, tools).Parameters));

            var ownUpdate = SqlTableWriteBuilder.BuildUpdate(provider, table, "Id", 90, new Dictionary<string, object?> { ["Price"] = 2m }, toys);
            Assert.Equal(1, await connection.ExecuteAsync(ownUpdate.Sql, ownUpdate.Parameters));
        }
        finally
        {
            var delete = SqlTableWriteBuilder.BuildDelete(provider, table, "Id", 90);
            await connection.ExecuteAsync(delete.Sql, delete.Parameters);
        }
    }

    [DockerFact]
    public async Task Webhook_InsertReturnsId()
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var ids = new List<long>();
        foreach (var hook in new[] { "orders", "invoices" })
        {
            var insert = SqlTableWriteBuilder.BuildInsertReturningId(provider, _fixture.QualifiedWebhookTable,
                new Dictionary<string, object?> { ["WebhookId"] = hook, ["Payload"] = """{"a":1}""", ["ReceivedAt"] = DateTime.UtcNow });
            ids.Add(Convert.ToInt64(await connection.ExecuteScalarAsync(insert.Sql, insert.Parameters)));
        }

        Assert.True(ids[0] > 0);
        Assert.Equal(ids[0] + 1, ids[1]);
        var select = SqlTableWriteBuilder.BuildSelectByKey(provider, _fixture.QualifiedWebhookTable, ["WebhookId"], "Id", (int)ids[1]);
        var row = (await connection.QueryAsync(select.Sql, select.Parameters)).Cast<IDictionary<string, object>>().Single();
        Assert.Equal("invoices", row["WebhookId"]);
    }

    private async Task<Exception?> InsertDelivery(string webhookId, string? deliveryId)
    {
        var provider = _fixture.Provider;
        await using var connection = provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var insert = SqlTableWriteBuilder.BuildInsertReturningId(provider, _fixture.QualifiedWebhookTable,
            new Dictionary<string, object?> { ["WebhookId"] = webhookId, ["Payload"] = """{"a":1}""", ["ReceivedAt"] = DateTime.UtcNow, ["DeliveryId"] = deliveryId });
        try
        {
            await connection.ExecuteScalarAsync(insert.Sql, insert.Parameters);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    [DockerFact]
    public async Task Webhook_SecondDelivery_IsClassifiedAsDuplicateKey()
    {
        var deliveryId = $"evt-{Guid.NewGuid():N}";

        Assert.Null(await InsertDelivery("dedupe", deliveryId));
        var duplicate = await InsertDelivery("dedupe", deliveryId);

        var dbException = Assert.IsAssignableFrom<System.Data.Common.DbException>(duplicate);
        Assert.True(SqlErrorClassifier.IsDuplicateKey(dbException));
        Assert.Null(await InsertDelivery("other-hook", deliveryId));
    }

    [DockerFact]
    public async Task Webhook_NullDeliveryIds_AreNotDuplicates()
    {
        Assert.Null(await InsertDelivery("no-dedupe", null));
        Assert.Null(await InsertDelivery("no-dedupe", null));
    }

    [DockerFact]
    public async Task Webhook_ConcurrentIdenticalDeliveries_StoreOneRow()
    {
        var deliveryId = $"evt-{Guid.NewGuid():N}";

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => InsertDelivery("concurrent", deliveryId)));

        Assert.Single(results, r => r is null);
        Assert.All(results.OfType<System.Data.Common.DbException>(), ex => Assert.True(SqlErrorClassifier.IsDuplicateKey(ex), ex.Message));
        Assert.Equal(7, results.OfType<System.Data.Common.DbException>().Count());
    }

    private RelationalExpandSpec CategorySpec() => new(
        "Category", _fixture.QualifiedCategoriesTable, "CategoryId", "CategoryId",
        new[] { "CategoryId", "CategoryName" });

    [DockerFact]
    public async Task Expand_LeftJoin_KeepsRowsWithoutMatch()
    {
        // 3 and 5 lack a category
        var query = new Query(_fixture.QualifiedProductsTable)
            .Select($"{_fixture.QualifiedProductsTable}.Id", $"{_fixture.QualifiedProductsTable}.Name");
        query = OdataExpandJoinBuilder.Apply(query, _fixture.QualifiedProductsTable, new[] { CategorySpec() });
        var compiled = _fixture.Provider.GetCompiler().Compile(query);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(compiled.Sql, new DynamicParameters(compiled.NamedBindings)))
            .Cast<IDictionary<string, object>>()
            .ToList();

        Assert.Equal(5, rows.Count);
        Assert.All(rows, r => Assert.True(r.ContainsKey("Category.CategoryName")));
        Assert.Equal([3, 5], rows.Where(r => r["Category.CategoryName"] is null).Select(r => Convert.ToInt32(r["Id"])).Order());
    }

    [DockerFact]
    public async Task Expand_NestedShape_AliasesTargetColumns()
    {
        var query = new Query(_fixture.QualifiedProductsTable)
            .Select($"{_fixture.QualifiedProductsTable}.Id", $"{_fixture.QualifiedProductsTable}.Name");
        query = OdataExpandJoinBuilder.Apply(query, _fixture.QualifiedProductsTable, new[] { CategorySpec() });
        var compiled = _fixture.Provider.GetCompiler().Compile(query);

        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        var rows = (await connection.QueryAsync(compiled.Sql, new DynamicParameters(compiled.NamedBindings))).ToList();

        var navMap = new Dictionary<string, string> { ["CategoryName"] = "Name" };
        var nested = OdataExpandResponseShaper.Nest(rows, new[] { ("Category", (IReadOnlyDictionary<string, string>)navMap) });

        // Anvil (Id 1) maps to category 10 (Tools)
        var anvil = nested.Single(r => Convert.ToInt32(r["Id"]) == 1);
        var category = Assert.IsType<Dictionary<string, object>>(anvil["Category"]);
        Assert.Equal("Tools", (string)category["Name"]);
        Assert.False(anvil.ContainsKey("Category.CategoryName"));
    }

    [DockerFact]
    public async Task ProcedureParameters_AreDiscovered()
    {
        Assert.SkipUnless(_fixture.Provider.SupportsProcedures, "provider has no stored procedures");
        await using var connection = _fixture.Provider.CreateConnection(_fixture.ConnectionString);
        await connection.OpenAsync();

        var parameters = await _fixture.Provider.GetProcedureParametersAsync(
            connection, _fixture.ProcedureSchema, _fixture.ProcedureName, CancellationToken.None);

        var parameter = Assert.Single(parameters);
        Assert.Equal("System.Decimal", parameter.ClrType);
    }
}
