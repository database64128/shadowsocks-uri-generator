using Microsoft.EntityFrameworkCore;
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

/// <summary>Applies Telegram associations and owner operations under a serialized SQLite transaction.</summary>
public sealed class TelegramStore(SnapshotStore store)
{
    public Task<TelegramAssociationResult> LinkAsync(long telegramUserId, string userId, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            var bot = snapshot.Bot ??= new BotData();
            if (!bot.AllowChatAssociation)
                return Task.FromResult((TelegramAssociationResult.Disabled, false));
            var users = snapshot.Users.UserDict.Values.Where(user => string.Equals(user.Uuid, userId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (users.Length == 0)
                return Task.FromResult((TelegramAssociationResult.UserNotFound, false));
            if (users.Length > 1)
                return Task.FromResult((TelegramAssociationResult.AmbiguousUser, false));
            if (!bot.ChatAssociations.TryAdd(telegramUserId, users[0].Uuid))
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

    /// <summary>Runs a callback with a verified chat's UUID and snapshot under the same write transaction. Do not retain the snapshot or perform external effects inside the callback.</summary>
    public Task<ManagementTokenResult<T>> ExecuteApprovedAsync<T>(long telegramUserId, Func<StorageSnapshot, string, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, uuid) = await ManagementTokenStore.ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            if (status != ManagementTokenStatus.Success) return (new ManagementTokenResult<T>(status), false);
            var (result, changed) = await action(snapshot, uuid!, ct);
            return (new ManagementTokenResult<T>(status, result), changed);
        }, cancellationToken);
    }

    /// <summary>Supplies only live, uniquely resolved and UUID-bound approved associations under the snapshot's write transaction. Do not use the unfiltered snapshot bot associations for authorization.</summary>
    public Task<T> ExecuteWithApprovedAssociationsAsync<T>(Func<StorageSnapshot, IReadOnlyDictionary<long, string>, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var approved = new Dictionary<long, string>();
            foreach (var row in await db.TelegramApprovals.AsNoTracking().ToListAsync(ct))
                if (snapshot.Bot is not null && snapshot.Bot.ChatAssociations.TryGetValue(row.TelegramUserId, out var uuid) && row.UserUuid == uuid && ManagementTokenStore.ResolveUser(snapshot, uuid, out _) == ManagementTokenStatus.Success)
                    approved.Add(row.TelegramUserId, uuid);
            return await action(snapshot, approved, ct);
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
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, userId) = await ManagementTokenStore.ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            if (status != ManagementTokenStatus.Success)
                return (new ManagementTokenResult<OwnedResourceResult?>(status), false);
            var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userId!);
            return (new ManagementTokenResult<OwnedResourceResult?>(status, result), result == OwnedResourceResult.Success);
        }, cancellationToken);
    }
}
