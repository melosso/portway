namespace PortwayApi.Helpers;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Linq;
using Serilog;

public class UrlValidator
{
    private readonly List<string> _allowedHosts;
    private readonly List<BlockedRange> _blockedRanges;
    private readonly ConcurrentDictionary<string, Regex> _regexCache = new();

    public UrlValidator(string configPath)
    {
        EnsureConfigFileExists(configPath);

        var config = JsonSerializer.Deserialize<HostConfig>(
            File.ReadAllText(configPath),
            SharedJsonOptions.CaseInsensitive
        );

        if (config == null)
        {
            throw new InvalidOperationException("Configuration could not be loaded.");
        }

        // Prioritize hosts from configuration
        _allowedHosts = config.AllowedHosts?.Count > 0
            ? config.AllowedHosts
            : new List<string>
            {
                "localhost",
                "127.0.0.1"
            };

        // Only add discovered hosts if no hosts are specified in config
        if (_allowedHosts.Count <= 2) // default localhost hosts
        {
            _allowedHosts = _allowedHosts.Concat(DiscoverAllowedHosts())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        _blockedRanges = (config.BlockedIpRanges?.Count > 0
            ? config.BlockedIpRanges
            : new List<string>
            {
                "10.0.0.0/8",
                "172.16.0.0/12",
                "192.168.0.0/16",
                "169.254.0.0/16",
                // IPv6 private and link-local ranges; loopback stays reachable to mirror the IPv4 policy for local proxy targets
                "fc00::/7",
                "fe80::/10"
            }).Select(ParseRange).ToList();

        Log.Information("Network traffic allowed for hosts: {Hosts}",
            string.Join(", ", _allowedHosts));
    }

    /// <summary>
    /// Discovers allowed hosts based on the local machine name and network interfaces
    /// </summary>
    private List<string> DiscoverAllowedHosts()
    {
        var discoveredHosts = new HashSet<string>();

        try
        {
            // Get local machine name
            discoveredHosts.Add(Environment.MachineName.ToLowerInvariant());

            // Get all network interfaces and their DNS addresses
            var networkInterfaces = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces();
            foreach (var network in networkInterfaces)
            {
                // Skip loopback and non-operational interfaces
                if (network.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                    continue;

                // Get IP properties
                var ipProperties = network.GetIPProperties();

                // Add unicast addresses
                foreach (var unicast in ipProperties.UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        // Add IP address
                        discoveredHosts.Add(unicast.Address.ToString());

                        // Try to get hostname for the IP
                        try
                        {
                            var hostEntry = Dns.GetHostEntry(unicast.Address);
                            if (!string.IsNullOrEmpty(hostEntry.HostName))
                            {
                                discoveredHosts.Add(hostEntry.HostName.ToLowerInvariant());
                            }
                        }
                        catch
                        {
                            // Ignore DNS resolution errors
                            Log.Warning("Failed to resolve hostname for IP: {Ip}", unicast.Address);
                        }
                    }
                }
            }

            // Add any configured domain if available
            var configuredDomain = GetConfiguredDomain();
            if (!string.IsNullOrEmpty(configuredDomain))
            {
                discoveredHosts.Add(configuredDomain.ToLowerInvariant());
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error discovering allowed hosts");
        }

        return discoveredHosts.ToList();
    }

    private string GetConfiguredDomain()
    {
        try
        {
            var envDomain = Environment.GetEnvironmentVariable("ASPNETCORE_DOMAIN");
            if (!string.IsNullOrEmpty(envDomain))
                return envDomain;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error getting configured domain");
        }

        return string.Empty;
    }

    /// <summary>  
    /// Validates if the given URL is safe to access
    /// </summary>
    public virtual bool IsUrlSafe(string url)
    {
        try
        {
            var uri = new Uri(url);
            string host = uri.Host.Split(':')[0];

            Log.Debug("Validating URL: {Url}", UrlRedaction.Redact(url));
            Log.Debug("Host to validate: {Host}", host);

            // blockedIpRanges applies at connection
            bool isHostAllowed = _allowedHosts.Any(allowed =>
                string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase) ||
                MatchHostPattern(host, allowed));

            if (!isHostAllowed)
            {
                Log.Warning("Host {Host} is NOT in allowed hosts", host);
                Log.Warning("Allowed Hosts: {AllowedHosts}",
                    string.Join(", ", _allowedHosts));
                return false;
            }

            // Direct connections are validated in ConnectAsync; proxied connections are validated here
            if (HttpClient.DefaultProxy.GetProxy(uri) is null)
                return true;

            var addresses = Dns.GetHostAddresses(host);
            Log.Debug("Resolved Addresses: {Addresses}",
                string.Join(", ", addresses.Select(a => a.ToString())));

            // Track blocked IPs for detailed logging
            var blockedIps = new List<string>();
            bool anyIpBlocked = addresses.Any(ip =>
            {
                bool isBlocked = _blockedRanges.Any(range =>
                {
                    bool inRange = IsIpInRange(ip, range);
                    if (inRange)
                    {
                        blockedIps.Add($"{ip} in range {range}");
                    }
                    return inRange;
                });
                return isBlocked;
            });

            if (anyIpBlocked)
            {
                Log.Warning("Host {Host} blocked due to IP restrictions", host);
                Log.Warning("Blocked IP Details: {BlockedIpDetails}",
                    string.Join(", ", blockedIps));
                return false;
            }

            Log.Debug("URL {Url} validated successfully", UrlRedaction.Redact(url));
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "URL Validation Error for {Url}", UrlRedaction.Redact(url));
            return false;
        }
    }

