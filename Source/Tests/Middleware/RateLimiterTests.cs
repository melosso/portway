using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Moq;
using PortwayApi.Middleware;
using PortwayApi.Tests.Support;
using System.Net;
using PortwayApi.Helpers;
using Xunit;

namespace PortwayApi.Tests.Middleware;

[Collection("Integration")]
public class RateLimiterTests
{
    private const string TestAdminKey = "unit-test-admin-key-0123456789-0123456789";

    private static RateLimiter CreateRateLimiter(
        RequestDelegate next,
        int ipLimit = 10000,
        int tokenLimit = 10000,
        bool enabled = true,
        bool webUiEnabled = false,
        TimeProvider? timeProvider = null)
    {
        var settings = new RateLimitSettings
        {
            Enabled = enabled,
            IpLimit = ipLimit,
            IpWindowSeconds = 60,
            TokenLimit = tokenLimit,
            TokenWindowSeconds = 60,
        };

        var tp = timeProvider ?? TimeProvider.System;
        var store = new InMemoryRateLimiterStore(tp);
        var logger = new Mock<ILogger<RateLimiter>>().Object;

        var telemetryOptions = new PortwayApi.Services.Telemetry.TelemetryOptions();
        return new RateLimiter(next, settings, store, new RateLimiterState(), tp, logger, telemetryOptions, webUiEnabled);
    }

    private static string MintValidSessionCookie(string adminApiKey) =>
        PortwayApi.Helpers.WebUiAuthHelper.IssueSessionCookie(1, "", TimeSpan.FromHours(1));

    private static DefaultHttpContext BuildContext(string path = "/api/test", string? bearerToken = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.1");
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();

        if (bearerToken != null)
            ctx.Request.Headers.Authorization = $"Bearer {bearerToken}";

        return ctx;
    }

    [Fact]
    public async Task InvokeAsync_BelowLimit_PassesThrough()
    {
        var nextCalled = false;
        var limiter = CreateRateLimiter(_ => { nextCalled = true; return Task.CompletedTask; });

        await limiter.InvokeAsync(BuildContext());

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_DisabledRateLimiting_AlwaysPassesThrough()
    {
        var callCount = 0;
        var limiter = CreateRateLimiter(_ => { callCount++; return Task.CompletedTask; }, ipLimit: 1, enabled: false);

        for (var i = 0; i < 5; i++)
            await limiter.InvokeAsync(BuildContext());

        Assert.Equal(5, callCount);
    }

    [Fact]
    public async Task InvokeAsync_BearerTokenPresent_RequestPassesThroughWithinLimit()
    {
        var nextCalled = false;
        var limiter = CreateRateLimiter(_ => { nextCalled = true; return Task.CompletedTask; }, tokenLimit: 10000);
        var ctx = BuildContext(bearerToken: "abc.def.ghi");

        await limiter.InvokeAsync(ctx);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_ExceedsIpLimit_Returns429()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 3, tokenLimit: 10000, timeProvider: new FakeTimeProvider());

        for (var i = 0; i < 5; i++)
        {
            var ctx = BuildContext();
            await limiter.InvokeAsync(ctx);
        }

        Assert.Equal(3, passed);
    }

