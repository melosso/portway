using PortwayApi.Services;
using PortwayApi.Services.Providers;
using PortwayApi.Interfaces;
using SqlKata;
using SqlKata.Compilers;
using Serilog;
using PortwayApi.Helpers;

namespace PortwayApi.Classes;

/// <summary>
/// Implements IODataToSqlConverter, routing OData queries to the correct SQL dialect based on the connection string provider type
/// </summary>
public sealed class ODataToSqlConverter : IODataToSqlConverter
{
    private readonly IReadOnlyDictionary<SqlProviderType, Compiler> _compilers;
    private readonly IReadOnlyDictionary<SqlProviderType, ISqlProvider> _providers;
    private readonly IReadOnlyDictionary<SqlProviderType, DynamicODataToSQL.ODataToSqlConverter> _converters;

    private readonly SqlMetadataService? _metadata;

    public ODataToSqlConverter(IEnumerable<ISqlProvider> providers, SqlMetadataService? metadata = null)
    {
        _metadata = metadata;
        _providers = providers.ToDictionary(p => p.ProviderType);
        _compilers = _providers.ToDictionary(p => p.Key, p => p.Value.GetCompiler());
        _converters = _compilers.ToDictionary(p => p.Key, p => new DynamicODataToSQL.ODataToSqlConverter(new DynamicODataToSQL.EdmModelBuilder(), p.Value));
    }

    public (string SqlQuery, Dictionary<string, object> Parameters) ConvertToSQL(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType)
        => Convert(entityName, odataParams, providerType, count: false, relationships: null, tenants: []);

    public (string SqlQuery, Dictionary<string, object> Parameters) ConvertToSQL(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType,
        IReadOnlyList<EndpointRelationship>? relationships)
        => Convert(entityName, odataParams, providerType, count: false, relationships, tenants: []);

    public (string SqlQuery, Dictionary<string, object> Parameters) ConvertToSQL(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType,
        IReadOnlyList<EndpointRelationship>? relationships,
        IReadOnlyList<TenantPredicate> tenants)
        => Convert(entityName, odataParams, providerType, count: false, relationships, tenants);

    public (string SqlQuery, Dictionary<string, object> Parameters) ConvertToCountSQL(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType,
        IReadOnlyList<TenantPredicate> tenants)
        => Convert(entityName, CountParams(odataParams), providerType, count: true, relationships: null, tenants);

    public (string SqlQuery, Dictionary<string, object> Parameters) ConvertToCountSQL(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType)
        => Convert(entityName, CountParams(odataParams), providerType, count: true, relationships: null, tenants: []);

    // count queries use only the filter
    private static Dictionary<string, string> CountParams(Dictionary<string, string> odataParams)
    {
        var countParams = new Dictionary<string, string>();
        if (odataParams.TryGetValue("filter", out var filter) && !string.IsNullOrWhiteSpace(filter))
            countParams["filter"] = filter;
        return countParams;
    }

    private (string SqlQuery, Dictionary<string, object> Parameters) Convert(
        string entityName,
        Dictionary<string, string> odataParams,
        SqlProviderType providerType,
        bool count,
        IReadOnlyList<EndpointRelationship>? relationships,
        IReadOnlyList<TenantPredicate> tenants)
    {
        Log.Debug("Converting OData to SQL for entity: {EntityName} (provider: {Provider})", entityName, providerType);

        var sqlEndpoints = EndpointHandler.GetSqlEndpoints();
        string schema = "dbo";
        string tableName = entityName;

        if (sqlEndpoints.TryGetValue(entityName, out var endpoint))
        {
            schema = endpoint.DatabaseSchema ?? "dbo";
            tableName = endpoint.DatabaseObjectName ?? entityName;
            Log.Debug("Found endpoint definition: Schema={Schema}, Table={Table}", schema, tableName);
        }
        else
        {
            string CleanName(string name) => name.Replace("[", "").Replace("]", "");

            if (entityName.Contains("."))
            {
                var parts = entityName.Split('.');
                schema = CleanName(parts[0]);
                tableName = CleanName(parts[1]);
            }
            else
            {
                tableName = CleanName(entityName);
            }

            Log.Debug("No endpoint definition found, using parsed values: Schema={Schema}, Table={Table}", schema, tableName);
        }

        // Fail closed: wrong-dialect SQL for a known connection is a correctness trap
        if (!_compilers.TryGetValue(providerType, out var compiler) ||
            !_providers.TryGetValue(providerType, out var provider))
            throw new InvalidOperationException($"No SQL compiler registered for provider '{providerType}'. Check the provider registration in AddPortwaySqlServices.");

        // Empty resolved schema means unqualified (SQLite, or MySQL scoping by connection database)
        var resolvedSchema = SqlSchemaResolver.Resolve(schema, provider);
        string fullTableName = resolvedSchema.Length > 0 ? $"{resolvedSchema}.{tableName}" : tableName;

        var dynamicConverter = _converters[providerType];

        // $expand joins are added after binding so typed FK filters still parse
        bool expandRequested = odataParams.TryGetValue("expand", out var expandValue) && !string.IsNullOrWhiteSpace(expandValue);
        List<RelationalExpandSpec>? expandSpecs = expandRequested && relationships is { Count: > 0 } && !count
            ? BuildExpandSpecs(expandValue!, relationships, provider, sqlEndpoints)
            : null;

        // The fork never sees "expand"; navigation joins are added by hand below
        var forkParams = odataParams;
        if (odataParams.ContainsKey("expand"))
        {
            forkParams = new Dictionary<string, string>(odataParams);
            forkParams.Remove("expand");
        }

        if (forkParams.TryGetValue("select", out var select) && !string.IsNullOrWhiteSpace(select))
            Log.Debug("Applied $select: {Columns}", select);
        if (forkParams.TryGetValue("filter", out var filter) && !string.IsNullOrWhiteSpace(filter))
            Log.Debug("Applied $filter: {Filter}", filter);
        if (forkParams.TryGetValue("orderby", out var orderby) && !string.IsNullOrWhiteSpace(orderby))
            Log.Debug("Applied $orderby: {OrderBy}", orderby);

        var kata = dynamicConverter.ConvertToSQLKataQuery(fullTableName, forkParams, count, true);
        ODataLikeGuard.Check(filter);
        // sqlite stores dates in text columns
        if (providerType != SqlProviderType.Sqlite && TextColumns(sqlEndpoints, schema, tableName, fullTableName) is { Count: > 0 } textColumns)
            RestoreText(kata, dynamicConverter.ConvertToSQLKataQuery(fullTableName, forkParams, count, false), textColumns);
        kata = TenantSql.Apply(kata, fullTableName, tenants);
        if (expandSpecs is { Count: > 0 })
            kata = OdataExpandJoinBuilder.Apply(kata, fullTableName, expandSpecs);
        var compiled = compiler.Compile(kata);
        var sqlQuery = compiled.Sql;
        var parameters = new Dictionary<string, object>(compiled.NamedBindings);

        Log.Debug("Successfully converted OData to SQL");
        Log.Debug("SQL Query: {SqlQuery}", sqlQuery);

        if (parameters.Any())
            Log.Debug("Parameters: {Parameters}", string.Join(", ", parameters.Select(p => $"{p.Key}={p.Value}")));

        return (sqlQuery, parameters);
    }

