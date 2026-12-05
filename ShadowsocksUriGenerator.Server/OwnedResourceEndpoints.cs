using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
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

public sealed class OwnedResourceEndpoints(SnapshotStore store, ManagementCredentials credentials, ILogger<OwnedResourceEndpoints> logger)
{
    public Task<IResult> ListGroups(HttpContext context) => Read(context, (snapshot, userId) =>
        Results.Ok(snapshot.Nodes.Groups.Where(entry => SameUser(entry.Value.OwnerId, userId)).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToArray()));

    public Task<IResult> ListNodes(HttpContext context) => Read(context, (snapshot, userId) =>
        Results.Ok(snapshot.Nodes.Groups.SelectMany(group => group.Value.NodeDict
            .Where(node => SameUser(node.Value.OwnerId, userId))
            .Select(node => new OwnedNodeView(group.Key, node.Key, node.Value.Uuid,
                new OwnedNodeDetails(node.Value.Host, node.Value.Port, node.Value.Plugin, node.Value.PluginVersion, node.Value.PluginOpts, node.Value.PluginArguments,
                    node.Value.Deactivated, [.. node.Value.Tags], [.. node.Value.IdentityPSKs])))).ToArray()));

    private async Task<IResult> Read(HttpContext context, Func<StorageSnapshot, int, IResult> operation)
    {
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return Results.Unauthorized();
        var result = await new ManagementTokenStore(store).ReadAuthorizedAsync(hash, (snapshot, userName) =>
            operation(snapshot, snapshot.Users.UserDict[userName].Id), context.RequestAborted);
        return result.Status == ManagementTokenStatus.Success ? result.Value! : Results.Unauthorized();
    }

