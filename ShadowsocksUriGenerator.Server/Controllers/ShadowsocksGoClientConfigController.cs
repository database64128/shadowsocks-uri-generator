using Microsoft.AspNetCore.Mvc;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Services;

namespace ShadowsocksUriGenerator.Server.Controllers;

public class ShadowsocksGoClientConfigController(ILogger<ShadowsocksGoClientConfigController> logger, DataService dataService) : OnlineConfigControllerBase(logger, dataService)
{

    /// <summary>
    /// Gets online config by user ID in shadowsocks-go client config format.
    /// </summary>
    /// <remarks>
    /// Returns the online config document.
    ///
    ///     GET /[secret]/shadowsocks-go/clients/[user_id]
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
    /// <param name="id">User ID.</param>
    /// <param name="tag">Select nodes that contain all tags in this array.</param>
    /// <param name="group">Select nodes from groups in this array.</param>
    /// <param name="groupOwner">Select nodes from groups that belong to users in this array.</param>
    /// <param name="nodeOwner">Select nodes that belong to users in this array.</param>
    /// <param name="paddingPolicy">The padding policy to use for outgoing Shadowsocks traffic.</param>
    /// <param name="sortByName">Whether to sort nodes by name. Defaults to false, or no sorting.</param>
    /// <param name="noDirect">
    /// If set to true, the generated clients won't include a direct client.
    /// By default a direct client is added since this is most certainly what the user wants.
    /// </param>
    /// <param name="disableTCP">Whether to disable TCP for servers.</param>
    /// <param name="disableTFO">Whether to disable TCP Fast Open for servers.</param>
    /// <param name="disableUDP">Whether to disable UDP for servers.</param>
    /// <param name="dialerFwmark">Set a fwmark for sockets.</param>
    /// <param name="dialerTrafficClass">Set a traffic class for sockets.</param>
    /// <param name="mtu">The path MTU between client and server. Defaults to 1492 for PPPoE.</param>
    /// <returns>The online config document in shadowsocks-go client config format.</returns>
    /// <response code="200">Returns the online config document.</response>
    /// <response code="400">One or more queries contain invalid values.</response>
    /// <response code="404">The provided user ID doesn't exist.</response>
    public IResult GetByUserId(
        HttpContext httpContext,
        string id,
        [FromQuery] string[] tag,
        [FromQuery] string[] group,
        [FromQuery] string[] groupOwner,
        [FromQuery] string[] nodeOwner,
        [FromQuery] string? paddingPolicy,
        [FromQuery] bool? sortByName,
        [FromQuery] bool? noDirect,
        [FromQuery] bool? disableTCP,
        [FromQuery] bool? disableTFO,
        [FromQuery] bool? disableUDP,
        [FromQuery] int? dialerFwmark,
        [FromQuery] int? dialerTrafficClass,
        [FromQuery] int? mtu)
    {
        if (!TryGetUserEntry(httpContext, id, group, groupOwner, nodeOwner, out var username, out var user, out var targetGroupOwnerIds, out var targetNodeOwnerIds, out var objectResult))
            return objectResult;

        var servers = user.GetShadowsocksServers(GetUsersData(httpContext), GetNodesData(httpContext), group, tag, targetGroupOwnerIds, targetNodeOwnerIds);

        if (sortByName == true)
            servers = servers.OrderBy(x => x.Name);

        var clients = servers.Select(x => new ShadowsocksGoClientConfig(x, paddingPolicy, disableTCP ?? false, disableTFO ?? false, disableUDP ?? false, dialerFwmark ?? 0, dialerTrafficClass ?? 0, mtu ?? 1492));

        if (noDirect != true)
            clients = clients.Append(new(disableTCP ?? false, disableTFO ?? false, disableUDP ?? false, dialerFwmark ?? 0, dialerTrafficClass ?? 0, mtu ?? 1492));

        return Results.Ok(new ShadowsocksGoConfig()
        {
            Clients = clients,
        });
    }
}
