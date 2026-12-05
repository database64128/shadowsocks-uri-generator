using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public enum TelegramAssociationResult
{
    Success,
    Disabled,
    UserNotFound,
    AlreadyLinked,
    NotLinked,
    AmbiguousUser,
}

public sealed record TelegramAssociationInfo(long TelegramUserId, int UserId, string? UserName);

/// <summary>Applies Telegram associations and owner operations under a serialized SQLite transaction.</summary>
public sealed class TelegramStore(SnapshotStore store)
{
    public Task<TelegramAssociationResult> LinkAsync(long telegramUserId, string deliverySecret, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            var bot = snapshot.Bot ??= new BotData();
            if (!bot.AllowChatAssociation)
                return Task.FromResult((TelegramAssociationResult.Disabled, false));
            if (!snapshot.Users.TryGetUserByDeliverySecret(deliverySecret, out var userEntry))
            {
                bool ambiguous = snapshot.Users.UserDict.Values.Count(user => string.Equals(user.DeliverySecret, deliverySecret, StringComparison.OrdinalIgnoreCase)) > 1;
                return Task.FromResult((ambiguous ? TelegramAssociationResult.AmbiguousUser : TelegramAssociationResult.UserNotFound, false));
            }
            if (!bot.ChatAssociations.TryAdd(telegramUserId, userEntry.Value.Id))
                return Task.FromResult((TelegramAssociationResult.AlreadyLinked, false));
            return Task.FromResult((TelegramAssociationResult.Success, true));
        }, cancellationToken);

    public Task<TelegramAssociationResult> LinkByUserIdAsync(long telegramUserId, int userId, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            var bot = snapshot.Bot ??= new BotData();
            if (!bot.AllowChatAssociation)
                return Task.FromResult((TelegramAssociationResult.Disabled, false));
            if (!snapshot.Users.TryGetUserById(userId, out var _))
                return Task.FromResult((TelegramAssociationResult.UserNotFound, false));
            if (!bot.ChatAssociations.TryAdd(telegramUserId, userId))
                return Task.FromResult((TelegramAssociationResult.AlreadyLinked, false));
            return Task.FromResult((TelegramAssociationResult.Success, true));
        }, cancellationToken);

    public Task<TelegramAssociationResult> UnlinkAsync(long telegramUserId, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            var bot = snapshot.Bot ??= new BotData();
            if (!bot.AllowChatAssociation)
                return Task.FromResult((TelegramAssociationResult.Disabled, false));
            bool removed = bot.ChatAssociations.Remove(telegramUserId);
            return Task.FromResult((removed ? TelegramAssociationResult.Success : TelegramAssociationResult.NotLinked, removed));
        }, cancellationToken);

    /// <summary>Lists all Telegram associations for operator inspection. Reading is independent of the bot's self-service switch.</summary>
    public Task<IReadOnlyList<TelegramAssociationInfo>> ListAssociationsAsync(CancellationToken cancellationToken = default) =>
        store.ExecuteReadTransactionAsync((_, snapshot, _) =>
        {
            if (snapshot.Bot is null)
                return Task.FromResult<IReadOnlyList<TelegramAssociationInfo>>([]);
            var result = snapshot.Bot.ChatAssociations
                .OrderBy(pair => pair.Key)
                .Select(pair => new TelegramAssociationInfo(pair.Key, pair.Value,
                    snapshot.Users.TryGetUserById(pair.Value, out var user) ? user.Key : null))
                .ToArray();
            return Task.FromResult<IReadOnlyList<TelegramAssociationInfo>>(result);
        }, cancellationToken);

    /// <summary>Removes an association on behalf of an operator. This is not gated by the bot's self-service switch.</summary>
    public Task<bool> RemoveAssociationAsync(long telegramUserId, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            bool removed = snapshot.Bot?.ChatAssociations.Remove(telegramUserId) == true;
            return Task.FromResult((removed, removed));
        }, cancellationToken);

    /// <summary>Runs a callback with a linked chat's delivery secret and snapshot under the same write transaction.</summary>
    public Task<ManagementTokenResult<T>> ExecuteLinkedAsync<T>(long telegramUserId, Func<StorageSnapshot, string, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (_, snapshot, ct) =>
        {
            var (status, userId) = ManagementTokenStore.ResolveTelegram(snapshot, telegramUserId);
            if (status != ManagementTokenStatus.Success) return (new ManagementTokenResult<T>(status), false);
            if (!snapshot.Users.TryGetUserById(userId!.Value, out var userEntry)) return (new ManagementTokenResult<T>(ManagementTokenStatus.UserNotFound), false);
            var (result, changed) = await action(snapshot, userEntry.Value.DeliverySecret, ct);
            return (new ManagementTokenResult<T>(status, result), changed);
        }, cancellationToken);
    }

    /// <summary>Runs a read-only owner query for a linked chat without taking the writer lock.</summary>
    public Task<ManagementTokenResult<T>> ReadOwnedAsync<T>(long telegramUserId, Func<OwnedResourceManager, int, T> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return store.ExecuteReadTransactionAsync((_, snapshot, _) =>
        {
            var (status, userId) = ManagementTokenStore.ResolveTelegram(snapshot, telegramUserId);
            if (status != ManagementTokenStatus.Success)
                return Task.FromResult(new ManagementTokenResult<T>(status));
            if (!snapshot.Users.TryGetUserById(userId!.Value, out _))
                return Task.FromResult(new ManagementTokenResult<T>(ManagementTokenStatus.UserNotFound));
            var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userId.Value);
            return Task.FromResult(new ManagementTokenResult<T>(status, result));
        }, cancellationToken);
    }

    public async Task<OwnedResourceResult?> ApplyOwnedAsync(long telegramUserId, Func<OwnedResourceManager, string, OwnedResourceResult> operation, CancellationToken cancellationToken = default)
    {
        var result = await ApplyOwnedDetailedAsync(telegramUserId, operation, cancellationToken);
        return result.Status == ManagementTokenStatus.Success ? result.Value : null;
    }

    public Task<ManagementTokenResult<OwnedResourceResult?>> ApplyOwnedDetailedAsync(long telegramUserId, Func<OwnedResourceManager, string, OwnedResourceResult> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return store.ExecuteTransactionAsync(async (_, snapshot, ct) =>
        {
            var (status, userId) = ManagementTokenStore.ResolveTelegram(snapshot, telegramUserId);
            if (status != ManagementTokenStatus.Success)
                return (new ManagementTokenResult<OwnedResourceResult?>(status), false);
            if (!snapshot.Users.TryGetUserById(userId!.Value, out var userEntry))
                return (new ManagementTokenResult<OwnedResourceResult?>(ManagementTokenStatus.UserNotFound), false);
            var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userEntry.Value.DeliverySecret);
            return (new ManagementTokenResult<OwnedResourceResult?>(status, result), result == OwnedResourceResult.Success);
        }, cancellationToken);
    }

    /// <summary>
    /// Resolves the linked user's owned groups and runs pull or deploy for that set.
    /// An empty request targets every group owned by the user.
    /// </summary>
    public Task<ManagementTokenResult<OwnedGroupSyncOutcome>> SyncOwnedGroupsAsync(
        long telegramUserId,
        IReadOnlyList<string>? requestedGroups,
        bool pull,
        CancellationToken cancellationToken = default)
    {
        return store.ExecuteTransactionAsync(async (_, snapshot, ct) =>
        {
            var (status, userId) = ManagementTokenStore.ResolveTelegram(snapshot, telegramUserId);
            if (status != ManagementTokenStatus.Success)
                return (new ManagementTokenResult<OwnedGroupSyncOutcome>(status), false);
            if (!snapshot.Users.TryGetUserById(userId!.Value, out var _))
                return (new ManagementTokenResult<OwnedGroupSyncOutcome>(ManagementTokenStatus.UserNotFound), false);

            var manager = new OwnedResourceManager(snapshot.Users, snapshot.Nodes);
            var resolution = manager.ResolveOwnedGroupNames(userId.Value, requestedGroups, out var groupNames);
            if (resolution != OwnedResourceResult.Success)
                return (new ManagementTokenResult<OwnedGroupSyncOutcome>(status, new OwnedGroupSyncOutcome(resolution, null)), false);
            if (groupNames.Count == 0)
                return (new ManagementTokenResult<OwnedGroupSyncOutcome>(status, new OwnedGroupSyncOutcome(resolution, new GroupSyncReport([], []))), false);

            var report = await GroupSyncService.RunAsync(snapshot.Nodes, snapshot.Users, snapshot.Settings, groupNames, pull, ct);
            return (new ManagementTokenResult<OwnedGroupSyncOutcome>(status, new OwnedGroupSyncOutcome(resolution, report)), true);
        }, cancellationToken);
    }
}
