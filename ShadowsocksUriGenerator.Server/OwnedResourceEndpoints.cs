using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Server;

public sealed record RenameResourceRequest(string Name);
public sealed record OwnedNodeView(string Group, string Name, string Id, OwnedNodeDetails Details);
public sealed record Ssmv1ServerRequest(string? BaseUri, string? ServerMethod);
public sealed record Ssmv1ServerView(string BaseUri, string ServerMethod, string? Server, string? ApiVersion);
public sealed record GroupTypeRequest(string? Type);
public sealed record GroupMembersRequest(string[]? Users);
public sealed record GroupMemberCredentialRequest(string? Method, string? Password);
public sealed record GroupMemberView(
    string UserName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool HasCredential,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Method,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);
public sealed record GroupMembersView(string Group, string Type, GroupMemberView[] Members);
public sealed record GroupSyncRequest(string[]? Groups);
public sealed record GroupSyncView(string[] Groups, string[] FailedGroups);
public sealed record SsmTrafficCountersView(
    ulong DownlinkPackets,
    ulong DownlinkBytes,
    ulong UplinkPackets,
    ulong UplinkBytes,
    ulong TcpSessions,
    ulong UdpSessions)
{
    public ulong TotalBytes => DownlinkBytes + UplinkBytes;
}
public sealed record SsmUserTrafficView(string UserName, int? UserId, SsmTrafficCountersView Counters);
public sealed record GroupTrafficView(
    string Group,
    DateTimeOffset? From,
    DateTimeOffset? ToExclusive,
    SsmTrafficCountersView Totals,
    ulong OutlineBytes,
    SsmUserTrafficView[] Users,
    int SampleCount);
public sealed record TrafficDeletionView(int RemovedSamples);

public sealed class OwnedResourceEndpoints(DbContextOptions<StorageContext> databaseOptions, ManagementCredentials credentials, ILogger<OwnedResourceEndpoints> logger)
{
    private readonly OwnedResourceDatabase _database = new(databaseOptions);

    public async Task<IResult> ListGroups(HttpContext context)
    {
        var (user, failure) = await AuthenticateAsync(context);
        return failure ?? Results.Ok((await _database.ListGroupsAsync(user!.Id, context.RequestAborted)).ToArray());
    }

