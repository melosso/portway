using Microsoft.AspNetCore.Mvc;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using Serilog;

namespace PortwayApi.Api;

public sealed partial class EndpointController
{
    /// <summary>
    /// Resolves an endpoint via the central resolver; returns an error result when not found
    /// </summary>
    private bool TryResolveEndpoint(
        EndpointType type,
        string endpointName,
        string? namespaceName,
        [NotNullWhen(true)] out EndpointDefinition? endpoint,
        [NotNullWhen(false)] out IActionResult? error,
        string? notFoundMessage = null)
    {
        endpoint = null;
        if (!_endpointResolver.TryResolve(type, namespaceName, endpointName, out var found))
        {
            Log.Warning("Endpoint not found: {EndpointName}", endpointName);
            error = PortwayResults.NotFound(notFoundMessage ?? $"Endpoint '{endpointName}' not found");
            return false;
        }

        // Resolved but switched off: report the outage instead of serving
        if (!found.Enabled)
        {
            Log.Debug("Endpoint disabled: {EndpointName}", endpointName);
            error = DisabledEndpoint.Result(this);
            return false;
        }

        endpoint = found;
        error = null;
        return true;
    }

    /// <summary>
    /// Central boundary for unexpected handler errors: logs and returns a masked response
    /// </summary>
    private IActionResult HandleUnexpectedError(
        Exception ex,
        string operation,
        string endpointName,
        string? responseDetail = null)
    {
        Log.Error(ex, "Error processing {Operation} for {Endpoint}", operation, endpointName);
        return PortwayResults.ServerError(HttpContext, responseDetail ?? "An error occurred while processing your request");
    }

    /// <summary>
    /// Central boundary returning masked ProblemDetails for unexpected dispatch errors
    /// </summary>
    private IActionResult HandleUnexpectedProblem(Exception ex, string operation)
    {
        Log.Error(ex, "Error processing {Operation} request for {Path}", operation, Request.Path);
        return PortwayResults.ServerError(HttpContext, "Error processing. Please check the logs for more details.");
    }

    private const string KeyForms = @"guid'(?<key>[\w\-]+)'|'(?<key>[^']+)'|(?<key>[0-9a-fA-F\-]{36})|(?<key>\d+)";

    [GeneratedRegex(@"^[\w\-]+\((?:" + KeyForms + @")\)$")]
    private static partial Regex KeyedName();

    [GeneratedRegex(@"^\((?:" + KeyForms + @")\)$|^guid'(?<key>[\w\-]+)'$|^'(?<key>[^']+)'$|^(?<key>\d+)$")]
    private static partial Regex KeySegment();

    /// <summary>
    /// Key in a segment such as Items(123), Items('ABC') or Items(guid'...')
    /// </summary>
    internal static string? ReadKeyedName(string segment) =>
        KeyedName().Match(segment) is { Success: true } match ? match.Groups["key"].Value : null;

    /// <summary>
    /// Key in the segment after an endpoint name, with or without parentheses
    /// </summary>
    internal static string? ReadKeySegment(string segment) =>
        KeySegment().Match(segment) is { Success: true } match ? match.Groups["key"].Value
        : Guid.TryParse(segment, out _) ? segment
        : null;

    private sealed record ResolvedIdentity(string Path, (EndpointType Type, string Namespace, string Name, int NameIndex)? Value);

    /// <summary>
    /// Resolves once per request so the scope check and dispatch use the same answer during a concurrent reload
    /// </summary>
    internal static (EndpointType Type, string Namespace, string Name, int NameIndex)? ResolveEndpointIdentity(HttpContext context, string[] segments)
    {
        var path = string.Join('/', segments);
        if (context.Items[typeof(ResolvedIdentity)] is ResolvedIdentity cached && cached.Path == path)
            return cached.Value;

        var value = ResolveEndpointIdentity(segments);
        context.Items[typeof(ResolvedIdentity)] = new ResolvedIdentity(path, value);
        return value;
    }

