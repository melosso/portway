using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using PortwayApi.Helpers;
using PortwayApi.Services.Caching;

namespace PortwayApi.Middleware;

/// <summary>
/// Idempotency-Key on POST, PATCH and MERGE /api requests (draft-ietf-httpapi-idempotency-key-header): the first response below 500 is stored for a day and replayed for a retry with the same key, token and request
/// </summary>
public sealed class IdempotencyMiddleware
{
    public const string HeaderName = "Idempotency-Key";
    public const int MaxKeyLength = 255;
    public const int MaxStoredBodyBytes = 1024 * 1024;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private static readonly HashSet<string> UnstoredHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Length", "Transfer-Encoding", "Date", "Server", "Set-Cookie"
    };

    private readonly RequestDelegate _next;
    private readonly ICacheProvider _store;

    public IdempotencyMiddleware(RequestDelegate next, CacheManager cacheManager)
    {
        _next = next;
        _store = cacheManager.Provider;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!(HttpMethods.IsPost(request.Method) || HttpMethods.IsPatch(request.Method) || string.Equals(request.Method, "MERGE", StringComparison.OrdinalIgnoreCase))
            || !request.Path.StartsWithSegments("/api")
            || !request.Headers.TryGetValue(HeaderName, out var values))
        {
            await _next(context);
            return;
        }

        if (!TryParseKey(values, out var key))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ProblemJson.WriteAsync(context.Response, ErrorResponse.Of($"{HeaderName} must be one string of 1 to {MaxKeyLength} visible ASCII characters"));
            return;
        }

        var storeKey = $"idempotency:{Hash(request.Headers.Authorization.ToString())}:{Hash(key)}";
        var fingerprint = await FingerprintAsync(request, context.RequestAborted);

        using var inFlight = await _store.AcquireLockAsync(storeKey, TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(25), context.RequestAborted);
        if (inFlight is null)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await ProblemJson.WriteAsync(context.Response, ErrorResponse.Of($"A request with this {HeaderName} is in progress. Retry after it completes."));
            return;
        }

        if (await _store.GetAsync<StoredResponse>(storeKey) is { } stored)
        {
            if (stored.Fingerprint != fingerprint)
            {
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                await ProblemJson.WriteAsync(context.Response, ErrorResponse.Of($"This {HeaderName} was used for a different request. Send a new key."));
                return;
            }

            context.Response.StatusCode = stored.Status;
            foreach (var (name, headerValues) in stored.Headers)
                context.Response.Headers[name] = headerValues;
            await context.Response.Body.WriteAsync(stored.Body, context.RequestAborted);
            return;
        }

        var originalBody = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await _next(context);
        }
        finally
        {
            context.Response.Body = originalBody;
        }

        if (context.Response.StatusCode < StatusCodes.Status500InternalServerError && buffer.Length <= MaxStoredBodyBytes)
        {
            var headers = context.Response.Headers
                .Where(h => !UnstoredHeaders.Contains(h.Key))
                .ToDictionary(h => h.Key, h => h.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            await _store.SetAsync(storeKey, new StoredResponse(fingerprint, context.Response.StatusCode, headers, buffer.ToArray()), Retention);
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(originalBody, context.RequestAborted);
    }

    internal static bool TryParseKey(Microsoft.Extensions.Primitives.StringValues values, out string key)
    {
        key = values.Count == 1 ? values[0] ?? "" : "";
        if (key.Length >= 2 && key[0] == '"' && key[^1] == '"')
            key = key[1..^1];

        return key.Length is > 0 and <= MaxKeyLength && key.All(c => c is >= '!' and <= '~' and not '"');
    }

    private static async Task<string> FingerprintAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.PathBase}{request.Path}{request.QueryString}\n"));

        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            && mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            && HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is { Length: > 0 } boundary)
        {
            try
            {
                var reader = new MultipartReader(boundary, request.Body);
                while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
                {
                    foreach (var (name, value) in section.Headers!.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
                        hash.AppendData(Encoding.UTF8.GetBytes($"{name.ToLowerInvariant()}:{value}\n"));
                    await AppendAsync(hash, section.Body, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException && !cancellationToken.IsCancellationRequested)
            {
                hash.GetHashAndReset();
                hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method}\n{request.PathBase}{request.Path}{request.QueryString}\n"));
                request.Body.Position = 0;
                await AppendAsync(hash, request.Body, cancellationToken);
            }
        }
        else
        {
            await AppendAsync(hash, request.Body, cancellationToken);
        }

        request.Body.Position = 0;
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task AppendAsync(IncrementalHash hash, Stream body, CancellationToken cancellationToken)
    {
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken)) > 0)
            hash.AppendData(chunk, 0, read);
    }

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public sealed record StoredResponse(string Fingerprint, int Status, Dictionary<string, string?[]> Headers, byte[] Body);
}

public static class IdempotencyMiddlewareExtensions
{
    public static IApplicationBuilder UseIdempotencyKeys(this IApplicationBuilder builder) => builder.UseMiddleware<IdempotencyMiddleware>();
}
