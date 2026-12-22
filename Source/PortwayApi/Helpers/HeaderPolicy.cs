using System.Collections.Frozen;

namespace PortwayApi.Helpers;

/// <summary>
/// Header names stripped from client requests or reserved from configuration
/// </summary>
public static class HeaderPolicy
{
    /// <summary>
    /// Hop-by-hop, forwarding, Content-Length and conditional headers stripped from client requests before proxying; the gateway evaluates conditional headers against its own ETags
    /// </summary>
    public static readonly FrozenSet<string> StrippedFromClient = new[]
    {
        "Host", "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailers", "Transfer-Encoding", "Upgrade",
        "X-Forwarded-For", "X-Forwarded-Host", "X-Forwarded-Proto", "X-Forwarded-Port",
        "X-Real-IP", "X-Original-For", "Forwarded",
        "Content-Length", "If-Match", "If-None-Match",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Hop-by-hop, framing and backend-identifying headers removed from upstream responses; Kestrel sets response framing
    /// </summary>
    public static readonly FrozenSet<string> StrippedFromUpstream = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Content-Length", "Content-Encoding", "Server", "X-Powered-By", "X-AspNet-Version", "X-AspNetMvc-Version",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> Reserved = new[]
    {
        "Authorization", "Cookie", "Expect", "Origin", "Accept", "Accept-Encoding", "If-None-Match", "If-Match",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] SensitivePatterns =
        ["password", "secret", "token", "key", "auth", "credential", "signature", "hmac", "bearer", "value", "clientsecret"];

    public static bool IsSensitiveName(string name) =>
        SensitivePatterns.Any(p => name.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// RFC 9110 token characters, ASCII only
    /// </summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    /// <summary>
    /// True for names a tenancy header cannot use
    /// </summary>
    public static bool IsReserved(string name) =>
        StrippedFromClient.Contains(name)
        || Reserved.Contains(name)
        || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase);
}