    private HashSet<string> TextColumns(IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints, string schema, string tableName, string fullTableName) =>
        sqlEndpoints
            .Where(e => string.Equals(e.Value.DatabaseObjectName, tableName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Value.DatabaseSchema ?? "dbo", schema, StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => _metadata?.GetObjectMetadata(e.Key) ?? [])
            .Where(column => column.ClrType == "System.String")
            .Select(column => $"{fullTableName}.{column.DatabaseColumnName}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // both queries come from the same filter, their where clauses match by position
    private static void RestoreText(Query query, Query unparsed, HashSet<string> textColumns)
    {
        foreach (var (clause, source) in query.GetComponents("where").Zip(unparsed.GetComponents("where")))
        {
            switch (clause, source)
            {
                case (NestedCondition<Query> nested, NestedCondition<Query> nestedSource):
                    RestoreText(nested.Query, nestedSource.Query, textColumns);
                    break;
                case (BasicCondition { Value: DateTime } condition, BasicCondition text) when textColumns.Contains(condition.Column):
                    condition.Value = text.Value;
                    break;
                case (InCondition<object> list, InCondition<object> text) when textColumns.Contains(list.Column):
                    list.Values = text.Values;
                    break;
            }
        }
    }

    /// <summary>
    /// Resolves the requested navigation names to EDM emission specs using the target endpoints' own schema/table/columns
    /// </summary>
    private static List<RelationalExpandSpec> BuildExpandSpecs(
        string expandValue,
        IReadOnlyList<EndpointRelationship> relationships,
        ISqlProvider provider,
        IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints)
    {
        var specs = new List<RelationalExpandSpec>();

        // Bare navigation names only; nested options are rejected upstream on the read path
        var requested = expandValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var navRaw in requested)
        {
            var nav = navRaw.Contains('(') ? navRaw[..navRaw.IndexOf('(')].Trim() : navRaw;

            var rel = relationships.FirstOrDefault(r => string.Equals(r.Name, nav, StringComparison.OrdinalIgnoreCase));
            if (rel == null)
                throw new InvalidOperationException($"Unknown navigation '{nav}' for $expand");

            if (ResolveRelationshipTarget(rel.Target, sqlEndpoints) is not { } target)
                throw new InvalidOperationException($"Relationship '{rel.Name}' targets unregistered endpoint '{rel.Target}'");

            var targetSchema = SqlSchemaResolver.Resolve(target.DatabaseSchema ?? "dbo", provider);
            var targetTable = targetSchema.Length > 0
                ? $"{targetSchema}.{target.DatabaseObjectName}"
                : target.DatabaseObjectName ?? rel.Target;

            var targetColumns = target.DatabaseToAlias.Keys.ToList();

            specs.Add(new RelationalExpandSpec(rel.Name, targetTable, rel.LocalColumn, rel.TargetColumn, targetColumns));
        }

        return specs;
    }

    /// <summary>
    /// Exact key, else unique namespaced suffix
    /// </summary>
    public static EndpointDefinition? ResolveRelationshipTarget(string target, IReadOnlyDictionary<string, EndpointDefinition> sqlEndpoints)
    {
        if (sqlEndpoints.TryGetValue(target, out var endpoint))
            return endpoint;

        var matches = sqlEndpoints.Where(kv => kv.Key.EndsWith($"/{target}", StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count == 1 ? matches[0].Value : null;
    }
}
