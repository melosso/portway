using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using PortwayApi.Classes;
using System.Security.Cryptography;

namespace PortwayApi.Auth;

/// <summary>
/// Service to perform environment-specific authentication validation
/// </summary>
public sealed class EnvironmentAuthService
{
    private readonly Serilog.ILogger _logger;

    public EnvironmentAuthService(Serilog.ILogger logger)
    {
        _logger = logger;
    }


    /// <summary>
    /// Validates a request against the environment authentication settings
    /// </summary>
    public const string MatchedMethodKey = "Portway.EnvironmentAuthMethod";

    public Task<bool> ValidateAsync(HttpContext context, AuthenticationSettings settings) =>
        ValidateAsync(context, settings, static template => Task.FromResult(template));

    public async Task<bool> ValidateAsync(HttpContext context, AuthenticationSettings settings, Func<string, Task<string>> resolve)
    {
        // Auth disabled: nothing to enforce, let the global token path decide
        if (!settings.Enabled)
            return true;

        // Enabled but no methods configured is a misconfiguration; deny rather than open the environment
        if (settings.Methods == null || settings.Methods.Count == 0)
        {
            _logger.Warning("Environment authentication is enabled but no methods are configured; denying");
            return false;
        }

        Helpers.SecretResolutionException? unresolved = null;
        foreach (var configured in settings.Methods)
        {
            try
            {
                var method = await ResolveAsync(configured, resolve);
                bool success = method.Type.ToLowerInvariant() switch
                {
                    "apikey" => ValidateApiKey(context, method),
                    "basic" => ValidateBasicAuth(context, method),
                    "bearer" => ValidateBearerToken(context, method),
                    "jwt" => await ValidateJwtTokenAsync(context, method),
                    "hmac" => await ValidateHmacAsync(context, method, signsQuery: false),
                    "hmacv2" => await ValidateHmacAsync(context, method, signsQuery: true),
                    _ => false
                };

                if (success)
                {
                    _logger.Debug("Successfully authenticated using environment method: {Type}", method.Type);

                    context.Items[MatchedMethodKey] = configured;

                    if (method.Type.ToLowerInvariant() is "basic" or "bearer" or "jwt")
                        context.Items[Middleware.TokenAuthMiddleware.AuthorizationAcceptedKey] = true;

                    return true;
                }
            }
            catch (Helpers.SecretResolutionException ex)
            {
                unresolved ??= ex;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Error during environment authentication validation ({Type})", configured.Type);
            }
        }

        if (unresolved is not null)
            throw unresolved;

        return false;
    }

    private static async Task<AuthenticationMethod> ResolveAsync(AuthenticationMethod method, Func<string, Task<string>> resolve)
    {
        if (!Helpers.SecretReference.ContainsReference(method.Value)
            && !Helpers.SecretReference.ContainsReference(method.Secret)
            && !Helpers.SecretReference.ContainsReference(method.ClientSecret))
            return method;

        return new AuthenticationMethod
        {
            Type = method.Type,
            Name = method.Name,
            Value = await resolve(method.Value),
            In = method.In,
            Issuer = method.Issuer,
            Audience = method.Audience,
            Secret = method.Secret is null ? null : await resolve(method.Secret),
            PublicKey = method.PublicKey,
            Algorithm = method.Algorithm,
            ClientId = method.ClientId,
            ClientSecret = method.ClientSecret is null ? null : await resolve(method.ClientSecret),
            IntrospectionEndpoint = method.IntrospectionEndpoint
        };
    }

    private bool ValidateApiKey(HttpContext context, AuthenticationMethod method)
    {
        var location = method.In.ToLowerInvariant();
        if (location == "query")
            _logger.Warning("Environment API key configured in the query string is exposed in logs and history; prefer header or cookie");

        string? value = location switch
        {
            "header" => context.Request.Headers[method.Name],
            "query" => context.Request.Query[method.Name],
            "cookie" => context.Request.Cookies[method.Name],
            _ => null
        };

        if (string.IsNullOrEmpty(value) || string.IsNullOrEmpty(method.Value))
            return false;

        return SecureEquals(value, method.Value);
    }

    // Constant-time compare to avoid leaking secret contents via timing; length may still differ and that is acceptable here
    private static bool SecureEquals(string? a, string? b)
    {
        if (a is null || b is null)
            return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    private bool ValidateBasicAuth(HttpContext context, AuthenticationMethod method)
    {
        var authHeader = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var parameter = authHeader["Basic ".Length..].Trim();
            var credentials = Encoding.UTF8.GetString(Convert.FromBase64String(parameter)).Split(':', 2);

            if (credentials.Length != 2) return false;

            string username = credentials[0];
            string password = credentials[1];

            return !string.IsNullOrEmpty(method.Value) && username == method.Name && SecureEquals(password, method.Value);
        }
        catch
        {
            return false;
        }
    }