    /// <summary>
    /// ConnectCallback for proxy traffic; resolves once, rejects blocked addresses, connects to the validated addresses
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endPoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endPoint.Host, cancellationToken);

        // Proxy hosts may be in a blocked range; IsUrlSafe validates proxied targets
        var proxy = context.InitialRequestMessage.RequestUri is { } target ? HttpClient.DefaultProxy.GetProxy(target) : null;
        var dialsProxy = proxy is not null && string.Equals(proxy.IdnHost, endPoint.Host, StringComparison.OrdinalIgnoreCase);

        if (!dialsProxy && addresses.FirstOrDefault(ip => !IsIpAllowed(ip)) is { } blocked)
            throw new UnauthorizedAccessException($"Connection to {endPoint.Host} ({blocked}) is blocked by the network access policy");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, endPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Returns true if the given remote IP is loopback or matches one of the allowed hosts. Used to restrict the administration UI to the local network
    /// </summary>
    public virtual bool IsClientIpAllowed(IPAddress ip)
    {
        // Map IPv4-in-IPv6 (::ffff:x.x.x.x) back to plain IPv4 before comparing
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip)) return true;

        var ipStr = ip.ToString();
        return _allowedHosts.Any(h => string.Equals(h, ipStr, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Creates a default configuration file if one is not already present at configPath
    /// </summary>
    private void EnsureConfigFileExists(string configPath)
    {
        if (!File.Exists(configPath))
        {
            Log.Warning("Configuration file not found at {ConfigPath}. Creating default.", configPath);
            var directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(configPath, JsonSerializer.Serialize(new HostConfig()));
        }
    }

    /// <summary>
    /// Matches host against a wildcard pattern
    /// </summary>
    private bool MatchHostPattern(string host, string pattern)
    {
        var regex = _regexCache.GetOrAdd(pattern, p => new Regex(
            "^" + Regex.Escape(p).Replace(@"\*", "[^.]*") + "$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase));
        return regex.IsMatch(host);
    }

    /// <summary>
    /// Checks whether the IP falls outside all blocked ranges
    /// </summary>
    private bool IsIpAllowed(IPAddress ip)
    {
        // Check against blocked ranges with detailed logging
        var blockedBy = _blockedRanges
            .Where(range => IsIpInRange(ip, range))
            .ToList();

        if (blockedBy.Any())
        {
            Log.Warning("IP {IpAddress} is blocked by the following ranges: {BlockedRanges}",
                ip, string.Join(", ", blockedBy));
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks if the given IP address is within the specified CIDR range
    /// </summary>
    private static bool IsIpInRange(IPAddress ip, BlockedRange range)
    {
        // Unwrap IPv4-mapped IPv6 so a mapped address is checked against the IPv4 rules
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        return range.Network.Contains(ip);
    }

    private static BlockedRange ParseRange(string text)
    {
        var parts = (text ?? "").Trim().Split('/');
        if (parts.Length <= 2 && IPAddress.TryParse(parts[0], out var address))
        {
            var bits = address.GetAddressBytes().Length * 8;
            var prefix = bits;
            if (parts.Length == 1 || (int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out prefix) && prefix <= bits))
            {
                if (address.IsIPv4MappedToIPv6 && prefix >= 96)
                {
                    address = address.MapToIPv4();
                    prefix -= 96;
                }

                var bytes = address.GetAddressBytes();
                for (var bit = prefix; bit < bytes.Length * 8; bit++)
                    bytes[bit / 8] &= (byte)~(0x80 >> (bit % 8));
                return new BlockedRange(text!.Trim(), new System.Net.IPNetwork(new IPAddress(bytes), prefix));
            }
        }

        throw new InvalidOperationException($"Invalid blockedIpRanges entry '{text}' in network-access-policy.json. Use CIDR notation such as 10.0.0.0/8");
    }

    private sealed record BlockedRange(string Text, System.Net.IPNetwork Network)
    {
        public override string ToString() => Text;
    }

    private class HostConfig
    {
        public List<string>? AllowedHosts { get; set; }
        public List<string>? BlockedIpRanges { get; set; }
    }
}