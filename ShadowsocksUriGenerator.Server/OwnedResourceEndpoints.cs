using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Server;

internal sealed record RenameResourceRequest(string Name);
internal sealed record OwnedGroupView(int Id, string Name, bool IsPublic);
internal sealed record CreateGroupRequest(string Name);
internal sealed record CreatedGroupView(int Id);
internal sealed record CreateNodeRequest(string Name, NodeDetailsRequest Details);
internal sealed record NodeDetailsRequest(
    string Host,
    int Port,
    string? Plugin = null,
    string? PluginVersion = null,
    string? PluginOptions = null,
    string? PluginArguments = null,
    bool Deactivated = false,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? IdentityPsks = null)
{
    public OwnedNodeDetails ToDetails() =>
        new(Host, Port, Plugin, PluginVersion, PluginOptions, PluginArguments, Deactivated, Tags ?? [], IdentityPsks ?? []);
}
internal sealed record CreatedNodeView(Guid Id);
internal sealed record OwnedNodeView(string Group, string Name, Guid Id, OwnedNodeDetails Details);
internal sealed record Ssmv1ServerRequest(string? BaseUri, string? ServerMethod);
internal sealed record Ssmv1ServerView(string BaseUri, string ServerMethod, string? Server, string? ApiVersion);
internal sealed record GroupTypeRequest(string? Type);
internal sealed record GroupMembersRequest(string[]? Users);
internal sealed record GroupMemberCredentialRequest(string? Method, string? Password);
internal sealed record GroupMemberView(
    string UserName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool HasCredential,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Method,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Password,
    long DataLimitInBytes,
    long BytesUsed,
    long BytesRemaining);
internal sealed record GroupMembersView(string Group, string Type, GroupMemberView[] Members);
internal sealed record GroupSyncRequest(int[]? Groups);
internal sealed record GroupSyncView(int[] Groups, int[] FailedGroups);
internal sealed record SsmTrafficCountersView(
    long DownlinkPackets,
    long DownlinkBytes,
    long UplinkPackets,
    long UplinkBytes,
    long TcpSessions,
    long UdpSessions,
    long TotalBytes);
internal sealed record SsmUserTrafficView(string UserName, int? UserId, SsmTrafficCountersView Counters);
internal sealed record GroupTrafficView(
    int GroupId,
    string Group,
    DateTimeOffset? From,
    DateTimeOffset? ToExclusive,
    SsmTrafficCountersView Totals,
    long OutlineBytes,
    SsmUserTrafficView[] Users,
    int SampleCount);
internal sealed record TrafficDeletionView(int RemovedSamples);

internal sealed class OwnedResourceEndpoints(DbContextOptions<StorageContext> databaseOptions, ManagementCredentials credentials, ILogger<OwnedResourceEndpoints> logger)
{
    private readonly OwnedResourceDatabase _database = new(databaseOptions);

    public Task<IResult> RenameUser(HttpContext context, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(
            context,
            (db, userId, ct) => db.RenameUserAsync(userId, request.Name, ct),
            cancellationToken,
            invalidMessage: "Invalid username.",
            conflictMessage: "Username already exists.");

    public async Task<IResult> ListGroups(HttpContext context)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        var groups = await _database.ListGroupsAsync(user!.Id, context.RequestAborted);
        return Results.Ok(groups.Select(group => new OwnedGroupView(group.Id, group.Name, group.IsPublic)).ToArray());
    }