    public async Task<IResult> ListNodes(HttpContext context)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        var nodes = await _database.ListNodesAsync(user!.Id, context.RequestAborted);
        return Results.Ok(nodes.Select(node => new OwnedNodeView(node.Group, node.Name, node.Id, node.Details)).ToArray());
    }

    public Task<IResult> CreateGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.CreateGroupAsync(userId, group, false, ct), cancellationToken);

    public Task<IResult> RenameGroup(HttpContext context, string group, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RenameGroupAsync(userId, group, request.Name, ct), cancellationToken);

    public Task<IResult> DeleteGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.DeleteGroupAsync(userId, group, ct), cancellationToken);

    public Task<IResult> CreateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.CreateNodeAsync(userId, group, node, details, ct), cancellationToken);

    public Task<IResult> UpdateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.UpdateNodeAsync(userId, group, node, details, ct), cancellationToken);

    public Task<IResult> RenameNode(HttpContext context, string group, string node, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RenameNodeAsync(userId, group, node, request.Name, ct), cancellationToken);

    public Task<IResult> DeleteNode(HttpContext context, string group, string node, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.DeleteNodeAsync(userId, group, node, ct), cancellationToken);

    public async Task<IResult> GetSsmv1Server(HttpContext context, string group)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        try
        {
            if (await _database.GetGroupAsync(user!.Id, group, context.RequestAborted) is null)
                return Results.NotFound();
            var server = await _database.GetSsmv1Async(user.Id, group, context.RequestAborted);
            return server is null
                ? Results.NotFound()
                : Results.Ok(new Ssmv1ServerView(server.BaseUri, server.ServerMethod, server.Server, server.ApiVersion));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    public Task<IResult> SetSsmv1Server(HttpContext context, string group, Ssmv1ServerRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.SetSsmv1Async(userId, group, request.BaseUri, request.ServerMethod, ct), cancellationToken);

    public Task<IResult> RemoveSsmv1Server(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveSsmv1Async(userId, group, ct), cancellationToken);

    public async Task<IResult> GetGroupMembers(HttpContext context, string group)
    {
        context.Response.Headers.CacheControl = "no-store";
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        try
        {
            var details = await _database.GetGroupMembersAsync(user!.Id, group, context.RequestAborted);
            if (details is null)
                return Results.NotFound();
            return Results.Ok(new GroupMembersView(
                group,
                details.IsPublic ? "public" : "private",
                [.. details.Members.Select(member => new GroupMemberView(
                    member.UserName,
                    member.HasCredential,
                    member.Method,
                    member.Password,
                    member.DataLimitInBytes,
                    member.BytesUsed,
                    member.BytesRemaining))]));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    public Task<IResult> AddGroupMembers(HttpContext context, string group, GroupMembersRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.AddMembersAsync(userId, group, request.Users ?? [], ct), cancellationToken);

    public async Task<IResult> GetGroupTraffic(HttpContext context, string group, [FromQuery] string? from, [FromQuery] string? to)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        if (!TrafficRange.TryParseRange(from, to, out var range))
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        try
        {
            if (await _database.GetGroupAsync(user!.Id, group, context.RequestAborted) is null)
                return Results.NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var trafficDb = new TrafficDatabase(databaseOptions);
        var traffic = await trafficDb.GetSsmGroupAsync(group, range, context.RequestAborted);
        if (traffic is null)
            return Results.NotFound();
        var outlineBytes = await trafficDb.GetOutlineGroupBytesAsync(group, context.RequestAborted);
        return Results.Ok(new GroupTrafficView(
            traffic.Group,
            traffic.Range.From,
            traffic.Range.ToExclusive,
            ToView(traffic.Totals),
            outlineBytes,
            [.. traffic.Users.Select(x => new SsmUserTrafficView(x.UserName, x.UserId, ToView(x.Counters)))],
            traffic.SampleCount));
    }

    public async Task<IResult> DeleteGroupTraffic(HttpContext context, string group, [FromQuery] string? from, [FromQuery] string? to)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        if (!TrafficRange.TryParseRange(from, to, out var range))
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        if (range.From is null || range.ToExclusive is null)
            return Results.BadRequest("Both from and to are required.");
        try
        {
            if (await _database.GetGroupAsync(user!.Id, group, context.RequestAborted) is null)
                return Results.NotFound();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        int removed = await new TrafficDatabase(databaseOptions).DeleteSsmGroupRangeAsync(group, range, context.RequestAborted);
        LogMutation(context, user.Id, $"deleted {removed} traffic sample(s)");
        return Results.Ok(new TrafficDeletionView(removed));
    }

    public Task<IResult> RemoveGroupMember(HttpContext context, string group, string user, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveMembersAsync(userId, group, [user], ct), cancellationToken);

    public Task<IResult> SetGroupMemberCredential(HttpContext context, string group, string user, GroupMemberCredentialRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.SetMemberCredentialAsync(userId, group, user, request.Method, request.Password, ct),
            cancellationToken, "Invalid credential method, password, group, or user.");

    public Task<IResult> RemoveGroupMemberCredential(HttpContext context, string group, string user, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveMemberCredentialAsync(userId, group, user, ct),
            cancellationToken, "Invalid group or user name.");

    public Task<IResult> SetGroupType(HttpContext context, string group, GroupTypeRequest request, CancellationToken cancellationToken)
    {
        if (!TryParseGroupType(request.Type, out bool isPublic))
            return Task.FromResult(Results.BadRequest("Group type must be \"public\" or \"private\"."));
        return Mutate(context, (db, userId, ct) => db.SetVisibilityAsync(userId, group, isPublic, ct), cancellationToken);
    }

    public Task<IResult> PullGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: true, cancellationToken);

    public Task<IResult> DeployGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: false, cancellationToken);

    private async Task<IResult> SyncGroups(HttpContext context, IReadOnlyList<string>? groups, bool pull, CancellationToken cancellationToken)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
        {
            LogMutation(context, null, "unauthorized");
            return failure;
        }

        int userId = user!.Id;
        try
        {
            var outcome = await new GroupSyncDatabase(databaseOptions).SyncForUserAsync(userId, groups, pull, cancellationToken);
            LogMutation(context, userId, outcome.Resolution.ToString());
            if (outcome.Resolution != OwnedResourceResult.Success)
                return outcome.Resolution switch
                {
                    OwnedResourceResult.NotFound => Results.NotFound(),
                    OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                    _ => Results.BadRequest("Invalid group list."),
                };

            var report = outcome.Report ?? throw new InvalidOperationException("Missing group sync report.");
            return Results.Ok(new GroupSyncView([.. report.Groups], [.. report.FailedGroups]));
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, userId, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            LogMutation(context, userId, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, userId, "error");
            logger.LogError(ex, "Owner management sync failed.");
            throw;
        }
    }

    private static SsmTrafficCountersView ToView(TrafficCounters counters) => new(
        counters.DownlinkPackets,
        counters.DownlinkBytes,
        counters.UplinkPackets,
        counters.UplinkBytes,
        counters.TcpSessions,
        counters.UdpSessions);

    private static bool TryParseGroupType(string? value, out bool isPublic)
    {
        isPublic = value switch
        {
            "public" => true,
            "private" => false,
            _ => false,
        };
        return value is "public" or "private";
    }

    private async Task<IResult> Mutate(
        HttpContext context,
        Func<OwnedResourceDatabase, int, CancellationToken, Task<OwnedResourceResult>> operation,
        CancellationToken cancellationToken,
        string invalidMessage = "Invalid resource name, node details, or SSMv1 configuration.")
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
        {
            LogMutation(context, null, "unauthorized");
            return failure;
        }

        int? userId = user!.Id;
        try
        {
            var result = await operation(_database, userId.Value, cancellationToken);
            LogMutation(context, userId, result.ToString());
            return result switch
            {
                OwnedResourceResult.Success => Results.NoContent(),
                OwnedResourceResult.InvalidInput => Results.BadRequest(invalidMessage),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                OwnedResourceResult.Conflict => Results.Conflict("The resource conflicts with existing data or cannot be modified safely."),
                _ => throw new InvalidOperationException($"Unexpected ownership result: {result}."),
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, userId, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            LogMutation(context, userId, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, userId, "error");
            logger.LogError(ex, "Owner management mutation failed.");
            throw;
        }
    }

    private async Task<(OwnedUser? User, IResult? Failure)> AuthenticateAsync(HttpContext context)
    {
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return (null, Results.Unauthorized());
        var user = await _database.ResolveBearerAsync(hash, context.RequestAborted);
        return user is null ? (null, Results.Unauthorized()) : (user, null);
    }

    private void LogMutation(HttpContext context, int? userId, string result)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;
        var identity = userId is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.Value.ToString(CultureInfo.InvariantCulture))));
        var remote = context.Features.Get<OriginalTransport>()?.RemoteAddress;
        logger.LogInformation("Owner mutation {Method} group {Group} node {Node} by user hash {UserHash} from {RemoteAddress}: {Result}.",
            context.Request.Method, context.Request.RouteValues["group"], context.Request.RouteValues["node"], identity, remote, result);
    }
}
