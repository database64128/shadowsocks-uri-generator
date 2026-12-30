using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Describes the socket peer before forwarded headers are applied. An IPv4-mapped IPv6 address is stored as IPv4.</summary>
internal sealed record OriginalTransport(
    bool IsHttps, IPAddress? RemoteAddress, bool IsUnixDomainSocket = false, bool HasForwardingHeaders = false)
{
    public IPAddress? RemoteAddress { get; } = RemoteAddress is null ? null : Normalize(RemoteAddress);

    public static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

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
                _trustedProxies.Add(OriginalTransport.Normalize(address));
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
            var hasForwardingHeaders = context.Request.Headers.Keys.Any(name => name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase));
            context.Features.Set(new OriginalTransport(context.Request.IsHttps, peer, isUnixSocket, hasForwardingHeaders));
            return next(context);
        });
        if (TrustedProxies.Count == 0 && !_trustUnixSockets)
            return;

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedPrefix,
            ForwardLimit = 1,
        };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var proxy in TrustedProxies)
            options.KnownProxies.Add(proxy);

        // ForwardedHeadersMiddleware skips its known-proxy check when the peer IP is null.
        app.UseWhen(context => IsTrustedProxy(context.Features.GetRequiredFeature<OriginalTransport>()), branch =>
        {
            branch.UseForwardedHeaders(options);
            branch.Use((context, next) =>
            {
                // OpenAPI appends PathBase verbatim to the server URL.
                if (context.Request.PathBase.Value is { } prefix && prefix.EndsWith('/'))
                    context.Request.PathBase = new PathString(prefix.TrimEnd('/'));
                return next(context);
            });
        });
    }

    public bool IsSecure(HttpContext context)
    {
        var transport = context.Features.Get<OriginalTransport>();
        return transport is not null && (IsTrustedProxy(transport) ? context.Request.IsHttps : transport.IsHttps);
    }

    public string? GetBearerToken(HttpContext context) => IsSecure(context) ? ReadBearerToken(context) : null;

    /// <summary>Reads a well-formed bearer token without checking the transport, which is up to the caller.</summary>
    public static string? ReadBearerToken(HttpContext context)
    {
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

    /// <summary>Resolves the user that the request's management token belongs to and records them for request logging.</summary>
    public async Task<OwnedUser?> AuthenticateAsync(HttpContext context, OwnedResourceDatabase database)
    {
        if (GetTokenHash(context) is not { } hash || await database.ResolveBearerAsync(hash, context.RequestAborted) is not { } user)
            return null;
        RequestLogContext.SetActor(context, user.Id, user.Name);
        return user;
    }

    private bool IsTrustedProxy(OriginalTransport transport) => transport.RemoteAddress is { } address
        ? _trustedProxies.Contains(address)
        : transport.IsUnixDomainSocket && _trustUnixSockets;
}
