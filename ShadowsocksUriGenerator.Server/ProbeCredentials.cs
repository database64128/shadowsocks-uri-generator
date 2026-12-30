using ShadowsocksUriGenerator.Storage;
using System.Net;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Authenticates probe tokens. Unlike management clients, a probe on the same host may connect without TLS.</summary>
internal sealed class ProbeCredentials(ManagementCredentials management, ProbeDatabase database)
{
    public bool IsSecure(HttpContext context) => management.IsSecure(context)
        // A local reverse proxy looks like a local client, so any forwarding header rules out a direct connection.
        || context.Features.Get<OriginalTransport>() is { HasForwardingHeaders: false } transport
            && (transport.IsUnixDomainSocket || transport.RemoteAddress is { } address && IPAddress.IsLoopback(address));

    public async Task<(ProbeIdentity Probe, string TokenHash)?> AuthenticateAsync(HttpContext context)
    {
        if (!IsSecure(context) || ManagementCredentials.ReadBearerToken(context) is not { } token)
            return null;
        string hash = ManagementToken.HashBearer(token)!;
        if (await database.ResolveTokenAsync(hash, context.RequestAborted) is not { } probe)
            return null;
        RequestLogContext.SetActor(context, probe.OwnerUserId, probe.Owner);
        return (probe, hash);
    }
}
