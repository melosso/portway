namespace PortwayApi.Services;

using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Services.Database;
using Serilog;

/// <summary>
/// Direct table writes for WriteMode: Table endpoints, guarded by allowlist + primary key predicates
/// </summary>
public sealed partial class SqlRequestHandler
{
    private enum TableWriteKind { Insert, Update, Delete }

    /// <summary>
    /// Fail-closed gate shared by all verbs, returns an error result when the config is unsafe
    /// </summary>
    private static IActionResult? GuardTableWriteConfig(EndpointDefinition endpoint, string endpointName)
    {
        var configError = SqlTableWriteBuilder.ValidateConfig(endpoint);
        if (configError == null) return null;

        // Configuration problem, not a caller problem; log loudly and refuse
        Log.Error("Table write rejected for {Endpoint}: {Error}", endpointName, configError);
        return PortwayResults.BadRequest("This endpoint's write configuration is invalid; see server logs");
    }

    private async Task<IActionResult> ExecuteTableWriteAsync(
        DbConnection connection,
        string connectionString,
        string env,
        EndpointDefinition endpoint,
        string endpointName,
        TableWriteKind kind,
        JsonElement? data,
        string? routeId,
        IReadOnlyList<TenantPredicate> tenants)
    {
        var provider = _providerFactory.GetProvider(connectionString);
        var schema = SqlSchemaResolver.Resolve(endpoint.DatabaseSchema, provider, connection.Database);
        var table = schema.Length > 0 ? $"{schema}.{endpoint.DatabaseObjectName}" : endpoint.DatabaseObjectName!;
        var pkColumn = SqlTableWriteBuilder.ResolvePrimaryKeyColumn(endpoint);

        // Payload maps through the allowlist only; unknown fields reject the whole request
        var columns = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (data is { } json)
        {
            var payload = new Dictionary<string, object?>();
            foreach (var property in json.EnumerateObject())
                payload[property.Name] = GetParameterValue(property.Value);

            if (!SqlTableWriteBuilder.TryResolveColumns(endpoint, payload, out columns, out var columnError))
                return PortwayResults.BadRequest(columnError!);
        }

        // tenant columns come from the resolved tenant never from the payload
        foreach (var tenant in tenants)
        {
            columns.Remove(tenant.Column);
            if (kind == TableWriteKind.Insert)
                columns[tenant.Column] = TenantSql.Literal(tenant.Value);
        }

        var metadata = _metadataService?.GetObjectMetadata(endpointName);
        ColumnMetadata? Column(string name) => metadata?.FirstOrDefault(c => c.DatabaseColumnName.Equals(name, StringComparison.OrdinalIgnoreCase) || c.ColumnName.Equals(name, StringComparison.OrdinalIgnoreCase));
        foreach (var (name, value) in columns.ToList())
        {
            if (!SqlValueCoercion.TryCoerce(Column(name), value, provider.ProviderType, out var typed))
                return PortwayResults.BadRequest(InvalidColumnValueMessage);
            columns[name] = typed;
        }

        // Primary key value comes from the route (DELETE) or the payload (PUT/PATCH)
        object? pkValue = routeId;
        if (pkValue == null && columns.TryGetValue(pkColumn, out var fromPayload))
            pkValue = fromPayload;
        else if (!SqlValueCoercion.TryCoerce(Column(pkColumn), pkValue, provider.ProviderType, out pkValue))
            return PortwayResults.BadRequest(InvalidRecordIdMessage);

        async Task<object?> ReadRowAsync(object key)
        {
            var select = SqlTableWriteBuilder.BuildSelectByKey(provider, table, endpoint.DatabaseToAlias.Keys, pkColumn, key, tenants);
            var rows = ColumnMappingHelper.TransformQueryResultsToAliases(await connection.QueryAsync(select.Sql, select.Parameters), endpoint.DatabaseToAlias).Cast<object>().ToList();
            if (endpoint.ResponseTransforms is { HasRules: true } transforms)
                rows = HttpResponseTransformHelper.ApplyToRows(rows, transforms);
            return rows.FirstOrDefault();
        }

        switch (kind)
        {
            case TableWriteKind.Insert:
                {
                    var insert = SqlTableWriteBuilder.BuildInsert(provider, table, columns);
                    await connection.ExecuteAsync(insert.Sql, insert.Parameters);

                    // Return the created row when the payload named its own key
                    object? created = null;
                    if (pkValue != null)
                    {
                        created = await ReadRowAsync(pkValue);
                    }
                    Log.Debug("Table INSERT on {Endpoint} succeeded", endpointName);
                    return PortwayResults.Create($"/api/{env}/{EndpointVersion.RoutePath(endpointName)}", "Record created successfully", created);
                }

            case TableWriteKind.Update:
                {
                    if (pkValue == null)
                        return PortwayResults.BadRequest($"Updates require the '{endpoint.DatabaseToAlias.GetValueOrDefault(endpoint.PrimaryKey!, endpoint.PrimaryKey!)}' column");

                    columns.Remove(pkColumn);
                    if (columns.Count == 0)
                        return PortwayResults.BadRequest("Request contains no updatable columns");

                    var update = SqlTableWriteBuilder.BuildUpdate(provider, table, pkColumn, pkValue, columns, tenants);
                    var affected = await connection.ExecuteAsync(update.Sql, update.Parameters);
                    if (affected == 0)
                        return PortwayResults.NotFound("Record not found");

                    var updated = await ReadRowAsync(pkValue);
                    Log.Debug("Table UPDATE on {Endpoint} affected {Rows} row(s)", endpointName, affected);
                    return PortwayResults.Mutation("Record updated successfully", updated);
                }

            case TableWriteKind.Delete:
                {
                    if (pkValue == null)
                        return PortwayResults.BadRequest("ID parameter is required for delete operations");

                    var delete = SqlTableWriteBuilder.BuildDelete(provider, table, pkColumn, pkValue, tenants);
                    var affected = await connection.ExecuteAsync(delete.Sql, delete.Parameters);
                    if (affected == 0)
                        return PortwayResults.NotFound("Record not found");

                    Log.Debug("Table DELETE on {Endpoint} affected {Rows} row(s)", endpointName, affected);
                    return PortwayResults.Mutation("Record deleted successfully", new { affected });
                }

            default:
                return PortwayResults.BadRequest("Unsupported table write operation");
        }
    }
}
