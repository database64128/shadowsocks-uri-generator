using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.SSMv1;

/// <summary>
/// Outbound policy for SSMv1 API endpoints.
/// Base URIs set by the administrator through the CLI are exempt and may use plain HTTP on loopback
/// or private networks. Base URIs set by a group owner through the API or the Telegram bot may only
/// reach public HTTPS endpoints, so an owner cannot turn the server into a proxy for internal services (SSRF).
/// </summary>
public static class SSMv1EndpointPolicy
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_pooledConnectionLifetime = TimeSpan.FromMinutes(2);

    private static readonly IPNetwork[] s_blockedIPv4Networks =
    [
        IPNetwork.Parse("0.0.0.0/8"),        // "this" network, unspecified
        IPNetwork.Parse("10.0.0.0/8"),       // private
        IPNetwork.Parse("100.64.0.0/10"),    // carrier-grade NAT
        IPNetwork.Parse("127.0.0.0/8"),      // loopback
        IPNetwork.Parse("169.254.0.0/16"),   // link-local, cloud metadata
        IPNetwork.Parse("172.16.0.0/12"),    // private
        IPNetwork.Parse("192.0.0.0/24"),     // IETF protocol assignments
        IPNetwork.Parse("192.0.2.0/24"),     // documentation
        IPNetwork.Parse("192.88.99.0/24"),   // 6to4 relay anycast
        IPNetwork.Parse("192.168.0.0/16"),   // private
        IPNetwork.Parse("198.18.0.0/15"),    // benchmarking
        IPNetwork.Parse("198.51.100.0/24"),  // documentation
        IPNetwork.Parse("203.0.113.0/24"),   // documentation
        IPNetwork.Parse("224.0.0.0/4"),      // multicast
        IPNetwork.Parse("240.0.0.0/4"),      // reserved, broadcast
    ];

    // Only global unicast (2000::/3) is allowed; these are the non-public carve-outs inside it.
    private static readonly IPNetwork s_ipv6GlobalUnicast = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork s_ipv6SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork[] s_blockedIPv6Networks =
    [
        IPNetwork.Parse("2001::/23"),        // IETF protocol assignments (Teredo, ORCHID, ...)
        IPNetwork.Parse("2001:db8::/32"),    // documentation
        IPNetwork.Parse("3fff::/20"),        // documentation
    ];

    /// <summary>
    /// Validates a base URI set by a group owner through the API or the Telegram bot:
    /// HTTPS only, no userinfo, and no loopback/<c>localhost</c> or literal non-public IP host.
    /// Host names are additionally checked against every resolved address at connect time.
    /// </summary>
    public static bool IsAllowedOwnedBaseUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0 || uri.IsLoopback)
            return false;
        string host = uri.IdnHost.Trim('[', ']').TrimEnd('.');
        if (host.Length == 0 ||
            host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(host, out var address))
            return IsPublicAddress(address);
        return uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6);
    }

    /// <summary>
    /// Returns whether <paramref name="address"/> is a publicly routable unicast address.
    /// Loopback, private, link-local, multicast, unspecified, documentation and other reserved
    /// ranges are rejected for both IPv4 and IPv6, including IPv4 addresses embedded in IPv6.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !Array.Exists(s_blockedIPv4Networks, network => network.Contains(address));

        if (address.AddressFamily != AddressFamily.InterNetworkV6 || !s_ipv6GlobalUnicast.Contains(address))
            return false;
        if (Array.Exists(s_blockedIPv6Networks, network => network.Contains(address)))
            return false;
        if (s_ipv6SixToFour.Contains(address))
        {
            // 2002:AABB:CCDD::/48 tunnels to IPv4 AA.BB.CC.DD.
            Span<byte> bytes = stackalloc byte[16];
            address.TryWriteBytes(bytes, out _);
            return IsPublicAddress(new IPAddress(bytes.Slice(2, 4)));
        }
        return true;
    }

    /// <summary>
    /// Creates the HTTP client used for exempt base URIs set by the administrator.
    /// Plain HTTP and private addresses are allowed, but redirects are never followed.
    /// </summary>
    public static HttpClient CreateAdminHttpClient() =>
        new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = s_pooledConnectionLifetime,
        })
        { Timeout = s_timeout };

    /// <summary>Creates the HTTP client used for base URIs set by a group owner.</summary>
    public static HttpClient CreateOwnedHttpClient() =>
        new(CreateOwnedHttpHandler()) { Timeout = s_timeout };

    /// <summary>
    /// Creates a handler that never follows redirects, never uses a proxy, and resolves the
    /// target itself so every candidate address is validated immediately before connecting.
    /// This closes DNS rebinding and redirect bypasses of <see cref="IsAllowedOwnedBaseUri"/>.
    /// </summary>
    public static SocketsHttpHandler CreateOwnedHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = s_pooledConnectionLifetime,
        ConnectCallback = ConnectToPublicAddressAsync,
    };

    private static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        string host = context.DnsEndPoint.Host.Trim('[', ']');
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken);
        if (addresses.Length == 0 || !Array.TrueForAll(addresses, IsPublicAddress))
            throw new SSMv1ApiException($"SSMv1 endpoint {host} resolves to a non-public address.");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