    public async Task<IResult> ListNodes(HttpContext context)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        var nodes = await _database.ListNodesAsync(user!.Id, context.RequestAborted);
        return Results.Ok(nodes.Select(node => new OwnedNodeView(node.Group, node.Name, node.Id, node.Details)).ToArray());
    }

    public async Task<IResult> CreateGroup(HttpContext context, CreateGroupRequest request, CancellationToken cancellationToken)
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
            var (result, groupId) = await _database.CreateGroupWithIdAsync(userId, request.Name, false, cancellationToken);
            LogMutation(context, user, result == OwnedResourceResult.Success ? $"Success (group ID {groupId})" : result.ToString());
            return result switch
            {
                OwnedResourceResult.Success => Results.Created(
                    $"/manage/v1/groups/{groupId}",
                    new CreatedGroupView(groupId!.Value)),
                OwnedResourceResult.InvalidInput => Results.BadRequest("Invalid group name."),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                OwnedResourceResult.Conflict => Results.Conflict("A group with that name already exists."),
                _ => throw new InvalidOperationException($"Unexpected ownership result: {result}."),
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, user, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (Exception ex) when (IsDatabaseBusy(ex))
        {
            LogMutation(context, user, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, user, "error");
            logger.LogError(ex, "Owner management group creation failed.");
            throw;
        }
    }

    public Task<IResult> RenameGroup(HttpContext context, int groupId, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RenameGroupAsync(userId, groupId, request.Name, ct), cancellationToken);

    public Task<IResult> DeleteGroup(HttpContext context, int groupId, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.DeleteGroupAsync(userId, groupId, ct), cancellationToken);

    public async Task<IResult> CreateNode(HttpContext context, int groupId, CreateNodeRequest request, CancellationToken cancellationToken)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
        {
            LogMutation(context, null, "unauthorized");
            return failure;
        }
        int userId = user!.Id;
        if (request.Details is null)
        {
            LogMutation(context, user, OwnedResourceResult.InvalidInput.ToString());
            return Results.BadRequest("Invalid node name or node details.");
        }
        try
        {
            var (result, nodeId) = await _database.CreateNodeAsync(userId, groupId, request.Name, request.Details.ToDetails(), cancellationToken);
            LogMutation(context, user, result == OwnedResourceResult.Success ? $"Success (node ID {nodeId})" : result.ToString());
            return result switch
            {
                OwnedResourceResult.Success => Results.Created(
                    $"/manage/v1/nodes/{nodeId}",
                    new CreatedNodeView(nodeId!.Value)),
                OwnedResourceResult.InvalidInput => Results.BadRequest("Invalid node name or node details."),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                OwnedResourceResult.Conflict => Results.Conflict("A node with that name already exists in the group."),
                _ => throw new InvalidOperationException($"Unexpected ownership result: {result}."),
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, user, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (Exception ex) when (IsDatabaseBusy(ex))
        {
            LogMutation(context, user, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, user, "error");
            logger.LogError(ex, "Owner management node creation failed.");
            throw;
        }
    }

    public Task<IResult> UpdateNode(HttpContext context, Guid nodeId, NodeDetailsRequest details, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.UpdateNodeAsync(userId, nodeId, details.ToDetails(), ct), cancellationToken);

    public Task<IResult> RenameNode(HttpContext context, Guid nodeId, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RenameNodeAsync(userId, nodeId, request.Name, ct), cancellationToken);

    public Task<IResult> DeleteNode(HttpContext context, Guid nodeId, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.DeleteNodeAsync(userId, nodeId, ct), cancellationToken);

    public async Task<IResult> GetSsmv1Server(HttpContext context, int groupId)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        try
        {
            if (await _database.GetGroupAsync(user!.Id, groupId, context.RequestAborted) is null)
                return Results.NotFound();
            var server = await _database.GetSsmv1Async(user.Id, groupId, context.RequestAborted);
            return server is null
                ? Results.NotFound()
                : Results.Ok(new Ssmv1ServerView(server.BaseUri, server.ServerMethod, server.Server, server.ApiVersion));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
    }

    public Task<IResult> SetSsmv1Server(HttpContext context, int groupId, Ssmv1ServerRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.SetSsmv1Async(userId, groupId, request.BaseUri, request.ServerMethod, ct), cancellationToken);

    public Task<IResult> RemoveSsmv1Server(HttpContext context, int groupId, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveSsmv1Async(userId, groupId, ct), cancellationToken);

    public async Task<IResult> GetGroupMembers(HttpContext context, int groupId)
    {
        context.Response.Headers.CacheControl = "no-store";
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        try
        {
            var details = await _database.GetGroupMembersAsync(user!.Id, groupId, context.RequestAborted);
            if (details is null)
                return Results.NotFound();
            return Results.Ok(new GroupMembersView(
                details.Group,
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

    public Task<IResult> AddGroupMembers(HttpContext context, int groupId, GroupMembersRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.AddMembersAsync(userId, groupId, request.Users ?? [], ct), cancellationToken);

    public async Task<IResult> GetGroupTraffic(HttpContext context, int groupId, [FromQuery] string? from, [FromQuery] string? to)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
            return failure;
        if (!TrafficRange.TryParseRange(from, to, out var range))
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        OwnedGroupInfo group;
        try
        {
            var found = await _database.GetGroupAsync(user!.Id, groupId, context.RequestAborted);
            if (found is null)
                return Results.NotFound();
            group = found;
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var trafficDb = new TrafficDatabase(databaseOptions);
        var traffic = await trafficDb.GetSsmGroupAsync(groupId, group.Name, range, context.RequestAborted);
        if (traffic is null)
            return Results.NotFound();
        var outlineBytes = await trafficDb.GetOutlineGroupBytesAsync(groupId, context.RequestAborted);
        return Results.Ok(new GroupTrafficView(
            groupId,
            traffic.Group,
            traffic.Range.From,
            traffic.Range.ToExclusive,
            ToView(traffic.Totals),
            outlineBytes,
            [.. traffic.Users.Select(x => new SsmUserTrafficView(x.UserName, x.UserId, ToView(x.Counters)))],
            traffic.SampleCount));
    }

    public async Task<IResult> DeleteGroupTraffic(HttpContext context, int groupId, [FromQuery] string? from, [FromQuery] string? to)
    {
        var (user, failure) = await AuthenticateAsync(context);
        if (failure is not null)
        {
            LogMutation(context, null, "unauthorized");
            return failure;
        }
        int userId = user!.Id;
        if (!TrafficRange.TryParseRange(from, to, out var range))
        {
            LogMutation(context, user, OwnedResourceResult.InvalidInput.ToString());
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        }
        if (range.From is null || range.ToExclusive is null)
        {
            LogMutation(context, user, OwnedResourceResult.InvalidInput.ToString());
            return Results.BadRequest("Both from and to are required.");
        }
        try
        {
            var (result, removed) = await _database.DeleteGroupTrafficAsync(userId, groupId, range, context.RequestAborted);
            if (result == OwnedResourceResult.Success)
            {
                LogMutation(context, user, $"deleted {removed} traffic sample(s)");
                return Results.Ok(new TrafficDeletionView(removed));
            }
            LogMutation(context, user, result.ToString());
            return result switch
            {
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => throw new InvalidOperationException($"Unexpected ownership result: {result}."),
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, user, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (Exception ex) when (IsDatabaseBusy(ex))
        {
            LogMutation(context, user, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, user, "error");
            logger.LogError(ex, "Owner management traffic deletion failed.");
            throw;
        }
    }

    public Task<IResult> RemoveGroupMember(HttpContext context, int groupId, string user, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveMembersAsync(userId, groupId, [user], ct), cancellationToken);

    public Task<IResult> SetGroupMemberCredential(HttpContext context, int groupId, string user, GroupMemberCredentialRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.SetMemberCredentialAsync(userId, groupId, user, request.Method, request.Password, ct),
            cancellationToken, "Invalid credential method, password, group, or user.");

    public Task<IResult> RemoveGroupMemberCredential(HttpContext context, int groupId, string user, CancellationToken cancellationToken) =>
        Mutate(context, (db, userId, ct) => db.RemoveMemberCredentialAsync(userId, groupId, user, ct),
            cancellationToken, "Invalid group or user name.");

    public Task<IResult> SetGroupType(HttpContext context, int groupId, GroupTypeRequest request, CancellationToken cancellationToken) =>
        Mutate(
            context,
            (db, userId, ct) => TryParseGroupType(request.Type, out bool isPublic)
                ? db.SetVisibilityAsync(userId, groupId, isPublic, ct)
                : Task.FromResult(OwnedResourceResult.InvalidInput),
            cancellationToken,
            "Group type must be \"public\" or \"private\".");

    public Task<IResult> PullGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: true, cancellationToken);

    public Task<IResult> DeployGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: false, cancellationToken);

    private async Task<IResult> SyncGroups(HttpContext context, IReadOnlyList<int>? groups, bool pull, CancellationToken cancellationToken)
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
            var outcome = await new GroupSyncDatabase(databaseOptions).SyncForUserByIdsAsync(userId, groups, pull, cancellationToken);
            LogMutation(context, user, outcome.Resolution.ToString());
            if (outcome.Resolution != OwnedResourceResult.Success)
                return outcome.Resolution switch
                {
                    OwnedResourceResult.NotFound => Results.NotFound(),
                    OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                    _ => Results.BadRequest("Invalid group list."),
                };

            var report = outcome.Report ?? throw new InvalidOperationException("Missing group sync report.");
            return Results.Ok(new GroupSyncView(
                [.. report.GroupIds ?? []],
                [.. report.FailedGroupIds ?? []]));
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, user, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (Exception ex) when (IsDatabaseBusy(ex))
        {
            LogMutation(context, user, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, user, "error");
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
        counters.UdpSessions,
        counters.TotalBytes);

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
        string invalidMessage = "Invalid resource name, node details, or SSMv1 configuration.",
        string conflictMessage = "The resource conflicts with existing data or cannot be modified safely.")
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
            var result = await operation(_database, userId, cancellationToken);
            LogMutation(context, user, result.ToString());
            return result switch
            {
                OwnedResourceResult.Success => Results.NoContent(),
                OwnedResourceResult.InvalidInput => Results.BadRequest(invalidMessage),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                OwnedResourceResult.Conflict => Results.Conflict(conflictMessage),
                _ => throw new InvalidOperationException($"Unexpected ownership result: {result}."),
            };
        }
        catch (DbUpdateConcurrencyException)
        {
            LogMutation(context, user, "concurrency conflict");
            return Results.Conflict("The database changed concurrently; retry the operation.");
        }
        catch (Exception ex) when (IsDatabaseBusy(ex))
        {
            LogMutation(context, user, "database busy");
            context.Response.Headers.RetryAfter = "30";
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, user, "error");
            logger.LogError(ex, "Owner management mutation failed.");
            throw;
        }
    }

    private static bool IsDatabaseBusy(Exception exception) =>
        DatabaseBusyMiddleware.IsDatabaseBusy(exception);

    private async Task<(OwnedUser? User, IResult? Failure)> AuthenticateAsync(HttpContext context)
    {
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return (null, Results.Unauthorized());
        var user = await _database.ResolveBearerAsync(hash, context.RequestAborted);
        if (user is null)
            return (null, Results.Unauthorized());
        RequestLogContext.SetActor(context, user.Id, user.Name);
        return (user, null);
    }

    private void LogMutation(HttpContext context, OwnedUser? user, string result)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;
        var path = context.Request.Path.HasValue ? context.Request.Path.Value : "<unknown>";
        var remote = context.Connection.RemoteIpAddress;
        if (user is not null)
        {
            logger.LogInformation(
                "Owner mutation {Method} {Path} by {Username} (user ID {UserId}) from {RemoteAddress}: {Result}.",
                context.Request.Method, path, user.Name, user.Id, remote, result);
        }
        else
        {
            logger.LogInformation(
                "Owner mutation {Method} {Path} by unauthenticated caller from {RemoteAddress}: {Result}.",
                context.Request.Method, path, remote, result);
        }
    }
}