    /// <summary>
    /// Longest match first, so Sales/EMEA/Orders wins over Sales/EMEA. Checked against every endpoint type. Token scope checks resolve the same URL through this, so they cannot disagree with dispatch about which endpoint it names
    /// </summary>
    /// <remarks>
    /// A leading v{n} segment selects a versioned endpoint. The returned name includes the @v{n} suffix; the namespace can be empty.
    /// </remarks>
    internal static (EndpointType Type, string Namespace, string Name, int NameIndex)? ResolveEndpointIdentity(string[] segments)
    {
        if (segments.Length > 1 && EndpointVersion.TryParse(segments[0], out var version)
            && ResolveRoute(segments, 1, EndpointVersion.Suffix(version)) is { } versioned)
        {
            return versioned;
        }

        return ResolveRoute(segments, 0, "");
    }

    private static (EndpointType Type, string Namespace, string Name, int NameIndex)? ResolveRoute(string[] segments, int start, string suffix) =>
        segments[start].Equals("composite", StringComparison.OrdinalIgnoreCase)
        && ResolveFrom(segments, start + 1, suffix) is { } composite && composite.Type == EndpointType.Composite
            ? composite
            : ResolveFrom(segments, start, suffix);

    private sealed record ResolvedFile(string Path, (string? Namespace, string Name, string[] Remaining) Value);

    internal static (string? Namespace, string Name, string[] Remaining) ResolveFileEndpoint(HttpContext context, string[] segments, string suffix)
    {
        var path = string.Join('/', segments) + suffix;
        if (context.Items[typeof(ResolvedFile)] is ResolvedFile cached && cached.Path == path)
            return cached.Value;

        var value = ResolveFileEndpoint(segments, suffix);
        context.Items[typeof(ResolvedFile)] = new ResolvedFile(path, value);
        return value;
    }

    internal static (string? Namespace, string Name, string[] Remaining) ResolveFileEndpoint(string[] segments, string suffix)
    {
        var endpoints = EndpointHandler.GetFileEndpoints();
        for (var nameIndex = segments.Length - 1; nameIndex > 0; nameIndex--)
        {
            var namespaceName = string.Join('/', segments[..nameIndex]);
            var name = segments[nameIndex] + suffix;
            if (endpoints.ContainsKey($"{namespaceName}/{name}"))
                return (namespaceName, name, segments[(nameIndex + 1)..]);
        }
        return (null, segments[0] + suffix, segments[1..]);
    }

    private static (EndpointType Type, string Namespace, string Name, int NameIndex)? ResolveFrom(string[] segments, int start, string suffix)
    {
        for (int nameIndex = segments.Length - 1; nameIndex >= Math.Max(start, 1); nameIndex--)
        {
            var potentialNamespace = string.Join('/', segments[start..nameIndex]);

            // Remove any OData-style key appended to the endpoint name (e.g. "Cancellations(123)" or "Cancellations(guid'...')")
            var potentialEndpoint = Regex.Replace(segments[nameIndex], @"\([^\)]*\)$", "") + suffix;
            var key = potentialNamespace.Length > 0 ? $"{potentialNamespace}/{potentialEndpoint}" : potentialEndpoint;

            if (TryDetermineEndpointType(key, out var endpointType))
                return (endpointType, potentialNamespace, potentialEndpoint, nameIndex);
        }

        return null;
    }

    // read after environment checks
    private bool _malformedSqlKey;

