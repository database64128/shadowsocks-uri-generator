using Microsoft.AspNetCore.Mvc;
using ShadowsocksUriGenerator.OnlineConfig;

namespace ShadowsocksUriGenerator.Server;

internal sealed partial class OnlineConfigEndpoints
{

    /// <summary>
    /// Gets online config using a delivery secret in sing-box outbound config format.
    /// Visit https://sing-box.sagernet.org/ for documentation.
    /// </summary>
    /// <remarks>
    /// Returns the online config document.
    ///
    ///     GET /[secret]/sing-box/outbounds/[delivery_secret]
    ///     {
    ///         "outbounds": [
    ///             {
    ///                 "type": "shadowsocks",
    ///                 "tag": "ServerName",
    ///                 "server": "example.com",
    ///                 "server_port": 8388,
    ///                 "tcp_fast_open": true,
    ///                 "method": "2022-blake3-aes-256-gcm",
    ///                 "password": "z7by/oMFjG7sunqq2q69hlGynqkrgk9bCKoWp29zhgw="
    ///             }
    ///         ]
    ///     }
    ///
    /// </remarks>
    /// <param name="httpContext">The current HTTP request context.</param>
    /// <param name="id">The user's delivery secret, not the numeric user ID.</param>
    /// <param name="tag">Select nodes that contain all tags in this array.</param>
    /// <param name="group">Select nodes from groups in this array.</param>
    /// <param name="groupOwner">Select nodes from groups that belong to users in this array.</param>
    /// <param name="nodeOwner">Select nodes that belong to users in this array.</param>
    /// <param name="supportsTFO">Select nodes with TCP Fast Open enabled (true) or disabled (false). Omit to include both.</param>
    /// <param name="sortByName">Whether to sort nodes by name. Defaults to false, or no sorting.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the request.</param>
    /// <param name="noSelector">
    /// If set to true, the generated outbound config won't include a selector.
    /// By default a selector with all servers is added.
    /// </param>
    /// <param name="selectorTag">The selector's outbound tag. If unspecified, defaults to "default".</param>
    /// <param name="selectorDefault">
    /// The selector's default outbound. Defaults to the first server when unspecified.
    /// If supportsTFO is supplied and the specified outbound is absent from the final results,
    /// the selector falls back to the first remaining server.
    /// </param>
    /// <param name="network">Either "tcp" or "udp". If unspecified, both are enabled.</param>
    /// <param name="uot">Whether to enable UDP-over-TCP.</param>
    /// <param name="multiplex">Whether to enable multiplexing.</param>
    /// <param name="multiplexProtocol">Select a multiplexing protocol.</param>
    /// <param name="multiplexMaxConnections">Max number of connections.</param>
    /// <param name="multiplexMinStreams">Min number of streams.</param>
    /// <param name="multiplexMaxStreams">Max number of streams.</param>
    /// <param name="detour">Select an upstream outbound.</param>
    /// <param name="bindInterface">The network interface to bind to.</param>
    /// <param name="inet4BindAddress">The IPv4 address to bind to.</param>
    /// <param name="inet6BindAddress">The IPv6 address to bind to.</param>
    /// <param name="routingMark">Set a fwmark on sockets.</param>
    /// <param name="reuseAddr">Whether to set SO_REUSEADDR.</param>
    /// <param name="connectTimeout">The connect timeout in Go's duration string format.</param>
    /// <param name="forceTFO">Override TCP Fast Open after filtering. Defaults to each node's setting.</param>
    /// <param name="udpFragment">Whether to enable UDP fragmentation.</param>
    /// <param name="domainStrategy">One of prefer_ipv4 prefer_ipv6 ipv4_only ipv6_only.</param>
    /// <param name="fallbackDelay">Happy Eyeballs fallback delay.</param>
    /// <returns>The online config document in sing-box config format.</returns>
    /// <response code="200">Returns the online config document.</response>
    /// <response code="400">One or more queries contain invalid values.</response>
    /// <response code="404">The delivery secret was not found.</response>
    public async Task<IResult> GetSingBox(
        HttpContext httpContext,
        string id,
        [FromQuery] string[]? tag,
        [FromQuery] string[]? group,
        [FromQuery] string[]? groupOwner,
        [FromQuery] string[]? nodeOwner,
        [FromQuery] string? selectorTag,
        [FromQuery] string? selectorDefault,
        [FromQuery] string? network,
        [FromQuery] string? multiplexProtocol,
        [FromQuery] string? detour,
        [FromQuery] string? bindInterface,
        [FromQuery] string? inet4BindAddress,
        [FromQuery] string? inet6BindAddress,
        [FromQuery] string? connectTimeout,
        [FromQuery] string? domainStrategy,
        [FromQuery] string? fallbackDelay,
        [FromQuery] bool noSelector = false,
        [FromQuery] bool uot = false,
        [FromQuery] bool multiplex = false,
        [FromQuery] int multiplexMaxConnections = 0,
        [FromQuery] int multiplexMinStreams = 0,
        [FromQuery] int multiplexMaxStreams = 0,
        [FromQuery] int routingMark = 0,
        [FromQuery] bool reuseAddr = false,
        [FromQuery] bool? forceTFO = null,
        [FromQuery] bool udpFragment = false,
        [FromQuery] bool? supportsTFO = null,
        [FromQuery] bool sortByName = false,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetUserServersAsync(httpContext, "sing-box", id, tag, group, groupOwner, nodeOwner, supportsTFO, sortByName, cancellationToken);
        if (!lookup.Success)
            return lookup.Error!;
        var username = lookup.Username!;
        var user = lookup.User!;
        var servers = lookup.Servers!;

        var outbounds = servers.Select(x => new SingBoxOutboundConfig(x, network, uot, multiplex, multiplexProtocol, multiplexMaxConnections, multiplexMinStreams, multiplexMaxStreams, detour, bindInterface, inet4BindAddress, inet6BindAddress, routingMark, reuseAddr, connectTimeout, forceTFO, udpFragment, domainStrategy, fallbackDelay));

        if (!noSelector && servers.Any())
        {
            if (supportsTFO.HasValue && selectorDefault is not null && !servers.Any(x => x.Name == selectorDefault))
                selectorDefault = null;
            outbounds = outbounds.Append(new()
            {
                Type = "selector",
                Tag = selectorTag ?? "default",
                Outbounds = servers.Select(x => x.Name),
                Default = selectorDefault ?? servers.First().Name,
            });
        }

        var resp = new SingBoxConfig()
        {
            Outbounds = outbounds,
        };

        return Results.Ok(resp);
    }
}
