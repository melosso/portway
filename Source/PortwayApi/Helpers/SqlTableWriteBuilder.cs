namespace PortwayApi.Helpers;

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using PortwayApi.Classes;
using PortwayApi.Services.Providers;
using SqlKata;

/// <summary>
/// One compiled statement with its bound parameters
/// </summary>
public sealed record TableWriteCommand(string Sql, Dictionary<string, object?> Parameters);

/// <summary>
/// Guarded INSERT, UPDATE and DELETE for table writes; bound values, primary key predicates only
/// </summary>
public static partial class SqlTableWriteBuilder
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SafeIdentifier();

    /// <summary>
    /// Returns null when the endpoint is safely configured for table writes, an error otherwise
    /// </summary>
    public static string? ValidateConfig(EndpointDefinition endpoint)
    {
        if (!endpoint.UsesTableWrites)
            return "Endpoint is not configured for table writes";
        if (!string.IsNullOrEmpty(endpoint.Procedure))
            return "WriteMode Table and Procedure are mutually exclusive";
        if (!string.Equals(endpoint.DatabaseObjectType, "Table", StringComparison.OrdinalIgnoreCase))
            return "Table writes require DatabaseObjectType Table";
        if (endpoint.AllowedColumns is not { Count: > 0 })
            return "Table writes require an AllowedColumns allowlist";
        if (string.IsNullOrWhiteSpace(endpoint.PrimaryKey))
            return "Table writes require a PrimaryKey column";
        if (string.IsNullOrWhiteSpace(endpoint.DatabaseObjectName) || !SafeIdentifier().IsMatch(endpoint.DatabaseObjectName))
            return "Table writes require a plain DatabaseObjectName identifier";
        if (endpoint.DatabaseSchema is { Length: > 0 } schema && !SafeIdentifier().IsMatch(schema))
            return "DatabaseSchema is not a plain identifier";
        if (!SafeIdentifier().IsMatch(ResolvePrimaryKeyColumn(endpoint)))
            return "PrimaryKey is not a plain identifier";

        foreach (var column in endpoint.AliasToDatabase.Values)
            if (!SafeIdentifier().IsMatch(column))
                return $"AllowedColumns contains an unsafe column name: {column}";

        return null;
    }

    /// <summary>
    /// Maps payload aliases to database columns, rejecting anything outside the allowlist
    /// </summary>
    public static bool TryResolveColumns(
        EndpointDefinition endpoint,
        IReadOnlyDictionary<string, object?> payload,
        out Dictionary<string, object?> columns,
        out string? error)
    {
        columns = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var aliasToDb = endpoint.AliasToDatabase;

        foreach (var (alias, value) in payload)
        {
            // Fail closed: unknown fields are rejected, never silently dropped
            if (!aliasToDb.TryGetValue(alias, out var dbColumn))
            {
                error = $"Column '{alias}' is not allowed on this endpoint";
                return false;
            }
            columns[dbColumn] = value;
        }

        if (columns.Count == 0)
        {
            error = "Request contains no writable columns";
            return false;
        }

        error = null;
        return true;
    }

    public static string ResolvePrimaryKeyColumn(EndpointDefinition endpoint)
        => endpoint.AliasToDatabase.TryGetValue(endpoint.PrimaryKey ?? "", out var db) ? db : endpoint.PrimaryKey ?? "";

    public static TableWriteCommand BuildInsert(ISqlProvider provider, string table, Dictionary<string, object?> columns)
        => Compile(provider, new Query(table).AsInsert(GuidsAsLiterals(columns)));

    /// <summary>
    /// Insert that returns the generated identity in the provider's own dialect
    /// </summary>
    public static TableWriteCommand BuildInsertReturningId(ISqlProvider provider, string table, Dictionary<string, object?> columns)
        => Compile(provider, new Query(table).AsInsert(GuidsAsLiterals(columns), returnId: true));

    public static TableWriteCommand BuildUpdate(ISqlProvider provider, string table, string pkColumn, object pkValue, Dictionary<string, object?> columns, IReadOnlyList<TenantPredicate>? tenants = null)
        => Compile(provider, Confine(KeyQuery(provider, table, pkColumn, pkValue), tenants).AsUpdate(GuidsAsLiterals(columns)));

    public static TableWriteCommand BuildDelete(ISqlProvider provider, string table, string pkColumn, object pkValue, IReadOnlyList<TenantPredicate>? tenants = null)
        => Compile(provider, Confine(KeyQuery(provider, table, pkColumn, pkValue), tenants).AsDelete());

    public static TableWriteCommand BuildLatest(ISqlProvider provider, string table, string[] columns, string orderBy, int limit) =>
        Compile(provider, new Query(table).Select(columns).OrderByDesc(orderBy).Limit(limit));

    public static TableWriteCommand BuildSelectByKey(ISqlProvider provider, string table, IEnumerable<string> columns, string pkColumn, object pkValue, IReadOnlyList<TenantPredicate>? tenants = null)
        => Compile(provider, Confine(KeyQuery(provider, table, pkColumn, pkValue), tenants).Select(columns.ToArray()));

    public static TableWriteCommand BuildSelectWhere(ISqlProvider provider, string table, string column, IReadOnlyDictionary<string, object> equals) =>
        Compile(provider, equals.Aggregate(new Query(table).Select(column), (query, condition) => query.Where(condition.Key, condition.Value)));

    private static Query KeyQuery(ISqlProvider provider, string table, string pkColumn, object pkValue)
    {
        var isWholeNumber = pkValue is string digits && long.TryParse(digits, System.Globalization.NumberStyles.None, null, out _);
        var query = new Query(table).Where(pkColumn, isWholeNumber ? TenantSql.Literal((string)pkValue) : GuidAsLiteral(pkValue));

        return provider.CoercesTextKeys && !isWholeNumber && pkValue is string text
            ? TenantSql.WhereExactText(query, pkColumn, text)
            : query;
    }

    // literal coerces to column type
    [return: NotNullIfNotNull(nameof(value))]
    private static object? GuidAsLiteral(object? value) =>
        value is string text && Guid.TryParseExact(text, "D", out _) ? TenantSql.Literal(text) : value;

    private static Dictionary<string, object?> GuidsAsLiterals(Dictionary<string, object?> columns) =>
        columns.ToDictionary(column => column.Key, column => GuidAsLiteral(column.Value), columns.Comparer);

    private static Query Confine(Query query, IReadOnlyList<TenantPredicate>? tenants)
    {
        foreach (var tenant in tenants ?? [])
            query.Where(tenant.Column, TenantSql.Literal(tenant.Value));
        return query;
    }

    private static TableWriteCommand Compile(ISqlProvider provider, Query query)
    {
        var compiled = provider.GetCompiler().Compile(query);
        return new TableWriteCommand(
            compiled.Sql,
            new Dictionary<string, object?>(compiled.NamedBindings));
    }
}
