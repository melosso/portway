namespace PortwayApi.Middleware;

using Serilog;
using Microsoft.Extensions.DependencyInjection;
using PortwayApi.Auth;
using PortwayApi.Helpers;

public sealed class RateLimiter
{
    private readonly RequestDelegate _next;
    private readonly RateLimitSettings _settings;
    private readonly IRateLimiterStore _store;
    private readonly RateLimiterState _state;
    private readonly TimeProvider _timeProvider;
    private readonly Microsoft.Extensions.Logging.ILogger<RateLimiter> _logger;
    private readonly bool _uiAuthEnabled;
    private readonly string? _metricsPath;

    private readonly ITimer _cleanupTimer;

    // Configuration for block tracking
    private readonly int _maxConsecutiveBlocks = 3;
    // Logging suppression duration for blocked IPs
    private readonly TimeSpan _logSuppressDuration = TimeSpan.FromSeconds(5);

    public RateLimiter(
        RequestDelegate next,
        RateLimitSettings settings,
        IRateLimiterStore store,
        RateLimiterState state,
        TimeProvider timeProvider,
        Microsoft.Extensions.Logging.ILogger<RateLimiter> logger,
        Services.Telemetry.TelemetryOptions telemetryOptions,
        bool webUiEnabled)
    {
        _next = next;

        // Monitoring scrapers must never be throttled; the endpoint is restricted at the network level
        _metricsPath = telemetryOptions.ActiveMetricsPath;
        _settings = settings;
        _store = store;
        _state = state;
        _timeProvider = timeProvider;
        _logger = logger;

        // Agrees with UseWebUiAuth so the exemption check applies exactly when the UI middleware does
        _uiAuthEnabled = webUiEnabled;

        // Periodically remove expired entries to prevent unbounded dictionary growth
        _cleanupTimer = timeProvider.CreateTimer(_ => CleanupExpiredEntries(), null,
            TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    private void CleanupExpiredEntries()
    {
        var now = _timeProvider.GetUtcNow();

        foreach (var key in _state.BlockedIps.Keys)
            if (_state.BlockedIps.TryGetValue(key, out var v) && now >= v.BlockedUntil)
                _state.BlockedIps.TryRemove(key, out _);

        foreach (var key in _state.BlockedTokens.Keys)
            if (_state.BlockedTokens.TryGetValue(key, out var b) && b.IsForgotten(now))
                _state.BlockedTokens.TryRemove(KeyValuePair.Create(key, b));

        Log.Debug("RateLimiter cleanup: {BlockedIps} blocked IPs, {BlockedTokens} blocked tokens",
            _state.BlockedIps.Count, _state.BlockedTokens.Count);
    }

    // Token masking method
    private string MaskToken(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length <= 8)
            return "token";

        return $"{token[..4]}...{token[^4..]}";
    }

    // Safely map tokens to buckets using SHA-256
    private static string HashToken(string token)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var pathBase = context.Request.PathBase.Value ?? "";

        // Exempt /_ when auth is off, else signed-in non-auth routes; login is never exempt
        if (context.Request.Path.StartsWithSegments("/_"))
        {
            if (!_uiAuthEnabled)
            {
                await _next(context);
                return;
            }

            bool isAuthPath = context.Request.Path.StartsWithSegments("/_/api/auth") ||
                              context.Request.Path.StartsWithSegments("/_/login");

            bool hasValidSession = context.Request.Cookies.TryGetValue(SessionKeyProvider.SessionCookieName, out var sessionCookie) &&
                                   WebUiAuthHelper.ResolveSession(sessionCookie) is not null;

            if (!isAuthPath && hasValidSession)
            {
                Log.Debug("Skipping rate limiting for authenticated UI request {Path}", context.Request.Path);
                await _next(context);
                return;
            }
        }

        if (context.Request.Path.StartsWithSegments("/docs") ||
            context.Request.Path.StartsWithSegments("/health") ||
            (_metricsPath is not null && context.Request.Path.StartsWithSegments(_metricsPath)) ||
            context.Request.Path == "/" ||
            context.Request.Path == "/index.html" ||
            context.Request.Path.StartsWithSegments("/favicon.ico"))
        {
            Log.Debug("Skipping rate limiting for {Path} (basePath: {pathBase})", context.Request.Path, pathBase);
            await _next(context);
            return;
        }

        // Skip all checks if rate limiting is disabled
        if (!_settings.Enabled)
        {
            await _next(context);
            return;
        }

        var now = _timeProvider.GetUtcNow();

        // Extract token for rate limiting (auth is enforced by TokenAuthMiddleware)
        string? token = null;
        RateLimitLease? ipLease = null;
        RateLimitLease? tokenLease = null;
        var tokenWindow = 0;
        if (context.Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var auth = authHeader.ToString();
            if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                token = auth["Bearer ".Length..].Trim();
        }

        if (token is null || !await IsVerifiedTokenAsync(context, token))
        {
            ipLease = await TryConsumeIpAsync(context, now);
            if (ipLease is null)
                return;
        }

        if (token != null)
        {
            var maskedToken = MaskToken(token);
            // Key on a hash, not the raw secret, so the token never lands in the store/Redis key space
            string tokenKey = $"token:{HashToken(token)}";

            // Resolve per-token limits with fallback to global defaults (cached for 30s)
            var (effectiveLimit, effectiveWindow) = await ResolveTokenLimitsAsync(context, token);

            // Check if token is currently blocked
            if (_state.BlockedTokens.TryGetValue(tokenKey, out var currentBlockInfo) && now < currentBlockInfo.BlockedUntil)
            {
                int remainingSeconds = (int)(currentBlockInfo.BlockedUntil - now).TotalSeconds;

                Log.Warning("Token {MaskedToken} is blocked for {Seconds} more seconds",
                    maskedToken, remainingSeconds);

                await RespondWithRateLimit(context, maskedToken, remainingSeconds, effectiveLimit, effectiveWindow, "token", true);
                return;
            }

            // Limit and window are part of the bucket key so a changed override starts a fresh bucket
            var lease = await _store.TryConsumeAsync($"{tokenKey}:{effectiveLimit}:{effectiveWindow}", effectiveLimit, effectiveWindow, context.RequestAborted);
            tokenLease = lease;
            tokenWindow = effectiveWindow;

            if (!lease.Allowed)
            {
                var localBlockInfo = _state.BlockedTokens.AddOrUpdate(
                    tokenKey,
                    _ => CreateBlockInfo(now, effectiveWindow),
                    (_, existing) => UpdateBlockInfo(existing, now, effectiveWindow)
                );

                // Use the calculated block duration
                var retryAfterSeconds = localBlockInfo.BlockDuration;

                // Logging with different levels based on block attempts
                if (localBlockInfo.ConsecutiveBlocks <= _maxConsecutiveBlocks)
                {
                    Log.Warning("Token rate limit exceeded for {MaskedToken} - Attempt {AttemptCount}",
                        maskedToken, localBlockInfo.ConsecutiveBlocks);
                }
                else
                {
                    Log.Error("Persistent rate limit violations detected for {MaskedToken} - Blocking for {Seconds}s",
                        maskedToken, retryAfterSeconds);
                }

                var retryTime = now.AddSeconds(retryAfterSeconds).ToString("o");

                var errorObject = RateLimitErrorResponse.Of(localBlockInfo.ConsecutiveBlocks > _maxConsecutiveBlocks
                        ? "Repeated rate limit violations"
                        : "Too many requests", retryTime);

                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.Append("Retry-After", retryAfterSeconds.ToString());
                AddRateLimitHeaders(context.Response, BlockedLease(effectiveLimit, now, retryAfterSeconds), "token", effectiveWindow, now);

                await ProblemJson.WriteAsync(context.Response, errorObject);
                return;
            }
        }

        // Add rate limit headers to successful responses
        context.Response.OnStarting(() =>
        {
            // Report the most restrictive lease: token when present, IP otherwise
            if (tokenLease is { } tl)
                AddRateLimitHeaders(context.Response, tl, "token", tokenWindow, _timeProvider.GetUtcNow());
            else if (ipLease is { } il)
                AddRateLimitHeaders(context.Response, il, "ip", _settings.IpWindowSeconds, _timeProvider.GetUtcNow());

            return Task.CompletedTask;
        });

        await _next(context);
    }

