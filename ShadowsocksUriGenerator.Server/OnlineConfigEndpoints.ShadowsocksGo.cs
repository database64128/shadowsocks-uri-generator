using Microsoft.AspNetCore.Mvc;
using ShadowsocksUriGenerator.OnlineConfig;

namespace ShadowsocksUriGenerator.Server;

internal sealed partial class OnlineConfigEndpoints
{

    /// <summary>
    /// Gets online config using a delivery secret in shadowsocks-go client config format.
    /// </summary>
    /// <remarks>
    /// Returns the online config document.
    ///
    ///     GET /[secret]/shadowsocks-go/clients/[delivery_secret]
    ///     {
    ///         "clients": [
    ///             {
    ///                 "name": "ServerName",
    ///                 "endpoint": "[2001:db8:bd63:362c:2071:a0f6:827:ab6a]:20220",
    ///                 "protocol": "2022-blake3-aes-128-gcm",
    ///                 "dialerFwmark": 0,
    ///                 "dialerTrafficClass": 0,
    ///                 "enableTCP": true,
    ///                 "dialerTFO": true,
    ///                 "enableUDP": true,
    ///                 "mtu": 1500,
    ///                 "psk": "qQln3GlVCZi5iJUObJVNCw==",
    ///                 "iPSKs": [
    ///                     "oE/s2z9Q8EWORAB8B3UCxw=="
    ///                 ],
    ///                 "paddingPolicy": ""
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
    /// <param name="paddingPolicy">The padding policy to use for outgoing Shadowsocks traffic.</param>
    /// <param name="supportsTFO">Select nodes with TCP Fast Open enabled (true) or disabled (false). Omit to include both.</param>
    /// <param name="sortByName">Whether to sort nodes by name. Defaults to false, or no sorting.</param>
    /// <param name="cancellationToken">A token that may be used to cancel the request.</param>
    /// <param name="noDirect">
    /// If set to true, the generated clients won't include a direct client.
    /// By default a direct client is added since this is most certainly what the user wants.
    /// </param>
    /// <param name="disableTCP">Whether to disable TCP for servers.</param>
    /// <param name="forceTFO">Override TCP Fast Open after filtering. Defaults to each node's setting and true for the direct client.</param>
    /// <param name="disableUDP">Whether to disable UDP for servers.</param>
    /// <param name="dialerFwmark">Set a fwmark for sockets.</param>
    /// <param name="dialerTrafficClass">Set a traffic class for sockets.</param>
    /// <param name="mtu">The path MTU between client and server. Defaults to 1492 for PPPoE.</param>
    /// <returns>The online config document in shadowsocks-go client config format.</returns>
    /// <response code="200">Returns the online config document.</response>
    /// <response code="400">One or more queries contain invalid values.</response>
    /// <response code="404">The delivery secret was not found.</response>
    public async Task<IResult> GetShadowsocksGo(
        HttpContext httpContext,
        string id,
        [FromQuery] string[]? tag,
        [FromQuery] string[]? group,
        [FromQuery] string[]? groupOwner,
        [FromQuery] string[]? nodeOwner,
        [FromQuery] string? paddingPolicy,
        [FromQuery] bool? supportsTFO = null,
        [FromQuery] bool sortByName = false,
        [FromQuery] bool noDirect = false,
        [FromQuery] bool disableTCP = false,
        [FromQuery] bool? forceTFO = null,
        [FromQuery] bool disableUDP = false,
        [FromQuery] int dialerFwmark = 0,
        [FromQuery] int dialerTrafficClass = 0,
        [FromQuery] int mtu = 1492,
        CancellationToken cancellationToken = default)
    {
        var lookup = await GetUserServersAsync(httpContext, "shadowsocks-go", id, tag, group, groupOwner, nodeOwner, supportsTFO, sortByName, cancellationToken);
        if (!lookup.Success)
            return lookup.Error!;
        var username = lookup.Username!;
        var user = lookup.User!;
        var servers = lookup.Servers!;

        var clients = servers.Select(x => new ShadowsocksGoClientConfig(x, paddingPolicy, disableTCP, forceTFO, disableUDP, dialerFwmark, dialerTrafficClass, mtu));

        if (!noDirect)
            clients = clients.Append(new(disableTCP, forceTFO, disableUDP, dialerFwmark, dialerTrafficClass, mtu));

        return Results.Ok(new ShadowsocksGoConfig()
        {
            Clients = clients,
        });
    }
}