    public Task<IResult> CreateGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.CreateGroup(userId, group), cancellationToken);

    public Task<IResult> RenameGroup(HttpContext context, string group, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RenameGroup(userId, group, request.Name), cancellationToken);

    public Task<IResult> DeleteGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.DeleteGroup(userId, group), cancellationToken);

    public Task<IResult> CreateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.CreateNode(userId, group, node, details), cancellationToken);

    public Task<IResult> UpdateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.UpdateNode(userId, group, node, details), cancellationToken);

    public Task<IResult> RenameNode(HttpContext context, string group, string node, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RenameNode(userId, group, node, request.Name), cancellationToken);

    public Task<IResult> DeleteNode(HttpContext context, string group, string node, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.DeleteNode(userId, group, node), cancellationToken);

    public Task<IResult> GetSsmv1Server(HttpContext context, string group) =>
        Read(context, (snapshot, userId) =>
        {
            if (!snapshot.Nodes.Groups.TryGetValue(group, out var targetGroup))
                return Results.NotFound();
            if (!SameUser(targetGroup.OwnerId, userId))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (targetGroup.SSMv1Server is not { } server)
                return Results.NotFound();
            return Results.Ok(new Ssmv1ServerView(server.BaseUri.OriginalString, server.ServerMethod, server.ServerInfo?.Server, server.ServerInfo?.ApiVersion));
        });

    public Task<IResult> SetSsmv1Server(HttpContext context, string group, Ssmv1ServerRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.SetSsmv1Server(userId, group, request.BaseUri, request.ServerMethod), cancellationToken);

    public Task<IResult> RemoveSsmv1Server(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RemoveSsmv1Server(userId, group), cancellationToken);

    public Task<IResult> GetGroupMembers(HttpContext context, string group)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Read(context, (snapshot, userId) =>
        {
            var result = new OwnedResourceManager(snapshot.Users, snapshot.Nodes).GetGroupMembers(userId, group, out var details);
            return result switch
            {
                OwnedResourceResult.Success => Results.Ok(new GroupMembersView(
                    group,
                    details!.IsPublic ? "public" : "private",
                    [.. details.Members.Select(member => new GroupMemberView(
                        member.UserName,
                        member.HasCredential,
                        member.Method,
                        member.Password,
                        member.DataLimitInBytes,
                        member.BytesUsed,
                        member.BytesRemaining))])),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                _ => Results.BadRequest("Invalid group name."),
            };
        });
    }

    public Task<IResult> AddGroupMembers(HttpContext context, string group, GroupMembersRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.AddGroupMembers(userId, group, request.Users ?? []), cancellationToken);

    public Task<IResult> RemoveGroupMember(HttpContext context, string group, string user, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RemoveGroupMembers(userId, group, [user]), cancellationToken);

    public Task<IResult> SetGroupMemberCredential(HttpContext context, string group, string user, GroupMemberCredentialRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.SetGroupMemberCredential(userId, group, user, request.Method, request.Password),
            cancellationToken, "Invalid credential method, password, group, or user.");

    public Task<IResult> RemoveGroupMemberCredential(HttpContext context, string group, string user, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RemoveGroupMemberCredential(userId, group, user),
            cancellationToken, "Invalid group or user name.");

    public Task<IResult> SetGroupType(HttpContext context, string group, GroupTypeRequest request, CancellationToken cancellationToken)
    {
        if (!TryParseGroupType(request.Type, out bool isPublic))
            return Task.FromResult(Results.BadRequest("Group type must be \"public\" or \"private\"."));
        return Mutate(context, (owned, userId) => owned.SetGroupVisibility(userId, group, isPublic), cancellationToken);
    }

    public Task<IResult> PullGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: true, cancellationToken);

    public Task<IResult> DeployGroups(HttpContext context, GroupSyncRequest? request, CancellationToken cancellationToken) =>
        SyncGroups(context, request?.Groups, pull: false, cancellationToken);

    private async Task<IResult> SyncGroups(HttpContext context, IReadOnlyList<string>? groups, bool pull, CancellationToken cancellationToken)
    {
        var hash = credentials.GetTokenHash(context);
        if (hash is null)
            return Results.Unauthorized();

        int? userId = null;
        try
        {
            var authenticated = await new ManagementTokenStore(store).ExecuteAuthorizedAsync(hash, async (snapshot, userName, ct) =>
            {
                userId = snapshot.Users.UserDict[userName].Id;
                var manager = new OwnedResourceManager(snapshot.Users, snapshot.Nodes);
                var resolution = manager.ResolveOwnedGroupNames(userId.Value, groups, out var groupNames);
                if (resolution != OwnedResourceResult.Success)
                    return (new OwnedGroupSyncOutcome(resolution, null), false);
                if (groupNames.Count == 0)
                    return (new OwnedGroupSyncOutcome(resolution, new GroupSyncReport([], [])), false);

                var report = await GroupSyncService.RunAsync(snapshot.Nodes, snapshot.Users, snapshot.Settings, groupNames, pull, ct);
                return (new OwnedGroupSyncOutcome(resolution, report), true);
            }, cancellationToken);

            if (authenticated.Status != ManagementTokenStatus.Success)
            {
                LogMutation(context, null, "unauthorized");
                return Results.Unauthorized();
            }

            var outcome = authenticated.Value ?? throw new InvalidOperationException("Missing owner sync result.");
            LogMutation(context, userId, outcome.Resolution.ToString());
            return outcome.Resolution switch
            {
                OwnedResourceResult.Success => Results.Ok(new GroupSyncView([.. outcome.Report!.Groups], [.. outcome.Report.FailedGroups])),
                OwnedResourceResult.NotFound => Results.NotFound(),
                OwnedResourceResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                OwnedResourceResult.UserNotFound => Results.Unauthorized(),
                _ => Results.BadRequest("Invalid group list."),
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
            logger.LogError(ex, "Owner management sync failed.");
            throw;
        }
    }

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
        Func<OwnedResourceManager, int, OwnedResourceResult> operation,
        CancellationToken cancellationToken,
        string invalidMessage = "Invalid resource name, node details, or SSMv1 configuration.")
    {
        var hash = credentials.GetTokenHash(context);
        int? userId = null;
        if (hash is null)
        {
            LogMutation(context, null, "unauthorized");
            return Results.Unauthorized();
        }
        try
        {
            var authenticated = await new ManagementTokenStore(store).ExecuteAuthorizedAsync(hash, (snapshot, userName, _) =>
            {
                userId = snapshot.Users.UserDict[userName].Id;
                var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userId.Value);
                return Task.FromResult((result, result == OwnedResourceResult.Success));
            }, cancellationToken);
            if (authenticated.Status != ManagementTokenStatus.Success)
            {
                LogMutation(context, null, "unauthorized");
                return Results.Unauthorized();
            }
            var result = authenticated.Value;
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

    private void LogMutation(HttpContext context, int? userId, string result)
    {
        if (!logger.IsEnabled(LogLevel.Information))
            return;
        var identity = userId is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.Value.ToString(CultureInfo.InvariantCulture))));
        var remote = context.Features.Get<OriginalTransport>()?.RemoteAddress;
        logger.LogInformation("Owner mutation {Method} group {Group} node {Node} by user hash {UserHash} from {RemoteAddress}: {Result}.",
            context.Request.Method, context.Request.RouteValues["group"], context.Request.RouteValues["node"], identity, remote, result);
    }

    private static bool SameUser(int? left, int right) => left == right;
}
