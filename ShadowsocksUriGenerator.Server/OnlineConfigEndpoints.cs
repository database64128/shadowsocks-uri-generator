using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Server.Utils;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics.CodeAnalysis;
using System.Net;

namespace ShadowsocksUriGenerator.Server;

public sealed partial class OnlineConfigEndpoints(
    OnlineConfigDatabase database,
    ILogger<OnlineConfigEndpoints> logger,
    OnlineConfigSnakeCaseJsonSerializerContext snakeCaseJson)
{
    private sealed record UserServersResult(
        bool Success,
        string? Username,
        OnlineConfigUser? User,
        IEnumerable<ShadowsocksServerConfig>? Servers,
        IResult? Error);

    private async Task<UserServersResult> GetUserServersAsync(
        HttpContext httpContext,
        string id,
        string[]? tag,
        string[]? group,
        string[]? groupOwner,
        string[]? nodeOwner,
        bool sortByName,
        CancellationToken cancellationToken)
    {
        tag ??= [];
        group ??= [];
        groupOwner ??= [];
        nodeOwner ??= [];

        var result = await database.LookupAsync(id, group, tag, groupOwner, nodeOwner, cancellationToken);
        if (result is { User: not null, UserName: not null } && logger.IsEnabled(LogLevel.Information))
        {
            IPAddress? ip = HeaderHelper.GetRealIP(httpContext);
            LogRequest(logger, result.UserName, result.User.Id, ip, httpContext.Request.Query);
        }
        switch (result.Status)
        {
            case OnlineConfigLookupStatus.UserNotFound:
                return new(false, null, null, null, Results.Text("The delivery credential was not found.", statusCode: StatusCodes.Status404NotFound));
            case OnlineConfigLookupStatus.InvalidGroup:
                return new(false, null, null, null, Results.Text("Not all groups exist.", statusCode: StatusCodes.Status400BadRequest));
            case OnlineConfigLookupStatus.InvalidGroupOwner:
                return new(false, null, null, null, Results.Text("Not all group owners exist.", statusCode: StatusCodes.Status400BadRequest));
            case OnlineConfigLookupStatus.InvalidNodeOwner:
                return new(false, null, null, null, Results.Text("Not all node owners exist.", statusCode: StatusCodes.Status400BadRequest));
        }

        var username = result.UserName!;
        var user = result.User!;
        IEnumerable<ShadowsocksServerConfig> selected = result.Servers!;
        if (sortByName)
            selected = selected.OrderBy(x => x.Name);

        return new(true, username, user, selected, null);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Username} (user ID {Id}) retrieved online config from {Ip} with query {Query}")]
    private static partial void LogRequest(ILogger logger, string username, int id, IPAddress? ip, IQueryCollection query);
}
