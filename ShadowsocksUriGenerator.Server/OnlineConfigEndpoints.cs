using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace ShadowsocksUriGenerator.Server;

public sealed partial class OnlineConfigEndpoints(ILogger<OnlineConfigEndpoints> logger, OnlineConfigSnakeCaseJsonSerializerContext snakeCaseJson)
{
    private static StorageSnapshot GetSnapshot(HttpContext context) =>
        context.Features.Get<StorageSnapshot>() ?? throw new InvalidOperationException("The request database snapshot is missing.");

    private static Users GetUsersData(HttpContext context) => GetSnapshot(context).Users;
    private static Nodes GetNodesData(HttpContext context) => GetSnapshot(context).Nodes;

    private bool TryGetUserServers(
        HttpContext httpContext,
        string id,
        string[]? tag,
        string[]? group,
        string[]? groupOwner,
        string[]? nodeOwner,
        bool sortByName,
        out string username,
        [NotNullWhen(true)] out User? user,
        [NotNullWhen(true)] out IEnumerable<ShadowsocksServerConfig>? servers,
        [NotNullWhen(false)] out IResult? objectResult)
    {
        tag ??= [];
        group ??= [];
        groupOwner ??= [];
        nodeOwner ??= [];
        username = "";
        user = null;
        servers = null;
        objectResult = null;
        var users = GetUsersData(httpContext);
        var nodes = GetNodesData(httpContext);

        if (!users.TryGetUserByDeliverySecret(id, out var userEntry))
        {
            objectResult = Results.Text("The delivery credential was not found.", statusCode: StatusCodes.Status404NotFound);
            return false;
        }

        username = userEntry.Key;
        user = userEntry.Value;

        if (logger.IsEnabled(LogLevel.Information))
        {
            IPAddress? ip = HeaderHelper.GetRealIP(httpContext);
            LogRequest(logger, username, user.Id, ip, httpContext.Request.Query);
        }

        var validGroups = group.All(x => nodes.Groups.ContainsKey(x));
        if (!validGroups)
        {
            objectResult = Results.Text("Not all groups exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        var validGroupOwners = FilterHelper.TryGetUserIds(users, groupOwner, out var targetGroupOwnerIds);
        if (!validGroupOwners)
        {
            objectResult = Results.Text("Not all group owners exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        var validNodeOwners = FilterHelper.TryGetUserIds(users, nodeOwner, out var targetNodeOwnerIds);
        if (!validNodeOwners)
        {
            objectResult = Results.Text("Not all node owners exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        servers = user.GetShadowsocksServers(users, nodes, group, tag, targetGroupOwnerIds, targetNodeOwnerIds);
        if (sortByName)
        {
            servers = servers.OrderBy(x => x.Name);
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Username} (user ID {Id}) retrieved online config from {Ip} with query {Query}")]
    private static partial void LogRequest(ILogger logger, string username, int id, IPAddress? ip, IQueryCollection query);
}
