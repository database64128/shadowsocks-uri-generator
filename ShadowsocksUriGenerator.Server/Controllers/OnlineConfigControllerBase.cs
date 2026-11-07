using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Services;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace ShadowsocksUriGenerator.Server.Controllers;

public abstract partial class OnlineConfigControllerBase(ILogger logger, DataService dataService)
{
    protected DataService DataService => dataService;

    protected bool TryGetUserEntry(
        HttpContext httpContext,
        string id,
        string[] group,
        string[] groupOwner,
        string[] nodeOwner,
        out string username,
        [NotNullWhen(true)] out User? user,
        [NotNullWhen(true)] out string[]? targetGroupOwnerIds,
        [NotNullWhen(true)] out string[]? targetNodeOwnerIds,
        [NotNullWhen(false)] out IResult? objectResult)
    {
        username = "";
        user = null;
        targetGroupOwnerIds = null;
        targetNodeOwnerIds = null;
        objectResult = null;

        if (!dataService.UsersData.TryGetUserById(id, out var userEntry))
        {
            objectResult = Results.Text($"User ID {id} doesn't exist.", statusCode: StatusCodes.Status404NotFound);
            return false;
        }

        username = userEntry.Key;
        user = userEntry.Value;

        if (logger.IsEnabled(LogLevel.Information))
        {
            IPAddress? ip = HeaderHelper.GetRealIP(httpContext);
            LogRequest(username, id, ip, httpContext.Request.Query);
        }

        var validGroups = group.All(x => dataService.NodesData.Groups.ContainsKey(x));
        if (!validGroups)
        {
            objectResult = Results.Text("Not all groups exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        var validGroupOwners = FilterHelper.TryGetUserIds(dataService.UsersData, groupOwner, out targetGroupOwnerIds);
        if (!validGroupOwners)
        {
            objectResult = Results.Text("Not all group owners exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        var validNodeOwners = FilterHelper.TryGetUserIds(dataService.UsersData, nodeOwner, out targetNodeOwnerIds);
        if (!validNodeOwners)
        {
            objectResult = Results.Text("Not all node owners exist.", statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Username} ({Id}) retrieved online config from {Ip} with query {Query}")]
    private partial void LogRequest(string username, string id, IPAddress? ip, IQueryCollection query);
}
