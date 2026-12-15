using PortwayApi.Helpers;
using PortwayApi.Services.Caching;

namespace PortwayApi.Middleware;

/// <summary>
/// If-Match on unsafe /api requests (RFC 9110 section 13.1.1): the gateway reads the target with GET, compares its strong ETag and returns 412 on a mismatch; conditional writes to one target run one at a time
/// </summary>
public sealed class ConditionalRequestMiddleware
{
    private static readonly HashSet<string> UnforwardedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Length", "Content-Encoding", "Transfer-Encoding", "If-Match", "If-None-Match", IdempotencyMiddleware.HeaderName
    };

    private readonly RequestDelegate _next;
    private readonly ICacheProvider _store;

    public ConditionalRequestMiddleware(RequestDelegate next, CacheManager cacheManager)
    {
        _next = next;
        _store = cacheManager.Provider;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)
            || string.Equals(request.Method, "QUERY", StringComparison.OrdinalIgnoreCase)
            || !request.Path.StartsWithSegments("/api")
            || request.Headers.IfMatch.Count == 0)
        {
            await _next(context);
            return;
        }

        using var writeLock = await _store.AcquireLockAsync($"if-match:{request.Path.Value!.ToLowerInvariant()}", TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(50), context.RequestAborted);
        if (writeLock is null)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await ProblemJson.WriteAsync(context.Response, ErrorResponse.Of("Another conditional request for this resource is in progress. Retry later."));
            return;
        }

        if (!Matches(request.Headers.IfMatch.ToString(), await CurrentETagAsync(context)))
        {
            context.Response.StatusCode = StatusCodes.Status412PreconditionFailed;
            await ProblemJson.WriteAsync(context.Response, ErrorResponse.Of("The resource does not match If-Match. Read it again and retry with its current ETag."));
            return;
        }

        await _next(context);
    }

    internal static bool Matches(string ifMatch, string? current)
    {
        if (current is null)
            return false;

        return ifMatch.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Any(tag => tag == "*" || tag == current);
    }

    private async Task<string?> CurrentETagAsync(HttpContext context)
    {
        var probe = new DefaultHttpContext { RequestServices = context.RequestServices, User = context.User };
        probe.Request.Method = HttpMethods.Get;
        probe.Request.Scheme = context.Request.Scheme;
        probe.Request.Host = context.Request.Host;
        probe.Request.PathBase = context.Request.PathBase;
        probe.Request.Path = context.Request.Path;
        probe.Request.QueryString = context.Request.QueryString;
        foreach (var (name, value) in context.Request.Headers.Where(h => !UnforwardedHeaders.Contains(h.Key)))
            probe.Request.Headers[name] = value;
        probe.Connection.RemoteIpAddress = context.Connection.RemoteIpAddress;
        probe.Connection.LocalPort = context.Connection.LocalPort;
        foreach (var (key, value) in context.Items)
            probe.Items[key] = value;
        probe.RequestAborted = context.RequestAborted;
        probe.Response.Body = Stream.Null;

        await _next(probe);

        return probe.Response.StatusCode == StatusCodes.Status200OK && probe.Response.Headers.ETag is [{ } etag] ? etag : null;
    }
}

public static class ConditionalRequestMiddlewareExtensions
{
    public static IApplicationBuilder UseConditionalRequests(this IApplicationBuilder builder) => builder.UseMiddleware<ConditionalRequestMiddleware>();
}
