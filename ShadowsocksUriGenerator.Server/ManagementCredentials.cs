using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Server;

internal sealed record OriginalTransport(bool IsHttps, IPAddress? RemoteAddress, bool IsUnixDomainSocket = false);

internal sealed class ManagementCredentials
{
    private readonly HashSet<IPAddress> _trustedProxies = [];
    private readonly bool _trustUnixSockets;

    public ManagementCredentials(IConfigurationSection section)
    {
        foreach (var proxy in section.GetSection("TrustedProxies").GetChildren())
        {
            if (string.Equals(proxy.Value, "unix", StringComparison.OrdinalIgnoreCase))
                _trustUnixSockets = true;
            else if (IPAddress.TryParse(proxy.Value, out var address))
                _trustedProxies.Add(Normalize(address));
            else
                throw new InvalidOperationException("Management trusted proxies must be IP addresses or 'unix'.");
        }
    }

    public IReadOnlySet<IPAddress> TrustedProxies => _trustedProxies;

    public void UseTrustedProxyForwarding(IApplicationBuilder app)
    {
        app.Use((context, next) =>
        {
            var peer = context.Connection.RemoteIpAddress;
            var isUnixSocket = peer is null && context.Features.Get<IConnectionEndPointFeature>()?.LocalEndPoint is UnixDomainSocketEndPoint;
            context.Features.Set(new OriginalTransport(context.Request.IsHttps, peer, isUnixSocket));
            return next(context);
        });
        if (TrustedProxies.Count == 0 && !_trustUnixSockets)
            return;

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1,
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var proxy in TrustedProxies)
            options.KnownProxies.Add(proxy);

        // ForwardedHeadersMiddleware skips its known-proxy check when the peer IP is null.
        app.UseWhen(context => IsTrustedProxy(context.Features.GetRequiredFeature<OriginalTransport>()), branch =>
        {
            branch.Use((context, next) =>
            {
                // nginx resolves the client IP before sending X-Real-IP.
                var headers = context.Request.Headers;
                var realIp = headers["X-Real-IP"];
                if (realIp.Count == 1 && IPAddress.TryParse(realIp[0], out var address))
                    headers[options.ForwardedForHeaderName] = Normalize(address).ToString();
                return next(context);
            });
            branch.UseForwardedHeaders(options);
        });
    }

    public bool IsSecure(HttpContext context)
    {
        var transport = context.Features.Get<OriginalTransport>();
        return transport is not null && (IsTrustedProxy(transport) ? context.Request.IsHttps : transport.IsHttps);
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

    private bool IsTrustedProxy(OriginalTransport transport) => transport.RemoteAddress is { } address
        ? _trustedProxies.Contains(Normalize(address))
        : transport.IsUnixDomainSocket && _trustUnixSockets;

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
