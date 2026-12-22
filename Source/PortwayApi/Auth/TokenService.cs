namespace PortwayApi.Auth;

using PortwayApi.Helpers;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Serilog;

public class TokenService
{
    private readonly AuthDbContext _dbContext;
    private readonly string _tokenFolderPath;
    private readonly ITokenVerificationCache _tokenCache;

    public TokenService(AuthDbContext dbContext, ITokenVerificationCache tokenCache)
    {
        _dbContext = dbContext;
        _tokenCache = tokenCache;
        _tokenFolderPath = Path.Combine(Directory.GetCurrentDirectory(), "tokens");
    }

    /// <summary>
    /// Get the first token ever created (lowest ID) for Free mode restrictions
    /// </summary>
    public async Task<AuthToken?> GetFirstTokenAsync()
    {
        return await _dbContext.Tokens
            .AsNoTracking()
            .Where(AuthToken.Active)
            .OrderBy(t => t.Id)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Generate a new token for a user with optional scopes and expiration
    /// </summary>
    public async Task<string> GenerateTokenAsync(
        string username,
        string allowedScopes = "*",
        string allowedEnvironments = "*",
        string description = "",
        int? expiresInDays = null,
        int? rateLimitRequests = null,
        int? rateLimitWindowSeconds = null,
        string allowedTenants = TenantGrants.Empty,
        CancellationToken ct = default)
    {
        if (!TenantGrants.TryParse(allowedTenants, out var grants, out var tenantError))
            throw new ArgumentException(tenantError, nameof(allowedTenants));

        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var token = RandomNumberGenerator.GetString(chars, 128);

        await StoreTokenAsync(token, username, allowedScopes, allowedEnvironments, description, expiresInDays,
            rateLimitRequests, rateLimitWindowSeconds, TenantGrants.Serialize(grants), ct);
        return token;
    }

    private const int MinSeedTokenLength = 32;

    /// <summary>
    /// Stores a fixed token with full access for demo and non-production instances (Console:SeedToken)
    /// </summary>
    public async Task SeedTokenAsync(string token, string username, CancellationToken ct = default)
    {
        if (token.Length < MinSeedTokenLength || token.Any(char.IsWhiteSpace))
            throw new ArgumentException($"Console:SeedToken must be at least {MinSeedTokenLength} characters without whitespace", nameof(token));

        await StoreTokenAsync(token, username, "*", "*", "Seeded from Console:SeedToken", null, null, null, TenantGrants.Empty, ct);
    }

    private async Task StoreTokenAsync(
        string token,
        string username,
        string allowedScopes,
        string allowedEnvironments,
        string description,
        int? expiresInDays,
        int? rateLimitRequests,
        int? rateLimitWindowSeconds,
        string allowedTenants,
        CancellationToken ct)
    {
        // pbkdf2 hash kept so a rollback to an older release still verifies this token
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        string saltString = Convert.ToBase64String(salt);
        string hashedToken = HashToken(token, salt);

        // Calculate expiration if specified
        DateTime? expiresAt = expiresInDays.HasValue
            ? DateTime.UtcNow.AddDays(expiresInDays.Value)
            : null;

        // Create a new token entry
        var tokenEntry = new AuthToken
        {
            Username = username,
            TokenHash = hashedToken,
            TokenSalt = saltString,
            TokenLookup = TokenVerificationCache.HashToken(token),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = expiresAt,
            AllowedScopes = allowedScopes,
            AllowedEnvironments = allowedEnvironments,
            AllowedTenants = allowedTenants,
            Description = description,
            RateLimitRequests = rateLimitRequests,
            RateLimitWindowSeconds = rateLimitWindowSeconds
        };

        // Add to database
        _dbContext.Tokens.Add(tokenEntry);
        await _dbContext.SaveChangesAsync(ct);

        // Log the token creation in audit trail
        await LogAuditAsync(tokenEntry.Id, username, "Created", null, hashedToken,
            JsonSerializer.Serialize(new
            {
                AllowedScopes = allowedScopes,
                AllowedEnvironments = allowedEnvironments,
                AllowedTenants = allowedTenants,
                Description = description,
                ExpiresAt = expiresAt?.ToString("yyyy-MM-dd HH:mm:ss"),
                RateLimit = rateLimitRequests.HasValue ? $"{rateLimitRequests}/{rateLimitWindowSeconds ?? 60}s" : "default",
                TokenLength = token.Length
            }));

        Log.Information("Created new token (ID: {TokenId}) for user: {Username}", tokenEntry.Id, username);
    }

    /// <summary>
    /// Verify if a token is valid (not revoked or expired). Delegates to GetTokenDetailsByTokenAsync which is cache-backed
    /// </summary>
    public virtual async Task<bool> VerifyTokenAsync(string token) =>
        await GetTokenDetailsByTokenAsync(token) is not null;

    /// <summary>
    /// Verify if a token has access to a specific endpoint. Uses the cache-backed GetTokenDetailsByTokenAsync
    /// </summary>
    public virtual async Task<bool> VerifyTokenForEndpointAsync(string token, string endpointName)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(endpointName))
            return false;

