namespace PortwayApi.Helpers;

/// <summary>
/// Gateway files the file and static surfaces hide even when a scope contains them; key material, credentials and their copies
/// </summary>
public static class FileSecretPaths
{
    private static readonly string[] ReservedDirectories = [".core", ".backups", "environments", "tokens"];

    private static readonly string[] ReservedFiles = [".env", "portway.key", "auth.db", "mcp.db", "metrics.db"];

    /// <summary>
    /// True for a reserved file or folder below the process directory; a scope elsewhere has no gateway files to hide
    /// </summary>
    public static bool IsReserved(string fullPath)
    {
        var root = Path.GetFullPath(Directory.GetCurrentDirectory());
        var path = Path.GetFullPath(fullPath);
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;

        var relative = path[(root.Length + 1)..];
        var separator = relative.IndexOf(Path.DirectorySeparatorChar);
        if (separator >= 0)
            return ReservedDirectories.Contains(relative[..separator], StringComparer.OrdinalIgnoreCase);

        return ReservedFiles.Contains(relative, StringComparer.OrdinalIgnoreCase)
            || relative.StartsWith("auth.db-", StringComparison.OrdinalIgnoreCase);
    }
}