    private async Task<RateLimitLease?> TryConsumeIpAsync(HttpContext context, DateTimeOffset now)
    {
        // Get client IP
        string clientIp = GetClientIpAddress(context);

        // Fast check - if this IP is in our blocked list, return 429 immediately
        if (_state.BlockedIps.TryGetValue(clientIp, out var blockInfo))
        {
            // If still blocked
            if (now < blockInfo.BlockedUntil)
            {
                // Only log if enough time has passed since last log for this IP
                bool shouldLog = (now - blockInfo.LastLogged) >= _logSuppressDuration;

                if (shouldLog)
                {
                    // Update last logged time
                    _state.BlockedIps[clientIp] = (blockInfo.BlockedUntil, now);

                    // Calculate remaining seconds
                    int remainingSeconds = (int)(blockInfo.BlockedUntil - now).TotalSeconds;
                    Log.Information("IP {IP} still rate limited for {Seconds} more seconds", clientIp, remainingSeconds);
                }

                // Always respond with 429, but don't always log
                int retryAfterSeconds = (int)(blockInfo.BlockedUntil - now).TotalSeconds;
                await RespondWithRateLimit(context, clientIp, retryAfterSeconds, _settings.IpLimit, _settings.IpWindowSeconds, "ip", shouldLog);
                return null;
            }
            else
            {
                // removes the entry if it still contains the expired block
                _state.BlockedIps.TryRemove(KeyValuePair.Create(clientIp, blockInfo));
                Log.Information("Rate limit for IP {IP} has expired, allowing traffic", clientIp);
            }
        }

        // IP-based rate limiting
        var ipLease = await _store.TryConsumeAsync($"ip:{clientIp}", _settings.IpLimit, _settings.IpWindowSeconds, context.RequestAborted);

        if (!ipLease.Allowed)
        {
            // Deliberate penalty box: an overflowing IP is blocked for the full window as a deterrent
            var blockedUntil = now.AddSeconds(_settings.IpWindowSeconds);
            _state.BlockedIps[clientIp] = (blockedUntil, now); // Log this first violation

            Log.Warning("IP {IP} has exceeded rate limit, blocking for {Seconds}s", clientIp, _settings.IpWindowSeconds);
            await RespondWithRateLimit(context, clientIp, _settings.IpWindowSeconds, _settings.IpLimit, _settings.IpWindowSeconds, "ip", true);
            return null;
        }

        return ipLease;
    }

