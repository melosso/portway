using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Services;

namespace PortwayApi.Api;

public sealed partial class EndpointController
{
    private async Task<IActionResult> HandleSqlGetRequest(
        string env,
        string endpointName,
        string? id,
        string? remainingPath,
        ODataReadOptions options,
        IReadOnlyList<string> optionNames,
        string httpMethod = "GET")
    {
        if (!TryResolveEndpoint(EndpointType.SQL, endpointName, null, out var endpoint, out var resolveError))
        {
            return resolveError;
        }

        var supported = SqlTableValuedFunctionHelper.IsTableValuedFunction(endpoint) ? ODataReadOptions.SqlFunctionOptions : ODataReadOptions.SqlOptions;
        if (options.Refusal(optionNames, supported) is { } refusedOption)
            return PortwayResults.BadRequest(refusedOption);

        var unreadablePath = id is null && !string.IsNullOrEmpty(remainingPath) && !SqlTableValuedFunctionHelper.IsTableValuedFunction(endpoint);
        if (_malformedSqlKey || unreadablePath)
        {
            return PortwayResults.BadRequest(SqlRequestHandler.InvalidRecordIdMessage);
        }

        var tenants = ResolveTenants(endpoint, out var refusal);
        if (refusal is not null)
            return refusal;

        return await _sqlRequestHandler.HandleSqlGetRequest(HttpContext, endpoint, env, endpointName, id, remainingPath, options, httpMethod, tenants.Values);
    }

    private async Task<IActionResult> HandleSqlPostRequest(
        string env,
        string endpointName,
        JsonElement data)
    {
        if (!TryResolveEndpoint(EndpointType.SQL, endpointName, null, out var endpoint, out var resolveError))
        {
            return resolveError;
        }

        var tenants = ResolveTenants(endpoint, out var refusal);
        if (refusal is not null)
            return refusal;

        return await _sqlRequestHandler.HandleSqlPostRequest(HttpContext, endpoint, env, endpointName, data, tenants.Values);
    }

    private async Task<IActionResult> HandleSqlPutRequest(
        string env,
        string endpointName,
        JsonElement data)
    {
        if (!TryResolveEndpoint(EndpointType.SQL, endpointName, null, out var endpoint, out var resolveError))
        {
            return resolveError;
        }

        var tenants = ResolveTenants(endpoint, out var refusal);
        if (refusal is not null)
            return refusal;

        return await _sqlRequestHandler.HandleSqlPutRequest(HttpContext, endpoint, env, endpointName, data, tenants.Values);
    }

    private async Task<IActionResult> HandleSqlPatchRequest(
        string env,
        string endpointName,
        JsonDocument requestBody,
        string method = "PATCH")
    {
        if (!TryResolveEndpoint(EndpointType.SQL, endpointName, null, out var endpoint, out var resolveError))
        {
            return resolveError;
        }

        var tenants = ResolveTenants(endpoint, out var refusal);
        if (refusal is not null)
            return refusal;

        return await _sqlRequestHandler.HandleSqlPatchRequest(HttpContext, endpoint, env, endpointName, requestBody, method, tenants.Values);
    }

    private async Task<IActionResult> HandleSqlDeleteRequest(
        string env,
        string endpointName,
        string id)
    {
        if (!TryResolveEndpoint(EndpointType.SQL, endpointName, null, out var endpoint, out var resolveError))
        {
            return resolveError;
        }

        var tenants = ResolveTenants(endpoint, out var refusal);
        if (refusal is not null)
            return refusal;

        return await _sqlRequestHandler.HandleSqlDeleteRequest(HttpContext, endpoint, env, endpointName, id, tenants.Values);
    }
}
