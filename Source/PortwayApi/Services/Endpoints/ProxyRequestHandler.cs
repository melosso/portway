namespace PortwayApi.Services;

using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using PortwayApi.Classes;
using PortwayApi.Helpers;
using PortwayApi.Interfaces;
using Serilog;

/// <summary>
/// Forwards proxy endpoint requests upstream with caching, retry and failover
/// </summary>
public sealed class ProxyRequestHandler
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UrlValidator _urlValidator;
    private readonly IEnvironmentSettingsProvider _environmentSettingsProvider;
    private readonly Services.Caching.CacheManager _cacheManager;

    public ProxyRequestHandler(
        IHttpClientFactory httpClientFactory,
        UrlValidator urlValidator,
        IEnvironmentSettingsProvider environmentSettingsProvider,
        Services.Caching.CacheManager cacheManager)
    {
        _httpClientFactory = httpClientFactory;
        _urlValidator = urlValidator;
        _environmentSettingsProvider = environmentSettingsProvider;
        _cacheManager = cacheManager;
    }

    private static readonly HashSet<string> _noReservedParams = new(StringComparer.OrdinalIgnoreCase);

    // Endpoint Urls are config-static, so the path/query split and reserved param names are computed once per Url
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Path, string Query, HashSet<string> Reserved)> _splitUrlCache = new();

    internal static string DropReservedParams(string query, IReadOnlySet<string> reserved, IReadOnlySet<string> credentials)
    {
        if (reserved.Count == 0 && credentials.Count == 0)
            return query;

        return string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries).Where(p =>
        {
            var name = System.Net.WebUtility.UrlDecode(p.Split('=', 2)[0]);
            return !reserved.Contains(name) && !credentials.Contains(name);
        }));
    }

    private static (string Path, string Query, HashSet<string> Reserved) SplitEndpointUrl(string url) =>
        _splitUrlCache.GetOrAdd(url, static u =>
        {
            var queryIndex = u.IndexOf('?');
            if (queryIndex < 0)
                return (u, string.Empty, _noReservedParams);

            var query = u[(queryIndex + 1)..];
            var reserved = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => System.Net.WebUtility.UrlDecode(p.Split('=', 2)[0]))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return (u[..queryIndex], query, reserved);
        });

    public async Task<IActionResult> HandleProxyRequest(
        HttpContext context,
        EndpointDefinition endpointDefinition,
        string env,
        string endpointName,
        string? id,
        string remainingPath,
        string method,
        IReadOnlyDictionary<string, string>? tenants = null)
    {
        Log.Debug("Handling proxy request: {Endpoint} {Method}", endpointName, method);
        tenants ??= FrozenDictionary<string, string>.Empty;
        if (endpointDefinition.HasTenancy && tenants.Count != endpointDefinition.Tenancy!.Count)
            return PortwayResults.Forbidden("This endpoint requires tenant access");

        try
        {
            // Translate HTTP method if configured
            var originalMethod = method;
            var incomingMethod = context.Request.Method ?? originalMethod;
            var translatedMethod = HttpMethodTranslator.TranslateMethod(incomingMethod, endpointDefinition.CustomProperties);
            originalMethod = incomingMethod;

            if (!incomingMethod.Equals(translatedMethod, StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug("Parsed HTTP method translation: {OriginalMethod} -> {TranslatedMethod} for endpoint {EndpointName}",
                    incomingMethod, translatedMethod, endpointName);
            }
            // Check if method is allowed (using original method for validation)
            if (!endpointDefinition.Methods.Contains(originalMethod))
            {
                Log.Warning("Method {Method} not allowed for endpoint {EndpointName}",
                    originalMethod, endpointName);
                return PortwayResults.MethodNotAllowed();
            }

            // Validate translated method
            if (!HttpMethodTranslator.IsValidHttpMethod(translatedMethod))
            {
                Log.Warning("Translated method {TranslatedMethod} is not valid for endpoint {EndpointName}",
                    translatedMethod, endpointName);
                return PortwayResults.ServerError(context, "Invalid translated HTTP method");
            }

            // Convert endpoint definition to tuple format for legacy compatibility
            var endpointConfig = endpointDefinition.ToProxyEndpointInfo();

            // Construct full URL
            var queryString = context.Request.QueryString.Value ?? string.Empty;
            var queryCredentials = (await CredentialNamesAsync(env)).Query;
            // Detach any query baked into the endpoint Url so ids and path segments append to the path; re-attached after construction
            var (fullUrl, baseQuery, reservedParams) = SplitEndpointUrl(endpointConfig.Url ?? string.Empty);

            // Special handling for DELETE method based on DeletePattern
            if (method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
            {
                var delEncodedId = Uri.EscapeDataString(id ?? string.Empty);
                fullUrl = ConstructDeleteUrl(fullUrl, delEncodedId, remainingPath, endpointName);
            }
            else
            {
                // Normalize base URL to avoid double slashes when appending
                fullUrl = fullUrl?.TrimEnd('/') ?? string.Empty;

                // Smart ID handling:
                if (!string.IsNullOrEmpty(id))
                {
                    // URL-encode id values (id is non-null here)
                    var encodedId = Uri.EscapeDataString(id!);

                    // If the base URL contains a {id} placeholder, replace it
                    if (fullUrl.Contains("{id}", StringComparison.OrdinalIgnoreCase))
                    {
                        fullUrl = fullUrl.Replace("{id}", encodedId, StringComparison.OrdinalIgnoreCase);
                        Log.Debug("Replaced {id} placeholder in URL: {Url} (ID: {Id})", UrlRedaction.Redact(fullUrl), id);
                    }
                    else if (Guid.TryParse(id, out _))
                    {
                        // Prefer OData GUID format if GUID detected and base looks OData-ish (heuristic)
                        fullUrl += $"(guid'{encodedId}')";
                        Log.Debug("Appended OData GUID to URL: {Url} (ID: {Id})", UrlRedaction.Redact(fullUrl), id);
                    }
                    else if (long.TryParse(id, out _))
                    {
                        // Numeric key as OData key
                        fullUrl += $"({encodedId})";
                        Log.Debug("Appended numeric key to URL: {Url} (ID: {Id})", UrlRedaction.Redact(fullUrl), id);
                    }
                    else
                    {
                        // Fallback: append as path segment
                        fullUrl += $"/{Uri.EscapeDataString(id!)}";
                        Log.Debug("Appended ID as path segment to URL: {Url} (ID: {Id})", UrlRedaction.Redact(fullUrl), id);
                    }
                }
                else if (!string.IsNullOrEmpty(remainingPath))
                {
                    // Normalize remainingPath and encode each segment to preserve slashes
                    var segments = remainingPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                                                .Select(s => Uri.EscapeDataString(s));
                    fullUrl += "/" + string.Join('/', segments);
                    Log.Debug("Added remaining path to URL: {Url} (Path: {RemainingPath})", UrlRedaction.Redact(fullUrl), remainingPath);
                }
                else
                {
                    Log.Debug("No ID or remaining path found for URL: {Url}", UrlRedaction.Redact(fullUrl));
                }
            }

            // Merge the endpoint Url query, a DELETE pattern may already have added one
            if (!string.IsNullOrEmpty(baseQuery))
            {
                fullUrl += fullUrl.Contains('?') ? "&" + baseQuery : "?" + baseQuery;
            }

            // Append query string safely (avoid double '?' and preserve existing query params)
            if (!string.IsNullOrEmpty(queryString))
            {
                // context.Request.QueryString.Value begins with '?' when non-empty
                var qs = queryString.StartsWith("?") ? queryString.Substring(1) : queryString;
                qs = qs.Replace("${", "%24{", StringComparison.Ordinal);

                // Drop client params that collide with baked ones; upstreams resolving duplicates last-wins would let clients override injected credentials
                qs = DropReservedParams(qs, reservedParams, queryCredentials);

                if (!string.IsNullOrEmpty(qs))
                    fullUrl += fullUrl.Contains('?') ? "&" + qs : "?" + qs;
            }

            Log.Debug("Final constructed URL: {Url}", UrlRedaction.Redact(fullUrl));

            // Store the target URL in the context items for logging
            context.Items["TargetUrl"] = UrlRedaction.Redact(fullUrl);

            // Validate URL safety
            if (!_urlValidator.IsUrlSafe(fullUrl))
            {
                Log.Warning("Blocked URL due to security restrictions: {Url}", UrlRedaction.Redact(fullUrl));
                return PortwayResults.Forbidden("Request blocked due to security restrictions");
            }

            // Detect if this is likely a SOAP request
            bool isSoapRequest = (context.Request.ContentType?.Contains("text/xml") == true) ||
                                 (context.Request.ContentType?.Contains("application/soap+xml") == true) ||
                                 (fullUrl.Contains(".svc") && !fullUrl.Contains("REST")) ||
                                 (context.Request.Headers?.ContainsKey("SOAPAction") == true);

            if (isSoapRequest)
            {
                Log.Debug("Detected SOAP request for endpoint: {Endpoint}", endpointName);
                // SOAP requests generally shouldn't be cached, so bypass cache and execute directly
                try
                {
                    await ExecuteProxyRequest(context, translatedMethod, fullUrl, env, endpointConfig, endpointName, isSoapRequest: true, originalMethod: originalMethod, endpointDefinition: endpointDefinition, tenants: tenants);
                }
                finally
                {
                    if (!IsReadMethod(originalMethod))
                        await _cacheManager.BumpGenerationAsync(Caching.CacheGenerationKeys.ProxyEndpoint(env, endpointName));
                }
                return new EmptyResult(); // Response already written
            }

            // GET and QUERY are both safe and cacheable (RFC 10008 for QUERY)
            if (IsReadMethod(originalMethod))
            {
                // Create a cache key based on the request details
                var headers = context.Request.Headers ?? new Microsoft.AspNetCore.Http.HeaderDictionary();
                var generation = await _cacheManager.GetGenerationAsync(Caching.CacheGenerationKeys.ProxyEndpoint(env, endpointName));
                string cacheKey = CreateCacheKey(env, $"{endpointName}:{generation}", fullUrl, headers, tenants);

                // RFC 10008: the cache key for a QUERY request MUST incorporate the request content
                if (originalMethod.Equals("QUERY", StringComparison.OrdinalIgnoreCase))
                {
                    cacheKey += ":q=" + await ComputeBodyHashAsync(context);
                }

                // Try to get from cache first
                var cacheEntry = await _cacheManager.GetAsync<Services.Caching.ProxyCacheEntry>(cacheKey);

                if (cacheEntry != null)
                {
                    Log.Debug("Cache hit for proxy request: {Endpoint}, URL: {Url}", endpointName, UrlRedaction.Redact(fullUrl));

                    // Apply cached headers and status code
                    foreach (var header in cacheEntry.Headers)
                    {
                        context.Response.Headers[header.Key] = header.Value;
                    }

                    context.Response.StatusCode = cacheEntry.StatusCode;

                    // Write cached content
                    await WriteBodyAsync(context.Response, cacheEntry.Content);

                    return new EmptyResult(); // Response already written
                }

                Log.Debug("Cache miss for proxy request: {Endpoint}, URL: {Url}", endpointName, UrlRedaction.Redact(fullUrl));

                // Acquire a distributed lock to prevent duplicate requests
                using var lockHandle = await _cacheManager.AcquireLockAsync(
                    cacheKey,
                    TimeSpan.FromSeconds(30),
                    TimeSpan.FromSeconds(10),
                    TimeSpan.FromMilliseconds(200),
                    context.RequestAborted);

                if (lockHandle != null)
                {
                    // Double-check cache after acquiring lock
                    cacheEntry = await _cacheManager.GetAsync<Services.Caching.ProxyCacheEntry>(cacheKey);

                    if (cacheEntry != null)
                    {
                        Log.Debug("Cache hit after lock for proxy request: {Endpoint}", endpointName);

                        // Apply cached headers and status code
                        foreach (var header in cacheEntry.Headers)
                        {
                            context.Response.Headers[header.Key] = header.Value;
                        }

                        context.Response.StatusCode = cacheEntry.StatusCode;

                        // Write cached content
                        await WriteBodyAsync(context.Response, cacheEntry.Content);

                        return new EmptyResult(); // Response already written
                    }

                    // Continue with normal proxy process for cache miss
                    var responseDetails = await ExecuteProxyRequest(context, translatedMethod, fullUrl, env, endpointConfig, endpointName, originalMethod: originalMethod, endpointDefinition: endpointDefinition, tenants: tenants);

                    // For successful responses, store in cache
                    if (responseDetails.IsSuccessful && _cacheManager.ShouldCacheResponse(responseDetails.ContentType)
                        && IsSharedCacheable(responseDetails.Headers, endpointDefinition.Tenancy?.Values ?? []))
                    {
                        // Determine cache duration - default to endpoint-specific duration
                        TimeSpan cacheDuration = _cacheManager.GetCacheDurationForEndpoint(endpointName);

                        // Check for Cache-Control max-age directive
                        if (responseDetails.Headers.TryGetValue("Cache-Control", out var cacheControl))
                        {
                            var maxAgeMatch = Regex.Match(cacheControl, @"max-age=(\d+)");
                            if (maxAgeMatch.Success && int.TryParse(maxAgeMatch.Groups[1].Value, out int maxAge))
                            {
                                cacheDuration = TimeSpan.FromSeconds(maxAge);
                            }
                        }

                        // Store response in cache
                        var entry = Caching.ProxyCacheEntry.Create(
                            responseDetails.Content,
                            responseDetails.Headers,
                            responseDetails.StatusCode);

                        await _cacheManager.SetAsync(cacheKey, entry, cacheDuration);

                        Log.Debug("Cached proxy response for: {Endpoint} ({Duration} seconds)",
                            endpointName, cacheDuration.TotalSeconds);
                    }
                }
                else
                {
                    // Null if caching is disabled; providers log lock timeouts
                    Log.Debug("Could not acquire lock for caching: {Endpoint}", endpointName);
                    await ExecuteProxyRequest(context, translatedMethod, fullUrl, env, endpointConfig, endpointName, originalMethod: originalMethod, endpointDefinition: endpointDefinition, tenants: tenants);
                }

                return new EmptyResult(); // Response already written
            }
            else
            {
                try
                {
                    await ExecuteProxyRequest(context, translatedMethod, fullUrl, env, endpointConfig, endpointName, originalMethod: originalMethod, endpointDefinition: endpointDefinition, tenants: tenants);
                }
                finally
                {
                    await _cacheManager.BumpGenerationAsync(Caching.CacheGenerationKeys.ProxyEndpoint(env, endpointName));
                }
                return new EmptyResult(); // Response already written
            }
        }
        catch (HttpRequestException ex) when (ex.InnerException is UnauthorizedAccessException blocked)
        {
            Log.Warning("Blocked proxy connection for {EndpointName}: {Reason}", endpointName, blocked.Message);
            return PortwayResults.Forbidden("Request blocked due to security restrictions");
        }
        catch (Exception ex) when (!context.Response.HasStarted && ProxyFailoverHelper.IsUpstreamUnavailable(ex, context.RequestAborted))
        {
            Log.Warning("Upstream unavailable [{TraceRef}] for {EndpointName}: {Message}", PortwayResults.TraceRefOf(context), endpointName, ex.Message);
            return PortwayResults.ServiceUnavailable(context, "Upstream unavailable. Retry later.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during proxy request [{TraceRef}]: {EndpointName}", PortwayResults.TraceRefOf(context), endpointName);

            return PortwayResults.ServerError(context,
                $"Error processing endpoint {endpointName}. Please check the logs for more details.");
        }
    }

    /// <summary>
    /// Constructs the DELETE URL based on configured DeletePattern
    /// </summary>
    private string ConstructDeleteUrl(
        string baseUrl,
        string? id,
        string remainingPath,
        string endpointName)
    {
        var deletePattern = GetDeletePatternForProxy(endpointName);
        var style = deletePattern?.Style ?? string.Empty;

        // Normalize baseUrl
        baseUrl = baseUrl?.TrimEnd('/') ?? string.Empty;

        // Known styles
        var knownStyles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "PathParameter", "QueryParameter", "ODataGuid", "ODataKey" };

        // Derive style if missing or unknown
        if (string.IsNullOrWhiteSpace(style) || !knownStyles.Contains(style))
        {
            if (baseUrl.IndexOf("{id}", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                style = "PathParameter";
            }
            else if (!string.IsNullOrEmpty(id) && Guid.TryParse(id, out _))
            {
                style = "ODataGuid";
            }
            else if (!string.IsNullOrEmpty(id) && long.TryParse(id, out _))
            {
                style = "ODataKey";
            }
            else if (!string.IsNullOrEmpty(remainingPath))
            {
                style = "PathParameter";
            }
            else
            {
                style = "PathParameter";
            }
        }

        // Safely encode id and remainingPath segments
        var encodedId = string.IsNullOrEmpty(id) ? string.Empty : Uri.EscapeDataString(id);

        switch (style)
        {
            case "PathParameter":
                if (!string.IsNullOrEmpty(encodedId) && baseUrl.IndexOf("{id}", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    baseUrl = Regex.Replace(baseUrl, @"\{id\}", encodedId, RegexOptions.IgnoreCase);
                    Log.Debug("DELETE using PathParameter (placeholder): {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                else if (!string.IsNullOrEmpty(encodedId))
                {
                    baseUrl = $"{baseUrl}/{encodedId}";
                    Log.Debug("DELETE using PathParameter: {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                else if (!string.IsNullOrEmpty(remainingPath))
                {
                    var segments = remainingPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                                               .Select(s => Uri.EscapeDataString(s));
                    baseUrl = $"{baseUrl}/{string.Join('/', segments)}";
                    Log.Debug("DELETE using PathParameter (remainingPath): {Url} (Path: {Path})", UrlRedaction.Redact(baseUrl), remainingPath);
                }
                break;

            case "QueryParameter":
                if (!string.IsNullOrEmpty(encodedId))
                {
                    baseUrl = baseUrl + (baseUrl.Contains('?') ? "&" : "?") + $"id={encodedId}";
                    Log.Debug("DELETE using QueryParameter: {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                else
                {
                    Log.Debug("DELETE using QueryParameter but no ID provided, leaving base URL unchanged: {Url}", UrlRedaction.Redact(baseUrl));
                }
                break;

            case "ODataGuid":
                if (!string.IsNullOrEmpty(encodedId))
                {
                    baseUrl = $"{baseUrl}(guid'{encodedId}')";
                    Log.Debug("DELETE using ODataGuid: {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                break;

            case "ODataKey":
                if (!string.IsNullOrEmpty(encodedId))
                {
                    baseUrl = $"{baseUrl}({encodedId})";
                    Log.Debug("DELETE using ODataKey: {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                break;

            default:
                if (!string.IsNullOrEmpty(encodedId))
                {
                    baseUrl = $"{baseUrl}/{encodedId}";
                    Log.Debug("DELETE using fallback PathParameter: {Url} (ID: {Id})", UrlRedaction.Redact(baseUrl), id);
                }
                break;
        }

        return baseUrl;
    }

    /// <summary>
    /// Computes a SHA-256 hash of the (buffered) request body and rewinds it, for use in QUERY cache keys
    /// </summary>
    private static async Task<string> ComputeBodyHashAsync(HttpContext context)
    {
        if (context.Request.Body == null)
        {
            return string.Empty;
        }
        if (context.Request.Body.CanSeek)
        {
            context.Request.Body.Position = 0;
        }
        using var ms = new MemoryStream();
        await context.Request.Body.CopyToAsync(ms);
        if (context.Request.Body.CanSeek)
        {
            context.Request.Body.Position = 0;
        }
        return Convert.ToHexString(SHA256.HashData(ms.ToArray()));
    }

    /// <summary>
    /// Creates a cache key based on request details
    /// </summary>
    private static bool IsReadMethod(string method) =>
        method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("QUERY", StringComparison.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> KeyedRequestHeaders =
        new[] { "Authorization", "Cookie", "Accept-Language" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// False for upstream responses that set cookies, are marked private or no-store, or vary on a header outside the cache key
    /// </summary>
    internal static bool IsSharedCacheable(IReadOnlyDictionary<string, string> headers, IEnumerable<string> tenantHeaders)
    {
        if (headers.ContainsKey("Set-Cookie"))
            return false;

        if (headers.TryGetValue("Cache-Control", out var cacheControl)
            && cacheControl.Split(',').Select(d => d.Split('=', 2)[0].Trim())
                .Any(d => d.Equals("private", StringComparison.OrdinalIgnoreCase) || d.Equals("no-store", StringComparison.OrdinalIgnoreCase) || d.Equals("no-cache", StringComparison.OrdinalIgnoreCase)))
            return false;

        return !headers.TryGetValue("Vary", out var vary)
            || vary.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .All(name => KeyedRequestHeaders.Contains(name) || tenantHeaders.Contains(name, StringComparer.OrdinalIgnoreCase));
    }

    private string CreateCacheKey(string env, string endpointName, string upstreamUrl, IHeaderDictionary headers, IReadOnlyDictionary<string, string> tenants)
    {
        var keyBuilder = new StringBuilder();
        // url contains key, query and credentials
        var urlHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(upstreamUrl)));
        keyBuilder.Append($"proxy:{env}:{endpointName}:{urlHash}");

        // Include authorization to differentiate between users if needed
        if (headers.TryGetValue("Authorization", out var authValues))
        {
            // Hash the token to avoid storing sensitive data in memory
            using var sha = SHA256.Create();
            var authBytes = Encoding.UTF8.GetBytes(authValues.ToString());
            var hashBytes = sha.ComputeHash(authBytes);
            var authHash = Convert.ToBase64String(hashBytes);

            keyBuilder.Append($":auth:{authHash}");
        }

        if (headers.TryGetValue("Cookie", out var cookieValues))
            keyBuilder.Append($":cookie:{Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(cookieValues.ToString())))}");

        foreach (var tenant in tenants.OrderBy(t => t.Key, StringComparer.OrdinalIgnoreCase))
            keyBuilder.Append($":t:{tenant.Key}={tenant.Value}");

        // Include other headers that might affect the response
        if (headers.TryGetValue("Accept-Language", out var langValues))
        {
            keyBuilder.Append($":lang:{langValues}");
        }

        return keyBuilder.ToString();
    }

    private async Task<(HashSet<string> Headers, HashSet<string> Query, HashSet<string> Cookies)> CredentialNamesAsync(string env) =>
        (await _environmentSettingsProvider.GetEnvironmentConfigAsync(env))?.Authentication?.CredentialNames()
        ?? AuthenticationSettings.NoCredentialNames;

    /// <summary>
    /// Executes the actual proxy request and writes the response
    /// </summary>
    private async Task<(bool IsSuccessful, string Content, Dictionary<string, string> Headers, int StatusCode, string? ContentType)> ExecuteProxyRequest(
        HttpContext context,
        string method, string fullUrl, string env,
        ProxyEndpointInfo endpointConfig,
        string endpointName,
        bool isSoapRequest = false,
        string? originalMethod = null,
        EndpointDefinition? endpointDefinition = null,
        IReadOnlyDictionary<string, string>? tenants = null)
    {
        // Log the actual HTTP method being sent to backend
        Log.Debug("Sending {Method} request to backend: {Url}", method, UrlRedaction.Redact(fullUrl));

        // Buffer request body once so it can be re-sent on retry or failover
        byte[]? bodyBytes = null;
        if (HttpMethods.IsPost(method) ||
            HttpMethods.IsPut(method) ||
            HttpMethods.IsPatch(method) ||
            HttpMethods.IsDelete(method) ||
            method.Equals("MERGE", StringComparison.OrdinalIgnoreCase))
        {
            context.Request.EnableBuffering();
            using var memoryStream = new MemoryStream();
            await context.Request.Body.CopyToAsync(memoryStream);
            context.Request.Body.Position = 0;
            bodyBytes = memoryStream.ToArray();
        }

        // Strip client-supplied headers that enable IP spoofing or HTTP desync: X-Forwarded-* is rebuilt from the verified connection IP, Transfer-Encoding/Content-Length are recomputed by HttpClient after body buffering
        var headersToStrip = HeaderPolicy.StrippedFromClient;

        // Load environment settings
        var (_, _, envHeaders) = await _environmentSettingsProvider.LoadEnvironmentOrThrowAsync(env);
        var credentials = await CredentialNamesAsync(env);
        var entityHeaders = endpointConfig.Headers ?? FrozenDictionary<string, string>.Empty;
        var urlSecrets = await _environmentSettingsProvider.FetchSecretsAsync(env, (endpointConfig.FallbackUrls ?? []).Prepend(endpointConfig.Url), context.RequestAborted);
        var sameHostRedirectsOnly = (endpointConfig.FallbackUrls ?? []).Prepend(endpointConfig.Url).Any(SecretReference.ContainsReference)
            || envHeaders.Concat(entityHeaders).Any(h => SecretReference.ContainsReference(h.Value) || HeaderPolicy.IsSensitiveName(h.Key));
        var client = _httpClientFactory.CreateClient(ProxyFailoverHelper.ClientName(sameHostRedirectsOnly));

        // environment and endpoint headers replace client headers of the same name
        var configuredHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in envHeaders)
            configuredHeaders[header.Key] = await _environmentSettingsProvider.ResolveOrThrowAsync(env, header.Value, SecretReference.ResolveHeader, context.RequestAborted);
        if (endpointDefinition != null && !string.IsNullOrEmpty(originalMethod))
        {
            var appendHeaders = HttpMethodHeaderAppender.GetAppendHeaders(
                originalMethod, method, endpointDefinition.CustomProperties,
                envHeaders.Keys, HeaderConflictResolution.Skip);
            foreach (var header in appendHeaders)
            {
                if (HttpMethodHeaderAppender.IsValidHeaderName(header.Key))
                    configuredHeaders[header.Key] = header.Value;
                else
                    Log.Warning("Invalid custom header name: {HeaderKey}", header.Key);
            }
        }
        foreach (var header in entityHeaders)
            configuredHeaders[header.Key] = await _environmentSettingsProvider.ResolveOrThrowAsync(env, header.Value, SecretReference.ResolveHeader, context.RequestAborted);

        // tenant headers are configured headers and the inbound selector is not forwarded
        var tenantSelectors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (endpointDefinition is { HasTenancy: true })
        {
            foreach (var (inbound, upstream) in endpointDefinition.Tenancy!)
            {
                if (configuredHeaders.ContainsKey(upstream))
                    throw new InvalidOperationException($"Tenancy header '{upstream}' on endpoint '{endpointName}' is also set by the environment or endpoint configuration");
                configuredHeaders[upstream] = tenants![inbound];
                tenantSelectors.Add(inbound);
            }
        }

        HttpRequestMessage BuildRequest(string targetUrl)
        {
            var requestMessage = new HttpRequestMessage(new HttpMethod(method), SecretResolver.ResolveOrThrow(env, targetUrl, urlSecrets, SecretReference.ResolveQueryValue));

            if (bodyBytes != null)
            {
                requestMessage.Content = new ByteArrayContent(bodyBytes);
                if (context.Request.ContentType != null)
                {
                    // Parse, since the constructor rejects parameters like charset
                    requestMessage.Content.Headers.ContentType =
                        System.Net.Http.Headers.MediaTypeHeaderValue.Parse(context.Request.ContentType);
                }
            }

            foreach (var header in context.Request.Headers)
            {
                if (headersToStrip.Contains(header.Key) || configuredHeaders.ContainsKey(header.Key) || tenantSelectors.Contains(header.Key))
                    continue;

                if (credentials.Headers.Contains(header.Key))
                    continue;

                if (header.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    && context.Items.ContainsKey(Middleware.TokenAuthMiddleware.AuthorizationAcceptedKey)
                    && endpointDefinition is not { ForwardAuthorization: true })
                    continue;

                if (header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) && credentials.Cookies.Count > 0)
                {
                    var kept = string.Join("; ", header.Value.ToString().Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                        .Where(c => !credentials.Cookies.Contains(c.Split('=', 2)[0])));
                    if (kept.Length > 0)
                        requestMessage.Headers.TryAddWithoutValidation("Cookie", kept);
                    continue;
                }

                try
                {
                    if (header.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // SOAPAction must be enclosed in quotes for SOAP 1.1
                    if (isSoapRequest && header.Key.Equals("SOAPAction", StringComparison.OrdinalIgnoreCase))
                    {
                        string soapAction = header.Value.ToString();
                        if (!soapAction.StartsWith("\"") && !soapAction.EndsWith("\""))
                        {
                            soapAction = $"\"{soapAction}\"";
                        }
                        requestMessage.Headers.TryAddWithoutValidation("SOAPAction", soapAction);
                        continue;
                    }

                    requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Could not add header {HeaderKey}", header.Key);
                }
            }

            // Re-add a clean X-Forwarded-For from the verified connection IP
            var clientIp = context.Connection.RemoteIpAddress?.ToString();
            if (!string.IsNullOrEmpty(clientIp))
                requestMessage.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);

            foreach (var header in configuredHeaders)
            {
                if (requestMessage.Content?.Headers.Contains(header.Key) == true)
                {
                    requestMessage.Content.Headers.Remove(header.Key);
                    requestMessage.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                else if (!requestMessage.Headers.TryAddWithoutValidation(header.Key, header.Value))
                {
                    Log.Warning("Could not add configured header {HeaderKey}", header.Key);
                }
            }

            return requestMessage;
        }

        var response = await ProxyFailoverHelper.SendWithRetryAsync(
            client, BuildRequest, fullUrl, endpointConfig.Url, endpointDefinition?.FallbackUrls,
            endpointDefinition?.Retry, $"endpoint '{endpointName}'", _urlValidator.IsUrlSafe, context.RequestAborted, sameHostRedirectsOnly);

        // Store response headers for cache and apply to current response
        var responseHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (ProxyFailoverHelper.GatewayStatus((int)response.StatusCode) != (int)response.StatusCode)
        {
            Log.Warning("Proxy endpoint {Endpoint} [{TraceRef}]: connected service returned {Status}", endpointName, PortwayResults.TraceRefOf(context), (int)response.StatusCode);
            context.Response.StatusCode = StatusCodes.Status502BadGateway;
            await ProblemJson.WriteAsync(context.Response, ErrorResponse.Traced($"The connected service refused the request (HTTP {(int)response.StatusCode}).", PortwayResults.TraceIdOf(context)));
            return (false, string.Empty, responseHeaders, StatusCodes.Status502BadGateway, null);
        }

        var responseHeadersToStrip = HeaderPolicy.StrippedFromUpstream;

        // Copy response headers
        foreach (var header in response.Headers)
        {
            if (!responseHeadersToStrip.Contains(header.Key))
            {
                context.Response.Headers[header.Key] = header.Value.ToArray();
                responseHeaders[header.Key] = string.Join(",", header.Value);
            }
        }

        // Copy content headers, but exclude Content-Length
        if (response.Content != null)
        {
            foreach (var header in response.Content.Headers)
            {
                if (!responseHeadersToStrip.Contains(header.Key))
                {
                    context.Response.Headers[header.Key] = header.Value.ToArray();
                    responseHeaders[header.Key] = string.Join(",", header.Value);
                }
            }
        }

        // Set status code
        context.Response.StatusCode = (int)response.StatusCode;

        if (response.Content != null && !ContentTypeHelper.IsText(response.Content.Headers.ContentType?.MediaType))
        {
            if (context.Response.StatusCode is not (StatusCodes.Status204NoContent or StatusCodes.Status304NotModified))
                await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            return (response.IsSuccessStatusCode, string.Empty, responseHeaders, (int)response.StatusCode, null);
        }

        // Read and potentially rewrite response content
        // To-do: stream large text bodies once url rewriting and etags work on a stream, before proxy endpoints serve multi-megabyte exports
        var originalContent = response.Content != null
            ? await response.Content.ReadAsStringAsync(context.RequestAborted)
            : string.Empty;

        // Extract content type
        string? contentType = null;
        if (response.Content?.Headers?.ContentType != null)
        {
            contentType = response.Content.Headers.ContentType.ToString();
        }

        // For SOAP responses, skip URL rewriting
        string rewrittenContent;
        if (isSoapRequest)
        {
            rewrittenContent = originalContent;

            // Ensure content type is correctly set for XML responses
            if (!context.Response.Headers.ContainsKey("Content-Type"))
            {
                if (originalContent.Contains("<soap:Envelope") || originalContent.Contains("<SOAP-ENV:Envelope"))
                {
                    context.Response.Headers["Content-Type"] = "text/xml; charset=utf-8";
                    responseHeaders["Content-Type"] = "text/xml; charset=utf-8";
                    contentType = "text/xml; charset=utf-8";
                }
            }
        }
        else
        {
            if (!Uri.TryCreate(endpointConfig.Url, UriKind.Absolute, out var originalUri))
            {
                Log.Warning("Could not parse endpoint URL as URI: {Url}", UrlRedaction.Redact(endpointConfig.Url));
                context.Response.StatusCode = 500;
                await ProblemJson.WriteAsync(context.Response, ErrorResponse.Traced("Error processing request", PortwayResults.TraceIdOf(context)));
                return (false, string.Empty, responseHeaders, 500, null);
            }

            var originalHost = $"{originalUri.Scheme}://{originalUri.Host}:{originalUri.Port}";
            var originalPath = originalUri.AbsolutePath.TrimEnd('/');

            // Proxy path = /api/{env}/{endpoint}
            var proxyHost = $"{context.Request.Scheme}://{context.Request.Host}";
            var proxyPath = $"/api/{env}/{EndpointVersion.RoutePath(endpointName)}";

            // Apply URL rewriting
            rewrittenContent = UrlRewriter.RewriteUrl(
                originalContent,
                originalHost,
                originalPath,
                proxyHost,
                proxyPath);

            // Apply declarative response transforms on JSON payloads; runs before caching so cached entries are shaped
            if (endpointDefinition?.ResponseTransforms is { HasRules: true } transforms &&
                contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            {
                rewrittenContent = HttpResponseTransformHelper.Apply(rewrittenContent, transforms);
            }
        }

        // Write the content to the response
        await WriteBodyAsync(context.Response, rewrittenContent);

        Log.Debug("Proxy request completed: {Method} {Path} -> {StatusCode}",
            method, context.Request.Path, response.StatusCode);

        return (
            response.IsSuccessStatusCode,
            rewrittenContent,
            responseHeaders,
            (int)response.StatusCode,
            contentType
        );
    }


    /// <summary>
    /// Gets the DELETE pattern for a proxy endpoint (with default fallback)
    /// </summary>
    private DeletePattern GetDeletePatternForProxy(string endpointName)
    {
        var proxyEndpoints = EndpointHandler.GetProxyEndpoints();

        if (proxyEndpoints.TryGetValue(endpointName, out var definition)
            && definition.DeletePatterns?.Any() == true)
        {
            return definition.DeletePatterns.First();
        }

        // Default fallback
        return new DeletePattern
        {
            Style = "PathParameter",
            Description = "Delete by ID in path (default)"
        };
    }

    // kestrel rejects any body write on 204 and 304
    internal static Task WriteBodyAsync(HttpResponse response, string content) =>
        response.StatusCode is StatusCodes.Status204NoContent or StatusCodes.Status304NotModified
            ? Task.CompletedTask
            : response.WriteAsync(content, response.HttpContext.RequestAborted);
}