    private static async Task<bool> IsVerifiedTokenAsync(HttpContext context, string token)
    {
        try
        {
            return context.RequestServices?.GetService<TokenService>() is { } tokenService
                && await tokenService.IsIndexedTokenAsync(token);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Token lookup for rate limiting failed, using the IP limit");
            return false;
        }
    }

    // Resolves the effective token limit from the token record, global settings when absent
    private async Task<(int Limit, int Window)> ResolveTokenLimitsAsync(HttpContext context, string token)
    {
        try
        {
            // Optional so unit tests and stripped-down hosts without auth services still work
            var tokenService = context.RequestServices?.GetService<TokenService>();
            if (tokenService != null)
            {
                var details = await tokenService.GetTokenDetailsByTokenAsync(token);
                if (details?.RateLimitRequests is int requests and > 0)
                    return (requests, details.RateLimitWindowSeconds is int w and > 0 ? w : _settings.TokenWindowSeconds);
            }
        }
        catch (Exception ex)
        {
            // Never let a lookup failure take rate limiting down, fall back to globals
            Log.Warning(ex, "Per-token rate limit lookup failed, using global limits");
        }

        return (_settings.TokenLimit, _settings.TokenWindowSeconds);
    }

    private TokenBlockInfo CreateBlockInfo(DateTimeOffset now, int windowSeconds)
    {
        return new TokenBlockInfo(now.AddSeconds(windowSeconds), 1, windowSeconds);
    }