    private bool ValidateBearerToken(HttpContext context, AuthenticationMethod method)
    {
        var authHeader = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        var token = authHeader["Bearer ".Length..].Trim();
        return !string.IsNullOrEmpty(method.Value) && SecureEquals(token, method.Value);
    }

    private async Task<bool> ValidateJwtTokenAsync(HttpContext context, AuthenticationMethod method)
    {
        var authHeader = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(authHeader) || !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        var token = authHeader["Bearer ".Length..].Trim();
        var handler = new JwtSecurityTokenHandler();

        try
        {
            var validationParameters = new TokenValidationParameters
            {
                ValidateIssuer = !string.IsNullOrEmpty(method.Issuer),
                ValidIssuer = method.Issuer,
                ValidateAudience = !string.IsNullOrEmpty(method.Audience),
                ValidAudience = method.Audience,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(5)
            };

            if (!string.IsNullOrEmpty(method.Secret))
            {
                validationParameters.ValidateIssuerSigningKey = true;
                validationParameters.IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(method.Secret));
            }
            else if (!string.IsNullOrEmpty(method.PublicKey))
            {
                validationParameters.ValidateIssuerSigningKey = true;
                // Simple PEM handling for RSA public key
                var publicKey = method.PublicKey
                    .Replace("-----BEGIN PUBLIC KEY-----", "")
                    .Replace("-----END PUBLIC KEY-----", "")
                    .Replace("\n", "")
                    .Replace("\r", "")
                    .Trim();

                var rsa = RSA.Create();
                rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
                validationParameters.IssuerSigningKey = new RsaSecurityKey(rsa);
            }
            else
            {
                // No signing key means signatures cannot be verified; refuse rather than trust an unsigned token
                _logger.Warning("JWT environment auth method has no Secret or PublicKey; refusing to accept unsigned tokens");
                return false;
            }

            var result = await handler.ValidateTokenAsync(token, validationParameters);

            if (result.IsValid)
            {
                // Optionally inject claims into the current user
                context.User.AddIdentity(new ClaimsIdentity(result.ClaimsIdentity.Claims, "EnvironmentAuth"));
                return true;
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "JWT validation failed for environment");
        }

        return false;
    }

    private static readonly TimeSpan HmacTolerance = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> SpentSignatures = new(StringComparer.Ordinal);
    private static long _nextSweepTicks;

    private async Task<bool> ValidateHmacAsync(HttpContext context, AuthenticationMethod method, bool signsQuery)
    {
        string? signature = context.Request.Headers[method.Name.Split('|')[0]];
        string? timestamp = context.Request.Headers.TryGetValue("X-Timestamp", out var ts) ? ts.ToString() : null;

        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(timestamp) || string.IsNullOrEmpty(method.Secret))
            return false;

        if (!long.TryParse(timestamp, out long tsSeconds)) return false;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset requestTime;
        try { requestTime = DateTimeOffset.FromUnixTimeSeconds(tsSeconds); }
        catch (ArgumentOutOfRangeException) { return false; }
        if ((now - requestTime).Duration() > HmacTolerance)
            return false;

        try
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, true, 1024, true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;

            var rawData = signsQuery
                ? $"{context.Request.Method}\n{context.Request.Path}{context.Request.QueryString}\n{timestamp}\n{body}"
                : $"{context.Request.Method}{context.Request.Path}{timestamp}{body}";

            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(method.Secret));
            var expectedSignature = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawData))).ToLowerInvariant();

            if (!SecureEquals(signature.ToLowerInvariant(), expectedSignature))
                return false;

            return (!signsQuery && IsRead(context.Request.Method)) || Spend(expectedSignature, requestTime + HmacTolerance, now);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRead(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || method.Equals("QUERY", StringComparison.OrdinalIgnoreCase);

    // accepts each signature once within the timestamp tolerance
    private static bool Spend(string signature, DateTimeOffset expires, DateTimeOffset now)
    {
        var sweepAt = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks >= sweepAt && Interlocked.CompareExchange(ref _nextSweepTicks, now.AddMinutes(1).UtcTicks, sweepAt) == sweepAt)
        {
            foreach (var (key, expiry) in SpentSignatures)
            {
                if (expiry < now)
                    SpentSignatures.TryRemove(key, out _);
            }
        }

        return SpentSignatures.TryAdd(signature, expires);
    }
}
