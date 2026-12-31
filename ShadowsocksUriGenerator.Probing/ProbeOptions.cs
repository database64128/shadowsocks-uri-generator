using Microsoft.Extensions.Configuration;
using Shadowsocks.Protocol;
using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Probing;

internal sealed record ProbeOptions(
    string Name,
    ApiEndpoint APIBaseUrl,
    string APIToken,
    TimeSpan Interval,
    TimeSpan Jitter,
    TimeSpan Timeout,
    ShadowsocksAddress DNSEndpoint,
    int Concurrency,
    bool IPv4,
    bool IPv6,
    uint Fwmark)
{
    public override string ToString() => Name;

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(Name), nameof(APIBaseUrl), nameof(APIToken), nameof(Interval), nameof(Jitter), nameof(Timeout),
        nameof(DNSEndpoint), nameof(Concurrency), nameof(IPv4), nameof(IPv6), nameof(Fwmark),
    };

    public static ProbeOptions[] Load(IConfiguration configuration)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        List<ProbeOptions> probes = [];
        foreach (var section in configuration.GetSection("Probes").GetChildren())
        {
            InvalidDataException Invalid(string field) => new($"Invalid or missing {field} in Probes[{probes.Count}].");

            if (section.Key != probes.Count.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("Probes must be an array.");
            if (section.GetChildren().Any(field => !Fields.Contains(field.Key) || field.Value is null || field.GetChildren().Any()))
                throw new InvalidDataException($"Unknown or invalid setting in Probes[{probes.Count}].");
            string? name = section[nameof(Name)];
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name))
                throw new InvalidDataException("Each probe must have a nonempty, unique Name.");
            string? token = section[nameof(APIToken)];
            if (token is null || !IsValidToken(token))
                throw Invalid(nameof(APIToken));
            if (ApiEndpoint.Parse(section[nameof(APIBaseUrl)] ?? "") is not { } api)
                throw Invalid(nameof(APIBaseUrl));

            TimeSpan Duration(string key, string? fallback = null)
            {
                string? value = section[key] ?? fallback;
                if (value is null || !value.Contains(':') || !TimeSpan.TryParseExact(value, "c", CultureInfo.InvariantCulture, out var duration))
                    throw Invalid(key);
                return duration;
            }

            var interval = Duration(nameof(Interval));
            if (interval < TimeSpan.FromMinutes(1))
                throw Invalid(nameof(Interval));
            var jitter = Duration(nameof(Jitter), "00:00:00");
            if (jitter < TimeSpan.Zero || jitter > interval)
                throw Invalid(nameof(Jitter));
            var timeout = Duration(nameof(Timeout));
            if (timeout.TotalSeconds is < 1 or > 60)
                throw Invalid(nameof(Timeout));
            if (!int.TryParse(section[nameof(Concurrency)] ?? "32", NumberStyles.None, CultureInfo.InvariantCulture, out int concurrency)
                || concurrency is < 1 or > 256)
                throw Invalid(nameof(Concurrency));
            if (!bool.TryParse(section[nameof(IPv4)], out bool ipv4) || !bool.TryParse(section[nameof(IPv6)], out bool ipv6) || !ipv4 && !ipv6)
                throw Invalid("IPv4/IPv6");
            if (!uint.TryParse(section[nameof(Fwmark)] ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out uint mark))
                throw Invalid(nameof(Fwmark));
            if (mark != 0 && !OperatingSystem.IsLinux() && !OperatingSystem.IsFreeBSD())
                throw new InvalidDataException("Nonzero Fwmark requires Linux or FreeBSD.");
            if (ParseDestination(section[nameof(DNSEndpoint)] ?? "") is not { } destination)
                throw Invalid(nameof(DNSEndpoint));

            probes.Add(new(name, api, token, interval, jitter, timeout, destination, concurrency, ipv4, ipv6, mark));
        }
        if (probes.Count == 0)
            throw new InvalidDataException("Configure at least one entry in Probes.");
        return [.. probes];
    }

    // The server accepts only the canonical, unpadded base64url encoding of 32 bytes.
    internal static bool IsValidToken(string token)
    {
        Span<byte> bytes = stackalloc byte[32];
        Span<char> canonical = stackalloc char[43];
        if (token.Length != canonical.Length ||
            Base64Url.DecodeFromChars(token, bytes, out int consumed, out int written) != OperationStatus.Done ||
            consumed != token.Length || written != bytes.Length)
            return false;
        Base64Url.EncodeToChars(bytes, canonical);
        return token.AsSpan().SequenceEqual(canonical);
    }

    private static ShadowsocksAddress? ParseDestination(string value)
    {
        int separator = value.LastIndexOf(':');
        if (separator <= 0 || !ushort.TryParse(value.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
            return null;
        string host = value[..separator];
        if (host.StartsWith('[') && host.EndsWith(']') && IPAddress.TryParse(host[1..^1], out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
            return new ShadowsocksAddress(ip, port);
        if (Uri.CheckHostName(host) is not (UriHostNameType.Dns or UriHostNameType.IPv4) || System.Text.Encoding.UTF8.GetByteCount(host) > 255)
            return null;
        return new ShadowsocksAddress(host, port);
    }
}

internal sealed record ApiEndpoint(Uri BaseAddress, UnixDomainSocketEndPoint? Socket = null)
{
    public static ApiEndpoint? Parse(string value)
    {
        // Recognize Kestrel's syntax before Uri interprets "unix" as a host.
        foreach (string prefix in new[] { "http://unix:", "unix://", "unix:" })
        {
            if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            string path = value[prefix.Length..];
            if (!path.StartsWith('/') || path.Length == 1 || path.Contains('\0'))
                return null;
            // A drive letter in /C:/... is part of the socket path, not the API prefix separator.
            bool drive = path.Length >= 4 && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] is '/' or '\\';
            int separator = path.IndexOf(":/", drive ? 3 : 0, StringComparison.Ordinal);
            string basePath = "/";
            if (separator >= 0)
            {
                basePath = path[(separator + 1)..].TrimEnd('/') + "/";
                path = path[..separator];
                if (path.Length <= 1 || basePath.Contains('?') || basePath.Contains('#'))
                    return null;
            }
            if (OperatingSystem.IsWindows() && Path.IsPathFullyQualified(path[1..]))
                path = path[1..];
            try
            {
                return new(new Uri("http://localhost" + basePath), new UnixDomainSocketEndPoint(path));
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                return null;
            }
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.Port <= 0 || !(uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp &&
                (uri.Host == "localhost" || IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address))))
            return null;
        return new(new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"));
    }
}