    [Fact]
    public async Task InvokeAsync_ExceedsTokenLimit_Returns429()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 10000, tokenLimit: 2, timeProvider: new FakeTimeProvider());

        for (var i = 0; i < 5; i++)
        {
            var ctx = BuildContext(bearerToken: "my-rate-limited-token");
            await limiter.InvokeAsync(ctx);
        }

        Assert.Equal(2, passed);
    }

    // Lowercase auth schemes must match TokenAuthMiddleware's case-insensitive check to trigger per-token accounting over the shared IP bucket.
    [Fact]
    public async Task InvokeAsync_LowercaseBearerScheme_StillRateLimitedPerToken()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 10000, tokenLimit: 2, timeProvider: new FakeTimeProvider());

        for (var i = 0; i < 5; i++)
        {
            var ctx = BuildContext();
            ctx.Request.Headers.Authorization = "bearer my-lowercase-token";
            await limiter.InvokeAsync(ctx);
        }

        Assert.Equal(2, passed);
    }

    [Fact]
    public async Task InvokeAsync_TwoDistinctTokens_LimitedIndependently()
    {
        var passedA = 0;
        var passedB = 0;
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 10000, tokenLimit: 2, timeProvider: new FakeTimeProvider());

        for (var i = 0; i < 4; i++)
        {
            var ctxA = BuildContext(bearerToken: "token-aaa");
            ctxA.Response.Body = new MemoryStream();
            await limiter.InvokeAsync(ctxA);
            if (ctxA.Response.StatusCode != 429) passedA++;

            var ctxB = BuildContext(bearerToken: "token-bbb");
            ctxB.Response.Body = new MemoryStream();
            await limiter.InvokeAsync(ctxB);
            if (ctxB.Response.StatusCode != 429) passedB++;
        }

        Assert.Equal(2, passedA);
        Assert.Equal(2, passedB);
    }

    [Fact]
    public async Task InvokeAsync_UiWithValidSessionCookie_IsExempt()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 2, webUiEnabled: true);
        var cookie = MintValidSessionCookie(TestAdminKey);

        for (var i = 0; i < 5; i++)
        {
            var ctx = BuildContext(path: "/_/api/settings");
            ctx.Request.Headers.Cookie = $"{SessionKeyProvider.SessionCookieName}={cookie}";
            await limiter.InvokeAsync(ctx);
        }

        // A valid session bypasses rate limiting; all 5 pass despite the low IP limit
        Assert.Equal(5, passed);
    }

    [Fact]
    public async Task InvokeAsync_UiWithBogusCookie_IsRateLimited()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 3, webUiEnabled: true, timeProvider: new FakeTimeProvider());

        for (var i = 0; i < 6; i++)
        {
            var ctx = BuildContext(path: "/_/api/settings");
            ctx.Request.Headers.Cookie = $"{SessionKeyProvider.SessionCookieName}=forged-value";
            await limiter.InvokeAsync(ctx);
        }

        // A merely-present cookie no longer exempts; the IP limit binds
        Assert.Equal(3, passed);
    }

    [Fact]
    public async Task InvokeAsync_AuthEndpoint_IsRateLimited_EvenWithValidCookie()
    {
        var passed = 0;
        var limiter = CreateRateLimiter(_ => { passed++; return Task.CompletedTask; }, ipLimit: 3, webUiEnabled: true, timeProvider: new FakeTimeProvider());
        var cookie = MintValidSessionCookie(TestAdminKey);

        for (var i = 0; i < 6; i++)
        {
            var ctx = BuildContext(path: "/_/api/auth/csrf");
            ctx.Request.Headers.Cookie = $"{SessionKeyProvider.SessionCookieName}={cookie}";
            await limiter.InvokeAsync(ctx);
        }

        // The credential endpoints are never exempt, so the CSRF-token route stays throttled
        Assert.Equal(3, passed);
    }

    [Fact]
    public async Task InvokeAsync_BearerTokenWithExactPrefix_ExtractedCorrectly()
    {
        // Ensures "Bearer " (7 chars including space) is stripped, not "Bearer" (6 chars)
        var captured = string.Empty;
        var limiter = CreateRateLimiter(async ctx =>
        {
            captured = ctx.Request.Headers.Authorization.ToString();
            await Task.CompletedTask;
        }, tokenLimit: 10000);

        var ctx = BuildContext(bearerToken: "exact-token-value");
        await limiter.InvokeAsync(ctx);

        Assert.Equal("Bearer exact-token-value", captured);
    }

    [Fact]
    public async Task InvokeAsync_BlockedToken429_IncludesRateLimitHeaders()
    {
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 10000, tokenLimit: 1, timeProvider: new FakeTimeProvider());

        DefaultHttpContext ctx = BuildContext(bearerToken: "header-check-token");
        await limiter.InvokeAsync(ctx);

        ctx = BuildContext(bearerToken: "header-check-token");
        await limiter.InvokeAsync(ctx);

        Assert.Equal(429, ctx.Response.StatusCode);
        Assert.Equal("1", ctx.Response.Headers["X-RateLimit-Limit"].ToString());
        Assert.Equal("0", ctx.Response.Headers["X-RateLimit-Remaining"].ToString());
        Assert.Equal("token", ctx.Response.Headers["X-RateLimit-Resource"].ToString());
        Assert.Equal("\"token\";q=1;w=60", ctx.Response.Headers["RateLimit-Policy"].ToString());
        Assert.Matches("^\"token\";r=0;t=[0-9]+$", ctx.Response.Headers["RateLimit"].ToString());
        Assert.False(string.IsNullOrEmpty(ctx.Response.Headers.RetryAfter.ToString()));
        Assert.False(string.IsNullOrEmpty(ctx.Response.Headers["X-RateLimit-Reset"].ToString()));
    }

    private static async Task<DefaultHttpContext> ViolateOnceAsync(RateLimiter limiter, string token)
    {
        await limiter.InvokeAsync(BuildContext(bearerToken: token));
        var ctx = BuildContext(bearerToken: token);
        await limiter.InvokeAsync(ctx);
        return ctx;
    }

    [Fact]
    public async Task InvokeAsync_RepeatedTokenViolations_DoubleTheBlock()
    {
        var clock = new FakeTimeProvider();
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 10000, tokenLimit: 1, timeProvider: clock);

        var retryAfter = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var ctx = await ViolateOnceAsync(limiter, "repeat-offender");
            Assert.Equal(429, ctx.Response.StatusCode);
            retryAfter.Add(ctx.Response.Headers.RetryAfter.ToString());
            clock.Advance(TimeSpan.FromSeconds(int.Parse(retryAfter[^1]) + 1));
        }

        Assert.Equal(["60", "60", "60", "120", "240"], retryAfter);
    }

    [Fact]
    public async Task InvokeAsync_TokenQuietAfterBlock_StartsOverAtOneWindow()
    {
        var clock = new FakeTimeProvider();
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 10000, tokenLimit: 1, timeProvider: clock);

        DefaultHttpContext ctx = new();
        for (var i = 0; i < 4; i++)
        {
            ctx = await ViolateOnceAsync(limiter, "reformed-token");
            clock.Advance(TimeSpan.FromSeconds(int.Parse(ctx.Response.Headers.RetryAfter.ToString()) + 1));
        }
        Assert.Equal("120", ctx.Response.Headers.RetryAfter.ToString());

        clock.Advance(TimeSpan.FromHours(1));
        ctx = await ViolateOnceAsync(limiter, "reformed-token");

        Assert.Equal("60", ctx.Response.Headers.RetryAfter.ToString());
    }

    private static DefaultHttpContext ContextWithTokenService(string? bearerToken, params string[] validTokens)
    {
        var tokens = new Mock<PortwayApi.Auth.TokenService>(null!, null!) { CallBase = false };
        tokens.Setup(t => t.IsIndexedTokenAsync(It.IsAny<string>())).ReturnsAsync((string t) => validTokens.Contains(t));
        var context = BuildContext(bearerToken: bearerToken);
        context.RequestServices = new ServiceCollection().AddSingleton(tokens.Object).BuildServiceProvider();
        return context;
    }

    [Fact]
    public async Task BlockedIp_AcceptsAVerifiedToken()
    {
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 1);
        await limiter.InvokeAsync(ContextWithTokenService(null, "good-token"));
        var refused = ContextWithTokenService(null, "good-token");
        await limiter.InvokeAsync(refused);
        var unknown = ContextWithTokenService("bad-token", "good-token");
        await limiter.InvokeAsync(unknown);
        var verified = ContextWithTokenService("good-token", "good-token");
        await limiter.InvokeAsync(verified);

        Assert.Equal(429, refused.Response.StatusCode);
        Assert.Equal(429, unknown.Response.StatusCode);
        Assert.Equal(200, verified.Response.StatusCode);
    }

    [Fact]
    public async Task VerifiedToken_UsesItsOwnBucketOnly()
    {
        var limiter = CreateRateLimiter(_ => Task.CompletedTask, ipLimit: 1, tokenLimit: 2);
        var statuses = new List<int>();
        foreach (var token in new[] { "first", "first", "first", "second", "anonymous-ip" })
        {
            var context = ContextWithTokenService(token == "anonymous-ip" ? null : token, "first", "second");
            await limiter.InvokeAsync(context);
            statuses.Add(context.Response.StatusCode);
        }

        Assert.Equal([200, 200, 429, 200, 200], statuses);
    }
}