        var tokenDetails = await GetTokenDetailsByTokenAsync(token);
        return tokenDetails?.HasAccessToEndpoint(endpointName) ?? false;
    }

    public virtual async Task<bool> VerifyTokenForEnvironmentAsync(string token, string environment)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(environment))
            return false;

        var tokenDetails = await GetTokenDetailsByTokenAsync(token);
        return tokenDetails?.HasAccessToEnvironment(environment) ?? false;
    }

    /// <summary>
    /// Get token details by token string (for middleware use). Looks the token up by its SHA-256 hash; tokens without one fall back to a PBKDF2 scan once and are then backfilled. Results are cached for 30 seconds and invalidated explicitly on revocation
    /// </summary>
    public virtual async Task<AuthToken?> GetTokenDetailsByTokenAsync(string token)
    {
        var cacheKey = TokenVerificationCache.BuildKey(token);
        var lookup = TokenVerificationCache.HashToken(token);

        if (_tokenCache.TryGet(cacheKey, out var cached))
        {
            Log.Debug("Token cache hit: {Username} (ID: {TokenId})", cached.Username, cached.Id);
            return cached;
        }

        // Short-circuit recently seen invalid tokens so a flood cannot force the legacy PBKDF2 scan per request
        if (_tokenCache.IsKnownMiss(cacheKey))
        {
            Log.Debug("Token negative-cache hit; rejecting known invalid token without rehashing");
            return null;
        }

        var generation = _tokenCache.Generation;

        var active = _dbContext.Tokens
            .AsNoTracking()
            .Where(AuthToken.Active);

        var storedToken = await active.FirstOrDefaultAsync(t => t.TokenLookup == lookup)
            ?? await FindLegacyTokenAsync(active, token);

        if (storedToken is not null)
        {
            Log.Debug("Token verified and cached: {Username} (ID: {TokenId})", storedToken.Username, storedToken.Id);
            await RecordLastUseAsync(storedToken, lookup);
            _tokenCache.Set(cacheKey, storedToken, storedToken.Id, generation);
            return storedToken;
        }

        Log.Warning("Failed token access attempt");

        // Record the miss so repeated probes with this token skip the scan until the short TTL expires
        _tokenCache.SetMiss(cacheKey);

        return null;
    }

    public virtual async Task<bool> IsIndexedTokenAsync(string token)
    {
        var cacheKey = TokenVerificationCache.BuildKey(token);
        if (_tokenCache.TryGet(cacheKey, out _))
            return true;
        if (_tokenCache.IsKnownMiss(cacheKey))
            return false;

        var lookup = TokenVerificationCache.HashToken(token);
        return await _dbContext.Tokens.AsNoTracking().Where(AuthToken.Active).AnyAsync(t => t.TokenLookup == lookup);
    }

    /// <summary>
    /// Matches tokens stored before TokenLookup existed; constant-time PBKDF2 comparison per row
    /// </summary>
    private static async Task<AuthToken?> FindLegacyTokenAsync(IQueryable<AuthToken> active, string token)
    {
        foreach (var storedToken in await active.Where(t => t.TokenLookup == null).ToListAsync())
        {
            byte[] salt = Convert.FromBase64String(storedToken.TokenSalt);
            if (CryptographicOperations.FixedTimeEquals(
                    Convert.FromBase64String(HashToken(token, salt)),
                    Convert.FromBase64String(storedToken.TokenHash)))
                return storedToken;
        }

        return null;
    }

    private static readonly TimeSpan LastUseResolution = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Stores the verification time and backfills TokenLookup; runs only on a cache miss, so at most once per token per cache window
    /// </summary>
    private async Task RecordLastUseAsync(AuthToken token, string lookup)
    {
        var now = DateTime.UtcNow;
        var recent = now - LastUseResolution;
        try
        {
            // concurrent cache misses for one token match no row after the first update and write nothing
            var updated = await _dbContext.Tokens
                .Where(t => t.Id == token.Id && (t.TokenLookup == null || t.LastUsedAt == null || t.LastUsedAt < recent))
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.LastUsedAt, now).SetProperty(t => t.TokenLookup, lookup));
            if (updated == 0) return;
            token.LastUsedAt = now;
            token.TokenLookup = lookup;
        }
        catch (Exception ex)
        {
            // a busy auth.db must not fail the request
            Log.Warning(ex, "Could not record last use of token {TokenId}", token.Id);
        }
    }

    /// <summary>
    /// Hashes a token with PBKDF2-SHA256
    /// </summary>
    private static string HashToken(string token, byte[] salt)
    {
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(token, salt, 10000, HashAlgorithmName.SHA256, 32);
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Writes the token and its usage details to tokens/{username}.txt
    /// </summary>
    public async Task SaveTokenToFileAsync(
        string username,
        string token,
        string allowedScopes = "*",
        string allowedEnvironments = "*",
        DateTime? expiresAt = null,
        string description = "",
        string allowedTenants = TenantGrants.Empty)
    {
        try
        {
            Directory.CreateDirectory(_tokenFolderPath);
            string filePath = Path.Combine(_tokenFolderPath, $"{username}.txt");

            // Create a more informative token file with usage instructions
            var tokenInfo = new
            {
                Username = username,
                Token = token,
                AllowedScopes = allowedScopes,
                AllowedEnvironments = allowedEnvironments,
                AllowedTenants = JsonSerializer.Deserialize<JsonElement>(allowedTenants),
                ExpiresAt = expiresAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "Never",
                CreatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                Usage = "Use this token in the Authorization header as: Bearer <token>"
            };

            var options = SharedJsonOptions.Indented;
            string tokenJson = JsonSerializer.Serialize(tokenInfo, options);
            await File.WriteAllTextAsync(filePath, tokenJson);

            Log.Debug("Token file saved to {FilePath}", filePath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save token file for user {Username}", username);
            throw;
        }
    }

    /// <summary>
    /// Get all active tokens (not revoked and not expired)
    /// </summary>
    public virtual async Task<IEnumerable<AuthToken>> GetActiveTokensAsync()
    {
        return await _dbContext.Tokens
            .AsNoTracking()
            .Where(AuthToken.Active)
            .OrderBy(t => t.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Get all tokens (including expired and revoked)
    /// </summary>
    public virtual async Task<IEnumerable<AuthToken>> GetAllTokensAsync()
    {
        return await _dbContext.Tokens
            .AsNoTracking()
            .OrderBy(t => t.Id)
            .ToListAsync();
    }

    /// <summary>
    /// Returns null if the token can be revoked, or an error message if it is protected. A token is protected when it is the last active token, or the last active token that has full wildcard (*/*)  permissions
    /// </summary>
    public async Task<string?> GetRevokeBlockReasonAsync(int tokenId)
    {
        var active = await _dbContext.Tokens
            .AsNoTracking()
            .Where(AuthToken.Active)
            .ToListAsync();

        var target = active.FirstOrDefault(t => t.Id == tokenId);
        if (target == null) return null; // not found or already archived

        if (active.Count <= 1)
            return "Cannot revoke token";

        var fullPerm = active.Where(t => t.AllowedScopes == "*" && t.AllowedEnvironments == "*").ToList();
        if (fullPerm.Count == 1 && fullPerm[0].Id == tokenId)
            return "Cannot delete token";

        return null;
    }

    /// <summary>
    /// Revoke (soft-delete / archive) a token by ID. Returns false when the token is not found or is protected by the last-token guard
    /// </summary>
    public async Task<bool> RevokeTokenAsync(int tokenId, CancellationToken ct = default)
    {
        // Enforce last-token guard even when called directly (e.g. from CLI)
        var blockReason = await GetRevokeBlockReasonAsync(tokenId);
        if (blockReason != null)
        {
            Log.Warning("Refused to archive token {TokenId}: {Reason}", tokenId, blockReason);
            return false;
        }

        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;

        token.RevokedAt = DateTime.UtcNow;
        await _dbContext.SaveChangesAsync(ct);

        // Immediately invalidate the verification cache so the revoked token is rejected within the 30s TTL window rather than waiting for natural expiry
        _tokenCache.Invalidate(tokenId);

        // Delete the plaintext token file; the DB (hash-only) is the sole record of a revoked token from here on
        try
        {
            string tokenFilePath = Path.Combine(_tokenFolderPath, $"{token.Username}.txt");
            if (File.Exists(tokenFilePath))
            {
                File.Delete(tokenFilePath);
                Log.Information("Deleted token file for revoked token: {Username}", token.Username);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not delete token file for revoked token");
        }

        await LogAuditAsync(token.Id, token.Username, "Revoked", token.TokenHash, null,
            JsonSerializer.Serialize(new { RevokedAt = token.RevokedAt?.ToString("yyyy-MM-dd HH:mm:ss") }));

        Log.Information("Revoked token ID: {TokenId} for user: {Username}", tokenId, token.Username);
        return true;
    }

    /// <summary>
    /// Unarchive (restore) a previously revoked token by ID. Returns false when the token is not found or is not revoked
    /// </summary>
    public async Task<bool> UnarchiveTokenAsync(int tokenId, CancellationToken ct = default)
    {
        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null || token.RevokedAt == null) return false;

        token.RevokedAt = null;
        await _dbContext.SaveChangesAsync(ct);

        await LogAuditAsync(token.Id, token.Username, "Unarchived", null, null,
            JsonSerializer.Serialize(new { RestoredAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss") }));

        Log.Information("Unarchived token ID: {TokenId} for user: {Username}", tokenId, token.Username);
        return true;
    }

    /// <summary>
    /// Set token expiration by ID
    /// </summary>
    public async Task<bool> SetTokenExpirationAsync(int tokenId, DateTime expirationDate, CancellationToken ct = default)
    {
        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;

        token.ExpiresAt = expirationDate;
        await _dbContext.SaveChangesAsync(ct);
        _tokenCache.Invalidate(tokenId);

        return true;
    }

    /// <summary>
    /// True when applying these values to this token would leave no full-access token active
    /// </summary>
    private async Task<bool> WouldRemoveLastFullAccessTokenAsync(int tokenId, string? newScopes, string? newEnvironments)
    {
        var active = await _dbContext.Tokens
            .AsNoTracking()
            .Where(AuthToken.Active)
            .ToListAsync();

        var fullAccess = active.Where(t => t.AllowedScopes == "*" && t.AllowedEnvironments == "*").ToList();
        if (fullAccess.Count != 1 || fullAccess[0].Id != tokenId)
            return false;

        var scopes = newScopes ?? fullAccess[0].AllowedScopes;
        var environments = newEnvironments ?? fullAccess[0].AllowedEnvironments;
        return scopes != "*" || environments != "*";
    }

    /// <summary>
    /// Replaces a token's tenant grants and stores them in canonical form
    /// </summary>
    public async Task<bool> UpdateTokenTenantsAsync(int tokenId, FrozenDictionary<string, FrozenSet<string>> grants, CancellationToken ct = default)
    {
        var token = await _dbContext.Tokens.FindAsync([tokenId], ct);
        if (token == null) return false;
        string old = token.AllowedTenants;
        token.AllowedTenants = TenantGrants.Serialize(grants);
        await _dbContext.SaveChangesAsync(ct);
        _tokenCache.Invalidate(token.Id);
        await LogAuditAsync(token.Id, token.Username, "TenantsUpdated", null, null,
            JsonSerializer.Serialize(new
            {
                OldTenants = old,
                NewTenants = token.AllowedTenants,
                UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }));
        return true;
    }

    public async Task<bool> UpdateTokenEnvironmentsAsync(int tokenId, string environments, CancellationToken ct = default)
    {
        if (await WouldRemoveLastFullAccessTokenAsync(tokenId, newScopes: null, newEnvironments: environments))
        {
            Log.Warning("Refused to narrow environments on token {TokenId}: it is the last full-access token", tokenId);
            return false;
        }

        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;
        string old = token.AllowedEnvironments;
        token.AllowedEnvironments = environments;
        await _dbContext.SaveChangesAsync(ct);
        _tokenCache.Invalidate(tokenId);
        await LogAuditAsync(token.Id, token.Username, "EnvironmentsUpdated", null, null,
            JsonSerializer.Serialize(new
            {
                OldEnvironments = old,
                NewEnvironments = environments,
                UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }));
        return true;
    }

    /// <summary>
    /// Update token scopes by ID
    /// </summary>
    public async Task<bool> UpdateTokenScopesAsync(int tokenId, string scopes, CancellationToken ct = default)
    {
        if (await WouldRemoveLastFullAccessTokenAsync(tokenId, newScopes: scopes, newEnvironments: null))
        {
            Log.Warning("Refused to narrow scopes on token {TokenId}: it is the last full-access token", tokenId);
            return false;
        }

        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;

        string oldScopes = token.AllowedScopes;
        token.AllowedScopes = scopes;
        await _dbContext.SaveChangesAsync(ct);
        _tokenCache.Invalidate(tokenId);

        // Log the token scope update in audit trail
        await LogAuditAsync(token.Id, token.Username, "ScopesUpdated", null, null,
            JsonSerializer.Serialize(new
            {
                OldScopes = oldScopes,
                NewScopes = scopes,
                UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }));

        return true;
    }

    /// <summary>
    /// Update per-token rate limit by ID, null values revert to the global default
    /// </summary>
    public async Task<bool> UpdateTokenRateLimitAsync(int tokenId, int? requests, int? windowSeconds, CancellationToken ct = default)
    {
        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;
        var old = token.RateLimitRequests.HasValue ? $"{token.RateLimitRequests}/{token.RateLimitWindowSeconds}s" : "default";
        token.RateLimitRequests = requests;
        token.RateLimitWindowSeconds = windowSeconds;
        await _dbContext.SaveChangesAsync(ct);

        // Invalidate the verification cache so the middleware picks up the new limit within the TTL
        _tokenCache.Invalidate(tokenId);

        await LogAuditAsync(token.Id, token.Username, "RateLimitUpdated", null, null,
            JsonSerializer.Serialize(new
            {
                OldRateLimit = old,
                NewRateLimit = requests.HasValue ? $"{requests}/{windowSeconds}s" : "default",
                UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }));
        return true;
    }

    /// <summary>
    /// Update token description by ID
    /// </summary>
    public async Task<bool> UpdateTokenDescriptionAsync(int tokenId, string description, CancellationToken ct = default)
    {
        var token = await _dbContext.Tokens.FindAsync(tokenId);
        if (token == null) return false;
        string old = token.Description ?? "";
        token.Description = description;
        await _dbContext.SaveChangesAsync(ct);
        await LogAuditAsync(token.Id, token.Username, "DescriptionUpdated", null, null,
            JsonSerializer.Serialize(new
            {
                OldDescription = old,
                NewDescription = description,
                UpdatedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss")
            }));
        return true;
    }

    /// <summary>
    /// Log audit information for token operations
    /// </summary>
    private async Task LogAuditAsync(int? tokenId, string username, string operation,
        string? oldTokenHash = null, string? newTokenHash = null, string details = "",
        CancellationToken ct = default)
    {
        try
        {
            var auditEntry = new AuthTokenAudit
            {
                TokenId = tokenId,
                Username = username,
                Operation = operation,
                OldTokenHash = oldTokenHash,
                NewTokenHash = newTokenHash,
                Timestamp = DateTime.UtcNow,
                Details = details,
                Source = "PortwayApi",
                IpAddress = null, // Could be enhanced to capture actual IP from HttpContext
                UserAgent = Environment.MachineName + "/" + Environment.UserName
            };

            await _dbContext.TokenAudits.AddAsync(auditEntry, ct);
            await _dbContext.SaveChangesAsync(ct);

            Log.Debug("Audit log created: {Operation} for user {Username}", operation, username);
        }
        catch (Exception ex)
        {
            // Don't throw exceptions from audit logging to avoid disrupting main operations
            Log.Error(ex, "Failed to create audit log for operation {Operation} on user {Username}", operation, username);
        }
    }

    /// <summary>
    /// Get audit log entries for a specific token or user
    /// </summary>
    public async Task<List<AuthTokenAudit>> GetAuditLogAsync(string? username = null, int? tokenId = null, int maxRecords = 100)
    {
        var query = _dbContext.TokenAudits.AsQueryable();

        if (!string.IsNullOrEmpty(username))
        {
            query = query.Where(a => a.Username == username);
        }

        if (tokenId.HasValue)
        {
            query = query.Where(a => a.TokenId == tokenId);
        }

        return await query
            .OrderByDescending(a => a.Timestamp)
            .Take(maxRecords)
            .ToListAsync();
    }

    /// <summary>
    /// Check for recent token operations (useful for detecting rotations)
    /// </summary>
    public async Task<bool> HasRecentTokenActivity(string username, TimeSpan timeSpan)
    {
        var cutoffTime = DateTime.UtcNow - timeSpan;

        return await _dbContext.TokenAudits
            .AnyAsync(a => a.Username == username &&
                          a.Timestamp > cutoffTime &&
                          (a.Operation == "Rotated" || a.Operation == "Created" || a.Operation == "Revoked"));
    }

    /// <summary>
    /// Get the most recent audit entry for a username (useful for detecting recent changes)
    /// </summary>
    public async Task<AuthTokenAudit?> GetLatestAuditEntryAsync(string username)
    {
        return await _dbContext.TokenAudits
            .Where(a => a.Username == username)
            .OrderByDescending(a => a.Timestamp)
            .FirstOrDefaultAsync();
    }
}