using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Storage;
using System.Net;

namespace ShadowsocksUriGenerator.Server;

internal sealed partial class OnlineConfigEndpoints(
    DbContextOptions<StorageContext> databaseOptions,
    ILogger<OnlineConfigEndpoints> logger)
{
    private static readonly string[] s_knownOptionNames =
    [
        "paddingPolicy",
        "noDirect",
        "disableTCP",
        "forceTFO",
        "supportsTFO",
        "disableUDP",
        "dialerFwmark",
        "dialerTrafficClass",
        "mtu",
        "selectorTag",
        "selectorDefault",
        "network",
        "multiplexProtocol",
        "detour",
        "bindInterface",
        "inet4BindAddress",
        "inet6BindAddress",
        "connectTimeout",
        "domainStrategy",
        "fallbackDelay",
        "noSelector",
        "uot",
        "multiplex",
        "multiplexMaxConnections",
        "multiplexMinStreams",
        "multiplexMaxStreams",
        "routingMark",
        "reuseAddr",
        "udpFragment",
    ];

    private static readonly Dictionary<string, string> s_canonicalOptionNames =
        s_knownOptionNames.ToDictionary(static name => name, static name => name, StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> s_coreFilterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "tag",
        "group",
        "groupOwner",
        "nodeOwner",
        "sortByName",
    };

    private readonly OnlineConfigDatabase _database = new(databaseOptions);

    private sealed record UserServersResult(
        bool Success,
        string? Username,
        OnlineConfigUser? User,
        IEnumerable<ShadowsocksServerConfig>? Servers,
        IResult? Error);

    private async Task<UserServersResult> GetUserServersAsync(
        HttpContext httpContext,
        string format,
        string id,
        string[]? tag,
        string[]? group,
        string[]? groupOwner,
        string[]? nodeOwner,
        bool? supportsTFO,
        bool sortByName,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        tag ??= [];
        group ??= [];
        groupOwner ??= [];
        nodeOwner ??= [];

        var remoteIp = httpContext.Connection.RemoteIpAddress;
        var result = await _database.LookupAsync(id, group, tag, groupOwner, nodeOwner, supportsTFO, cancellationToken);
        if (result is { User: not null, UserName: not null })
            RequestLogContext.SetActor(httpContext, result.User.Id, result.UserName);

        switch (result.Status)
        {
            case OnlineConfigLookupStatus.UserNotFound:
                if (logger.IsEnabled(LogLevel.Information))
                    LogUnknownCredential(logger, format, remoteIp);
                return new(false, null, null, null, Results.Text("The delivery credential was not found.", statusCode: StatusCodes.Status404NotFound));
            case OnlineConfigLookupStatus.InvalidGroup:
                if (result is { User: not null, UserName: not null } && logger.IsEnabled(LogLevel.Information))
                {
                    string summary = SummarizeQuery(httpContext.Request.Query, group.Length, tag.Length, groupOwner.Length, nodeOwner.Length, sortByName);
                    LogInvalidQuery(logger, format, result.UserName, result.User.Id, remoteIp, summary, result.Status);
                }
                return new(false, null, null, null, Results.Text("Not all groups exist.", statusCode: StatusCodes.Status400BadRequest));
            case OnlineConfigLookupStatus.InvalidGroupOwner:
                if (result is { User: not null, UserName: not null } && logger.IsEnabled(LogLevel.Information))
                {
                    string summary = SummarizeQuery(httpContext.Request.Query, group.Length, tag.Length, groupOwner.Length, nodeOwner.Length, sortByName);
                    LogInvalidQuery(logger, format, result.UserName, result.User.Id, remoteIp, summary, result.Status);
                }
                return new(false, null, null, null, Results.Text("Not all group owners exist.", statusCode: StatusCodes.Status400BadRequest));
            case OnlineConfigLookupStatus.InvalidNodeOwner:
                if (result is { User: not null, UserName: not null } && logger.IsEnabled(LogLevel.Information))
                {
                    string summary = SummarizeQuery(httpContext.Request.Query, group.Length, tag.Length, groupOwner.Length, nodeOwner.Length, sortByName);
                    LogInvalidQuery(logger, format, result.UserName, result.User.Id, remoteIp, summary, result.Status);
                }
                return new(false, null, null, null, Results.Text("Not all node owners exist.", statusCode: StatusCodes.Status400BadRequest));
        }

        var username = result.UserName!;
        var user = result.User!;
        if (logger.IsEnabled(LogLevel.Information))
        {
            string summary = SummarizeQuery(httpContext.Request.Query, group.Length, tag.Length, groupOwner.Length, nodeOwner.Length, sortByName);
            LogRequest(logger, username, user.Id, format, remoteIp, summary);
        }

        IEnumerable<ShadowsocksServerConfig> selected = result.Servers!;
        if (sortByName)
            selected = selected.OrderBy(x => x.Name);

        return new(true, username, user, selected, null);
    }

    private static string SummarizeQuery(
        IQueryCollection query,
        int groupCount,
        int tagCount,
        int groupOwnerCount,
        int nodeOwnerCount,
        bool sortByName)
    {
        if (query.Count == 0)
            return "none";

        var parts = new List<string>(6);
        if (groupCount > 0)
            parts.Add($"group[{groupCount}]");
        if (tagCount > 0)
            parts.Add($"tag[{tagCount}]");
        if (groupOwnerCount > 0)
            parts.Add($"groupOwner[{groupOwnerCount}]");
        if (nodeOwnerCount > 0)
            parts.Add($"nodeOwner[{nodeOwnerCount}]");
        if (sortByName)
            parts.Add("sortByName=true");
        else if (query.ContainsKey("sortByName"))
            parts.Add("sortByName=false");

        int unknownCount = 0;
        foreach (string key in query.Keys)
        {
            if (s_coreFilterNames.Contains(key))
                continue;
            if (s_canonicalOptionNames.TryGetValue(key, out string? canonical))
                parts.Add(canonical);
            else
                unknownCount++;
        }

        if (unknownCount > 0)
            parts.Add($"unknown[{unknownCount}]");

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    private async Task<long?> GetBytesRemainingAsync(OnlineConfigUser user, CancellationToken cancellationToken)
    {
        if (user.BytesRemaining > 0)
            return user.BytesRemaining;

        // The lookup represents both exhausted and unlimited quotas as zero.
        await using var db = new StorageContext(databaseOptions);
        long limit = await db.Users.AsNoTracking()
            .Where(x => x.Id == user.Id)
            .Select(x => x.DataLimitInBytes)
            .SingleOrDefaultAsync(cancellationToken);
        return limit == 0 ? null : limit > user.BytesUsed ? limit - user.BytesUsed : 0L;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Username} (user ID {Id}) retrieved {Format} online config from {Ip} (query: {QuerySummary}).")]
    private static partial void LogRequest(ILogger logger, string username, int id, string format, IPAddress? ip, string querySummary);

    [LoggerMessage(Level = LogLevel.Information, Message = "Online config delivery ({Format}) from {Ip} failed: unknown delivery credential.")]
    private static partial void LogUnknownCredential(ILogger logger, string format, IPAddress? ip);

    [LoggerMessage(Level = LogLevel.Information, Message = "Online config delivery ({Format}) for {Username} (user ID {Id}) from {Ip} failed ({Status}; query: {QuerySummary}).")]
    private static partial void LogInvalidQuery(ILogger logger, string format, string username, int id, IPAddress? ip, string querySummary, OnlineConfigLookupStatus status);
}
