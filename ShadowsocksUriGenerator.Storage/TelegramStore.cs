using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public enum TelegramAssociationResult
{
    Success,
    Disabled,
    UserNotFound,
    AlreadyLinked,
    NotLinked,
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
            if (users.Length != 1)
                return Task.FromResult((TelegramAssociationResult.UserNotFound, false));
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

    public Task<OwnedResourceResult?> ApplyOwnedAsync(long telegramUserId, Func<OwnedResourceManager, string, OwnedResourceResult> operation, CancellationToken cancellationToken = default) =>
        store.ExecuteWriteIfChangedAsync((snapshot, _) =>
        {
            if (snapshot.Bot is null || !snapshot.Bot.ChatAssociations.TryGetValue(telegramUserId, out var userId))
                return Task.FromResult<(OwnedResourceResult?, bool)>((null, false));
            var result = operation(new OwnedResourceManager(snapshot.Users, snapshot.Nodes), userId);
            return Task.FromResult<(OwnedResourceResult?, bool)>((result, result == OwnedResourceResult.Success));
        }, cancellationToken);
}
