using System.Net;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

public sealed record OriginalTransport(bool IsHttps, IPAddress? RemoteAddress);

public sealed class ManagementCredentials
{
    private readonly HashSet<IPAddress> _trustedProxies = [];

    public ManagementCredentials(IConfigurationSection section)
    {
        if (section["Enabled"] is not null || section.GetSection("Tokens").GetChildren().Any())
            throw new InvalidOperationException("Management:Enabled and Management:Tokens are no longer supported. Import token hashes into SQLite and remove these configuration entries; see the owner management documentation.");
        foreach (var proxy in section.GetSection("TrustedProxies").GetChildren())
        {
            if (!IPAddress.TryParse(proxy.Value, out var address))
                throw new InvalidOperationException("Management trusted proxies must be IP addresses.");
            _trustedProxies.Add(Normalize(address));
        }
    }

    public string? GetTokenHash(HttpContext context)
    {
        var transport = context.Features.Get<OriginalTransport>();
        if (transport is null || (!transport.IsHttps && (!context.Request.IsHttps || transport.RemoteAddress is null || !_trustedProxies.Contains(Normalize(transport.RemoteAddress)))))
            return null;
        var authorization = context.Request.Headers.Authorization;
        if (authorization.Count != 1 || authorization[0] is not string header || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        return ManagementToken.HashBearer(header[7..]);
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