    /// <summary>
    /// Parses the catchall segment to determine endpoint type and name with namespace support
    /// </summary>
    private (EndpointType Type, string? Namespace, string Name, string? Id, string RemainingPath) ParseEndpoint(string catchall)
    {
        var segments = catchall.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return (EndpointType.Standard, null, string.Empty, null, string.Empty);

        Log.Debug("Parsing endpoint: Segments=[{Segments}]", string.Join(", ", segments));

        if (ResolveEndpointIdentity(HttpContext, segments) is { } resolved)
        {
            var (endpointType, potentialNamespace, potentialEndpoint, nameIndex) = resolved;
            var potentialEndpointRaw = segments[nameIndex];
            string? id = null;
            string remainingPath = "";

            // If the endpoint part itself included the id (e.g. Cancellations(123) ) extract it
            if (Regex.IsMatch(potentialEndpointRaw, @"\([^\)]*\)$"))
            {
                id = ReadKeyedName(potentialEndpointRaw);
                _malformedSqlKey = id is null && endpointType == EndpointType.SQL;
            }

            // The segment after the endpoint may contain an ID or the remaining path
            if (segments.Length > nameIndex + 1)
            {
                var thirdSegment = segments[nameIndex + 1];

                // Extract ID if it matches expected patterns (only if we didn't already get id)
                if (id == null)
                {
                    id = ReadKeySegment(thirdSegment);

                    // Set remaining path if there are segments after the ID
                    if (id != null && segments.Length > nameIndex + 2)
                    {
                        remainingPath = string.Join('/', segments.Skip(nameIndex + 2));
                    }
                    else if (id == null)
                    {
                        // segment after the endpoint is not an ID -> treat as remaining path
                        remainingPath = string.Join('/', segments.Skip(nameIndex + 1));
                    }
                }
                else
                {
                    // we already have the id from the endpoint segment, so everything after is remaining path
                    if (segments.Length > nameIndex + 1)
                    {
                        remainingPath = string.Join('/', segments.Skip(nameIndex + 1));
                    }
                }
            }

            Log.Debug("Namespaced endpoint found: {Namespace}/{Name}, Type={Type}, ID={Id}",
                potentialNamespace, potentialEndpoint, endpointType, id);

            return (endpointType, potentialNamespace, potentialEndpoint, id, remainingPath);
        }

        // Fallback to traditional parsing (backward compatibility)
        string endpointName = segments[0];
        string? fallbackId = null;
        string fallbackRemainingPath = segments.Length > 1 ? string.Join('/', segments.Skip(1)) : string.Empty;

        Log.Debug("Fallback to traditional parsing: '{EndpointName}', RemainingPath='{RemainingPath}'",
            endpointName, fallbackRemainingPath);

        // Extract ID from endpoint name (legacy format)
        fallbackId = ReadKeyedName(endpointName);

        // Clean endpoint name if ID was extracted
        if (fallbackId != null)
        {
            endpointName = Regex.Replace(endpointName, @"\([^)]+\)$", "");
        }

        // Determine endpoint type using pattern matching
        var fallbackEndpointType = DetermineEndpointType(endpointName);

        Log.Debug("Final parsed endpoint: Type={Type}, Name={Name}, ID={Id}",
            fallbackEndpointType, endpointName, fallbackId);

        return (fallbackEndpointType, null, endpointName, fallbackId, fallbackRemainingPath);
    }

    /// <summary>
    /// Resolves existence and endpoint type in one pass; probe order decides ties, so this method is the sole owner of that order
    /// </summary>
    private static bool TryDetermineEndpointType(string key, out EndpointType type) =>
        EndpointHandler.TryFindByName(key, out type);

    /// <summary>
    /// Determines endpoint type for a given key (supports both namespaced and non-namespaced)
    /// </summary>
    private static EndpointType DetermineEndpointType(string key)
    {
        TryDetermineEndpointType(key, out var type);
        return type;
    }

    /// <summary>
    /// Resolves tenant values for the endpoint; refusal is set when the request is rejected
    /// </summary>
    private TenantResolution ResolveTenants(EndpointDefinition endpoint, out IActionResult? refusal)
    {
        if (endpoint.HasTenancy)
            HttpContext.Items[Middleware.AuthenticatedCachingMiddleware.VaryHeadersItem] = endpoint.Tenancy!.Keys;
        var resolution = TenantResolver.Resolve(HttpContext.Features.Get<PortwayApi.Auth.AuthToken>(), endpoint, Request.Headers);
        refusal = resolution.Succeeded
            ? null
            : resolution.Status == StatusCodes.Status403Forbidden
                ? PortwayResults.Forbidden(resolution.Error!)
                : PortwayResults.BadRequest(resolution.Error!);
        return resolution;
    }
}