    // Update block info with exponential backoff
    private TokenBlockInfo UpdateBlockInfo(TokenBlockInfo existing, DateTimeOffset now, int windowSeconds)
    {
        if (existing.IsForgotten(now))
            return CreateBlockInfo(now, windowSeconds);

        int newConsecutiveBlocks = existing.ConsecutiveBlocks + 1;

        int newBlockDuration = newConsecutiveBlocks > _maxConsecutiveBlocks
            ? windowSeconds * (int)Math.Pow(2, newConsecutiveBlocks - _maxConsecutiveBlocks)
            : windowSeconds;

        newBlockDuration = Math.Min(newBlockDuration, 3600); // Max 1 hour

        return new TokenBlockInfo(now.AddSeconds(newBlockDuration), newConsecutiveBlocks, newBlockDuration);
    }

    // Header values for a blocked identifier: nothing remains, reset when the block lifts
    private static RateLimitLease BlockedLease(int limit, DateTimeOffset now, int retryAfterSeconds)
        => new(false, limit, 0, now.AddSeconds(retryAfterSeconds).ToUnixTimeSeconds());

    private static void AddRateLimitHeaders(HttpResponse response, RateLimitLease lease, string resourceName, int windowSeconds, DateTimeOffset now)
    {
        response.Headers["RateLimit-Policy"] = $"\"{resourceName}\";q={lease.Limit};w={windowSeconds}";
        response.Headers["RateLimit"] = $"\"{resourceName}\";r={lease.Remaining};t={Math.Max(0, lease.ResetUnixSeconds - now.ToUnixTimeSeconds())}";
        response.Headers["X-RateLimit-Limit"] = lease.Limit.ToString();
        response.Headers["X-RateLimit-Remaining"] = lease.Remaining.ToString();
        response.Headers["X-RateLimit-Reset"] = lease.ResetUnixSeconds.ToString();
        response.Headers["X-RateLimit-Resource"] = resourceName;
        response.Headers["X-RateLimit-Used"] = (lease.Limit - lease.Remaining).ToString();
    }

    private async Task RespondWithRateLimit(HttpContext context, string identifier, int retryAfterSeconds, int limit, int windowSeconds, string resourceName, bool log)
    {
        var now = _timeProvider.GetUtcNow();

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.Append("Retry-After", retryAfterSeconds.ToString());
        AddRateLimitHeaders(context.Response, BlockedLease(limit, now, retryAfterSeconds), resourceName, windowSeconds, now);

        var retryTime = now.AddSeconds(retryAfterSeconds).ToString("o");

        if (log)
        {
            Log.Warning("Rate limit enforced for {Identifier}, retry after {Seconds}s (at {Time})",
                identifier, retryAfterSeconds, retryTime);
        }

        var errorObject = RateLimitErrorResponse.Of("Too many requests", retryTime);

        await ProblemJson.WriteAsync(context.Response, errorObject);
    }

    // Use RemoteIpAddress set by UseForwardedHeaders (direct X-Forwarded-For reads are spoofable)
    private string GetClientIpAddress(HttpContext context)
    {
        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp == null) return "unknown";
        // Unwrap IPv4-mapped IPv6 addresses (e.g. ::ffff:192.168.1.1)
        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();
        return remoteIp.ToString();
    }
}
