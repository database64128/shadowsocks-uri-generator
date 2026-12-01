using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.Security.Cryptography;
using System.Text;

namespace ShadowsocksUriGenerator.Server;

public sealed record RenameResourceRequest(string Name);
public sealed record OwnedNodeView(string Group, string Name, string Id, OwnedNodeDetails Details);

public sealed class OwnedResourceEndpoints(SnapshotStore store, ManagementCredentials credentials, ILogger<OwnedResourceEndpoints> logger)
{
    public IResult ListGroups(HttpContext context)
    {
        var userId = credentials.Authenticate(context);
        if (userId is null)
            return Results.Unauthorized();
        var snapshot = GetSnapshot(context);
        if (!IsKnownUser(snapshot, userId))
            return Results.Unauthorized();
        var groups = snapshot.Nodes.Groups.Where(entry => SameUser(entry.Value.OwnerUuid, userId)).Select(entry => entry.Key).Order(StringComparer.Ordinal).ToArray();
        return Results.Ok(groups);
    }

    public IResult ListNodes(HttpContext context)
    {
        var userId = credentials.Authenticate(context);
        if (userId is null)
            return Results.Unauthorized();
        var snapshot = GetSnapshot(context);
        if (!IsKnownUser(snapshot, userId))
            return Results.Unauthorized();
        var nodes = snapshot.Nodes.Groups.SelectMany(group => group.Value.NodeDict
            .Where(node => SameUser(node.Value.OwnerUuid, userId))
            .Select(node => new OwnedNodeView(group.Key, node.Key, node.Value.Uuid,
                new OwnedNodeDetails(node.Value.Host, node.Value.Port, node.Value.Plugin, node.Value.PluginVersion, node.Value.PluginOpts, node.Value.PluginArguments,
                    node.Value.Deactivated, node.Value.Tags.ToArray(), node.Value.IdentityPSKs.ToArray())))).ToArray();
        return Results.Ok(nodes);
    }

    public Task<IResult> CreateGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.CreateGroupAsync(userId, group, cancellationToken));

    public Task<IResult> RenameGroup(HttpContext context, string group, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RenameGroupAsync(userId, group, request.Name, cancellationToken));

    public Task<IResult> DeleteGroup(HttpContext context, string group, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.DeleteGroupAsync(userId, group, cancellationToken));

    public Task<IResult> CreateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.CreateNodeAsync(userId, group, node, details, cancellationToken));

    public Task<IResult> UpdateNode(HttpContext context, string group, string node, OwnedNodeDetails details, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.UpdateNodeAsync(userId, group, node, details, cancellationToken));

    public Task<IResult> RenameNode(HttpContext context, string group, string node, RenameResourceRequest request, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.RenameNodeAsync(userId, group, node, request.Name, cancellationToken));

    public Task<IResult> DeleteNode(HttpContext context, string group, string node, CancellationToken cancellationToken) =>
        Mutate(context, (owned, userId) => owned.DeleteNodeAsync(userId, group, node, cancellationToken));

    private async Task<IResult> Mutate(HttpContext context, Func<OwnedResourceStore, string, Task<OwnedResourceResult>> operation)
    {
        var userId = credentials.Authenticate(context);
        if (userId is null)
        {
            LogMutation(context, null, "unauthorized");
            return Results.Unauthorized();
        }
        try
        {
            var result = await operation(new OwnedResourceStore(store), userId);
            LogMutation(context, userId, result.ToString());
            return result switch
            {
                OwnedResourceResult.Success => Results.NoContent(),
                OwnedResourceResult.InvalidInput => Results.BadRequest("Invalid resource name or node details."),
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
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception ex)
        {
            LogMutation(context, userId, "error");
            logger.LogError(ex, "Owner management mutation failed.");
            throw;
        }
    }

    private void LogMutation(HttpContext context, string? userId, string result)
    {
        var identity = userId is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId.ToUpperInvariant())));
        var remote = context.Features.Get<OriginalTransport>()?.RemoteAddress;
        logger.LogInformation("Owner mutation {Method} group {Group} node {Node} by user hash {UserHash} from {RemoteAddress}: {Result}.",
            context.Request.Method, context.Request.RouteValues["group"], context.Request.RouteValues["node"], identity, remote, result);
    }

    private static StorageSnapshot GetSnapshot(HttpContext context) => context.Features.Get<StorageSnapshot>()
        ?? throw new InvalidOperationException("The request has no SQLite snapshot.");

    private static bool IsKnownUser(StorageSnapshot snapshot, string userId) =>
        snapshot.Users.UserDict.Values.Count(user => SameUser(user.Uuid, userId)) == 1;

    private static bool SameUser(string? left, string right) => left is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
