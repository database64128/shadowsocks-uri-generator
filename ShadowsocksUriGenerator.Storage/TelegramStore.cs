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

    /// <summary>Runs a callback with a verified chat's delivery secret and snapshot under the same write transaction.</summary>
    public Task<ManagementTokenResult<T>> ExecuteApprovedAsync<T>(long telegramUserId, Func<StorageSnapshot, string, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, userId) = await ManagementTokenStore.ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            if (status != ManagementTokenStatus.Success) return (new ManagementTokenResult<T>(status), false);
            if (!snapshot.Users.TryGetUserById(userId!.Value, out var userEntry)) return (new ManagementTokenResult<T>(ManagementTokenStatus.UserNotFound), false);
            var (result, changed) = await action(snapshot, userEntry.Value.DeliverySecret, ct);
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
                if (snapshot.Bot is not null && snapshot.Bot.ChatAssociations.TryGetValue(row.TelegramUserId, out var userId) && row.UserId == userId &&
                    ManagementTokenStore.ResolveUser(snapshot, userId, out var userName) == ManagementTokenStatus.Success)
                    approved.Add(row.TelegramUserId, snapshot.Users.UserDict[userName!].DeliverySecret);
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
            if (!snapshot.Users.TryGetUserById(userId!.Value, out var userEntry))
                return (new ManagementTokenResult<OwnedResourceResult?>(ManagementTokenStatus.UserNotFound), false);
            var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userEntry.Value.DeliverySecret);
            return (new ManagementTokenResult<OwnedResourceResult?>(status, result), result == OwnedResourceResult.Success);
        }, cancellationToken);
    }
}
