using ShadowsocksUriGenerator.Storage;
using System.Net;

namespace ShadowsocksUriGenerator.Server;

public sealed record OriginalTransport(bool IsHttps, IPAddress? RemoteAddress);

public sealed class ManagementCredentials
{
    private readonly HashSet<IPAddress> _trustedProxies = [];

    public ManagementCredentials(IConfigurationSection section)
    {
        foreach (var proxy in section.GetSection("TrustedProxies").GetChildren())
        {
            if (!IPAddress.TryParse(proxy.Value, out var address))
                throw new InvalidOperationException("Management trusted proxies must be IP addresses.");
            _trustedProxies.Add(Normalize(address));
        }
    }

    public IReadOnlySet<IPAddress> TrustedProxies => _trustedProxies;

    public bool IsSecure(HttpContext context)
    {
        var transport = context.Features.Get<OriginalTransport>();
        return transport is not null && (transport.IsHttps || (context.Request.IsHttps && transport.RemoteAddress is not null && _trustedProxies.Contains(Normalize(transport.RemoteAddress))));
    }

    public string? GetBearerToken(HttpContext context)
    {
        if (!IsSecure(context))
            return null;
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not string header || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = header[7..];
        return ManagementToken.HashBearer(token) is null ? null : token;
    }

    public string? GetTokenHash(HttpContext context)
    {
        var token = GetBearerToken(context);
        return token is null ? null : ManagementToken.HashBearer(token);
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
