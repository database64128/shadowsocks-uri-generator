using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>
/// Persists ownership changes atomically. The caller must authenticate the supplied user ID.
/// Mutations are serialized with other database writers.
/// </summary>
public sealed class OwnedResourceStore(SnapshotStore store)
{
    public Task<OwnedResourceResult> CreateGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.CreateGroup(userId, groupName), cancellationToken);

    public Task<OwnedResourceResult> RenameGroupAsync(string userId, string groupName, string newName, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.RenameGroup(userId, groupName, newName), cancellationToken);

    public Task<OwnedResourceResult> DeleteGroupAsync(string userId, string groupName, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.DeleteGroup(userId, groupName), cancellationToken);

    public Task<OwnedResourceResult> CreateNodeAsync(string userId, string groupName, string nodeName, OwnedNodeDetails details, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.CreateNode(userId, groupName, nodeName, details), cancellationToken);

    public Task<OwnedResourceResult> UpdateNodeAsync(string userId, string groupName, string nodeName, OwnedNodeDetails details, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.UpdateNode(userId, groupName, nodeName, details), cancellationToken);

    public Task<OwnedResourceResult> RenameNodeAsync(string userId, string groupName, string nodeName, string newName, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.RenameNode(userId, groupName, nodeName, newName), cancellationToken);

    public Task<OwnedResourceResult> DeleteNodeAsync(string userId, string groupName, string nodeName, CancellationToken cancellationToken = default) =>
        ApplyAsync(manager => manager.DeleteNode(userId, groupName, nodeName), cancellationToken);

    private Task<OwnedResourceResult> ApplyAsync(Func<OwnedResourceManager, OwnedResourceResult> action, CancellationToken cancellationToken) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            var result = action(new OwnedResourceManager(snapshot.Users, snapshot.Nodes));
            return Task.FromResult((result, result == OwnedResourceResult.Success));
        }, cancellationToken);
}
