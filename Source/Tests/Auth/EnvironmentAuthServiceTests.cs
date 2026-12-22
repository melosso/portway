using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Moq;
using PortwayApi.Auth;
using PortwayApi.Classes;
using Serilog;
using Xunit;

namespace PortwayApi.Tests.Auth;

public class EnvironmentAuthServiceTests
{
    private readonly Mock<ILogger> _loggerMock;
    private readonly EnvironmentAuthService _service;

    public EnvironmentAuthServiceTests()
    {
        _loggerMock = new Mock<ILogger>();
        _service = new EnvironmentAuthService(_loggerMock.Object);
    }

    [Fact]
    public async Task ValidateAsync_ApiKey_Header_Success()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "secret-key";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "ApiKey",
                    Name = "X-API-Key",
                    Value = "secret-key",
                    In = "Header"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_ApiKey_Query_Success()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?key=secret-key");

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "ApiKey",
                    Name = "key",
                    Value = "secret-key",
                    In = "Query"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_BasicAuth_Success()
    {
        // Arrange
        var context = new DefaultHttpContext();
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:password"));
        context.Request.Headers.Authorization = $"Basic {credentials}";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "Basic",
                    Name = "admin",
                    Value = "password"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_BearerToken_Success()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer static-token";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "Bearer",
                    Value = "static-token"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_MultipleMethods_OR_Logic()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "wrong-key";
        context.Request.Headers.Authorization = "Bearer correct-token";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "ApiKey",
                    Name = "X-API-Key",
                    Value = "correct-key"
                },
                new AuthenticationMethod
                {
                    Type = "Bearer",
                    Value = "correct-token"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_Fail_WhenNoMethodsMatch()
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "wrong-key";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "ApiKey",
                    Name = "X-API-Key",
                    Value = "correct-key"
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ValidateAsync_Hmac_Success()
    {
        // Arrange
        var context = new DefaultHttpContext();
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var bodyStr = "{\"test\":true}";

        var stream = new MemoryStream(Encoding.UTF8.GetBytes(bodyStr));
        context.Request.Body = stream;
        context.Request.Method = "POST";
        context.Request.Path = "/api/test";

        var secret = "super-secret-key";
        var rawData = $"{context.Request.Method}{context.Request.Path}{timestamp}{bodyStr}";
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData))).ToLowerInvariant();

        context.Request.Headers["X-Signature"] = signature;
        context.Request.Headers["X-Timestamp"] = timestamp;

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "Hmac",
                    Name = "X-Signature",
                    Secret = secret
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_Hmac_FailsWithOldTimestamp()
    {
        // Arrange
        var context = new DefaultHttpContext();
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds().ToString();
        var bodyStr = "{\"test\":true}";

        var stream = new MemoryStream(Encoding.UTF8.GetBytes(bodyStr));
        context.Request.Body = stream;
        context.Request.Method = "POST";
        context.Request.Path = "/api/test";

        var secret = "super-secret-key";
        var rawData = $"{context.Request.Method}{context.Request.Path}{timestamp}{bodyStr}";
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData))).ToLowerInvariant();

        context.Request.Headers["X-Signature"] = signature;
        context.Request.Headers["X-Timestamp"] = timestamp;

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod
                {
                    Type = "Hmac",
                    Name = "X-Signature",
                    Secret = secret
                }
            }
        };

        // Act
        var result = await _service.ValidateAsync(context, settings);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task ValidateAsync_Disabled_ReturnsTrue()
    {
        var context = new DefaultHttpContext();
        var settings = new AuthenticationSettings { Enabled = false };

        var result = await _service.ValidateAsync(context, settings);

        Assert.True(result);
    }

    [Fact]
    public async Task ValidateAsync_EnabledWithNoMethods_FailsClosed()
    {
        // Enabling auth with an empty method list must deny, not open the environment
        var context = new DefaultHttpContext();
        var settings = new AuthenticationSettings { Enabled = true, Methods = new List<AuthenticationMethod>() };

        var result = await _service.ValidateAsync(context, settings);

        Assert.False(result);
    }

    [Fact]
    public async Task ValidateAsync_ApiKey_WrongValue_ReturnsFalse()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "wrong";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod { Type = "ApiKey", Name = "X-API-Key", Value = "secret-key", In = "Header" }
            }
        };

        var result = await _service.ValidateAsync(context, settings);

        Assert.False(result);
    }

    [Fact]
    public async Task ValidateAsync_Jwt_WithNoKey_RefusesUnsignedToken()
    {
        // A JWT method with neither Secret nor PublicKey must reject rather than trust an unsigned token
        var context = new DefaultHttpContext();
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}")).TrimEnd('=');
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sub\":\"attacker\"}")).TrimEnd('=');
        context.Request.Headers.Authorization = $"Bearer {header}.{payload}.";

        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = new List<AuthenticationMethod>
            {
                new AuthenticationMethod { Type = "JWT" }
            }
        };

        var result = await _service.ValidateAsync(context, settings);

        Assert.False(result);
    }

    private static AuthenticationSettings Single(AuthenticationMethod method) => new() { Enabled = true, Methods = [method] };

    [Theory]
    [InlineData("Basic", "Basic dXNlcjo=")]
    [InlineData("Bearer", "Bearer ")]
    public async Task EnvironmentAuth_EmptyValue_Refused(string type, string header)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = header;

        Assert.False(await _service.ValidateAsync(context, Single(new AuthenticationMethod { Type = type, Name = "user", Value = "" })));
    }

    [Fact]
    public async Task EnvironmentAuth_ResolvesReferenceOfMethodInUse()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "resolved-key";
        var method = new AuthenticationMethod { Type = "ApiKey", Name = "X-API-Key", Value = "${secret:API-KEY}", In = "Header" };

        var result = await _service.ValidateAsync(context, Single(method),
            t => Task.FromResult(t == "${secret:API-KEY}" ? "resolved-key" : t));

        Assert.True(result);
        Assert.Equal("${secret:API-KEY}", method.Value);
    }

    [Fact]
    public async Task EnvironmentAuth_ResolveFailure_Propagates()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "k";
        var method = new AuthenticationMethod { Type = "ApiKey", Name = "X-API-Key", Value = "${secret:NOPE}", In = "Header" };

        await Assert.ThrowsAsync<PortwayApi.Helpers.SecretResolutionException>(() => _service.ValidateAsync(context, Single(method),
            _ => throw new PortwayApi.Helpers.SecretResolutionException(PortwayApi.Helpers.SecretResolution.Fail(PortwayApi.Helpers.SecretFailure.Missing, "NOPE"))));
    }

    [Fact]
    public async Task EnvironmentAuth_UnusedMethodSecret_NotResolved()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "k";
        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods =
            [
                new AuthenticationMethod { Type = "ApiKey", Name = "X-API-Key", Value = "k", In = "Header" },
                new AuthenticationMethod { Type = "Bearer", Name = "b", Value = "${secret:NOPE}" }
            ]
        };

        Assert.True(await _service.ValidateAsync(context, settings,
            t => PortwayApi.Helpers.SecretReference.ContainsReference(t) ? throw new InvalidOperationException("resolved") : Task.FromResult(t)));
    }

    [Fact]
    public async Task EnvironmentAuth_ResolveFailure_LaterMethodStillAuthenticates()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-API-Key"] = "k";
        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods =
            [
                new AuthenticationMethod { Type = "Bearer", Name = "b", Value = "${secret:NOPE}" },
                new AuthenticationMethod { Type = "ApiKey", Name = "X-API-Key", Value = "k", In = "Header" }
            ]
        };

        Assert.True(await _service.ValidateAsync(context, settings,
            _ => throw new PortwayApi.Helpers.SecretResolutionException(PortwayApi.Helpers.SecretResolution.Fail(PortwayApi.Helpers.SecretFailure.Missing, "NOPE"))));
    }

    [Fact]
    public async Task ValidateAsync_HmacV2_AcceptsSignedQuery()
    {
        var context = HmacV2Request("GET", "/api/prod/Orders", "?$top=5", "", "?$top=5");

        Assert.True(await _service.ValidateAsync(context, HmacV2Settings));
    }

    [Fact]
    public async Task ValidateAsync_HmacV2_RejectsChangedQuery()
    {
        var context = HmacV2Request("GET", "/api/prod/Orders", "", "", "?$filter=CustomerId eq 42&$top=1000");

        Assert.False(await _service.ValidateAsync(context, HmacV2Settings));
    }

    [Fact]
    public async Task ValidateAsync_HmacV2_RejectsReusedSignature()
    {
        var first = HmacV2Request("POST", "/api/prod/Orders", "", "{\"id\":1}", "");
        var replay = HmacV2Request("POST", "/api/prod/Orders", "", "{\"id\":1}", "", first.Request.Headers["X-Timestamp"]!);

        Assert.True(await _service.ValidateAsync(first, HmacV2Settings));
        Assert.False(await _service.ValidateAsync(replay, HmacV2Settings));
    }

    [Fact]
    public async Task ValidateAsync_HmacV2_RejectsLegacySignature()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/prod/Orders";
        context.Request.Headers["X-Signature"] = Sign($"GET/api/prod/Orders{timestamp}");
        context.Request.Headers["X-Timestamp"] = timestamp;

        Assert.False(await _service.ValidateAsync(context, HmacV2Settings));
    }

    private const string HmacV2Secret = "super-secret-key";

    private static readonly AuthenticationSettings HmacV2Settings = new()
    {
        Enabled = true,
        Methods = [new AuthenticationMethod { Type = "HMACv2", Name = "X-Signature", Secret = HmacV2Secret }]
    };

    private static string Sign(string data)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(HmacV2Secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
    }

    private static DefaultHttpContext HmacV2Request(string method, string path, string signedQuery, string body, string sentQuery, string? timestamp = null)
    {
        timestamp ??= DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(sentQuery);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.Headers["X-Signature"] = Sign($"{method}\n{path}{signedQuery}\n{timestamp}\n{body}");
        context.Request.Headers["X-Timestamp"] = timestamp;
        return context;
    }

    [Theory]
    [InlineData("POST", false)]
    [InlineData("DELETE", false)]
    [InlineData("GET", true)]
    [InlineData("QUERY", true)]
    public async Task HmacV1_ReplayedSignature_IsAcceptedForReadsOnly(string method, bool accepted)
    {
        var settings = new AuthenticationSettings
        {
            Enabled = true,
            Methods = [new AuthenticationMethod { Type = "Hmac", Name = "X-Signature", Secret = HmacV2Secret }]
        };
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var path = $"/api/500/{Guid.NewGuid():N}";

        DefaultHttpContext Request()
        {
            var context = new DefaultHttpContext();
            context.Request.Method = method;
            context.Request.Path = path;
            context.Request.Body = new MemoryStream("{}"u8.ToArray());
            context.Request.Headers["X-Signature"] = Sign($"{method}{path}{timestamp}{{}}");
            context.Request.Headers["X-Timestamp"] = timestamp;
            return context;
        }

        Assert.True(await _service.ValidateAsync(Request(), settings));
        Assert.Equal(accepted, await _service.ValidateAsync(Request(), settings));
    }
}
