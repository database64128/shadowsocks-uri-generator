using Microsoft.EntityFrameworkCore;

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

public sealed record TelegramLinkedUser(int Id, string Name, string DeliverySecret);

/// <summary>Applies Telegram associations and ownership checks directly against the database.</summary>
public sealed class TelegramStore(DbContextOptions<StorageContext> options)
{
    public async Task<ManagementTokenResult<TelegramLinkedUser>> GetLinkedUserAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var user = await FindLinkedUserAsync(db, telegramUserId, cancellationToken);
        return user is null
            ? new(ManagementTokenStatus.NotLinked)
            : new(ManagementTokenStatus.Success, user);
    }

    /// <summary>Resolves the linked user and runs a callback while holding a write transaction.</summary>
    public async Task<ManagementTokenResult<T>> ExecuteLinkedAsync<T>(long telegramUserId, Func<TelegramLinkedUser, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await FindLinkedUserAsync(db, telegramUserId, cancellationToken);
        if (user is null)
            return new(ManagementTokenStatus.NotLinked);
        var value = await action(user, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(ManagementTokenStatus.Success, value);
    }

    private static async Task<TelegramLinkedUser?> FindLinkedUserAsync(StorageContext db, long telegramUserId, CancellationToken cancellationToken) =>
        await (from association in db.BotAssociations.AsNoTracking()
               join candidate in db.Users.AsNoTracking() on association.UserId equals candidate.Id
               where association.TelegramUserId == telegramUserId
               select new TelegramLinkedUser(candidate.Id, candidate.Name, candidate.DeliverySecret))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<TelegramAssociationResult> LinkAsync(long telegramUserId, string deliverySecret, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is { AllowChatAssociation: false })
            return TelegramAssociationResult.Disabled;
        if (settings is null)
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, AllowChatAssociation = true });

        var users = await db.Users.AsNoTracking()
            .Where(x => EF.Functions.Collate(x.DeliverySecret, "NOCASE") == deliverySecret)
            .Select(x => new { x.Id, x.DeliverySecret })
            .Take(2)
            .ToArrayAsync(cancellationToken);
        if (users.Length == 0)
            return TelegramAssociationResult.UserNotFound;
        if (users.Length > 1)
            return TelegramAssociationResult.AmbiguousUser;

        int userId = users[0].Id;
        if (await db.BotAssociations.AsNoTracking().AnyAsync(x => x.TelegramUserId == telegramUserId, cancellationToken))
            return TelegramAssociationResult.AlreadyLinked;
        db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramUserId, UserId = userId });
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TelegramAssociationResult.Success;
    }

    public async Task<TelegramAssociationResult> LinkByUserIdAsync(long telegramUserId, int userId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is { AllowChatAssociation: false })
            return TelegramAssociationResult.Disabled;
        if (settings is null)
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, AllowChatAssociation = true });
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return TelegramAssociationResult.UserNotFound;
        if (await db.BotAssociations.AsNoTracking().AnyAsync(x => x.TelegramUserId == telegramUserId, cancellationToken))
            return TelegramAssociationResult.AlreadyLinked;

        db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramUserId, UserId = userId });
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TelegramAssociationResult.Success;
    }

    public async Task<TelegramAssociationResult> UnlinkAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is { AllowChatAssociation: false })
            return TelegramAssociationResult.Disabled;
        int removed = await db.BotAssociations.Where(x => x.TelegramUserId == telegramUserId).ExecuteDeleteAsync(cancellationToken);
        if (removed == 0)
            return TelegramAssociationResult.NotLinked;
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TelegramAssociationResult.Success;
    }

    /// <summary>Lists all Telegram associations for operator inspection. Reading is independent of the bot's self-service switch.</summary>
    public async Task<IReadOnlyList<TelegramAssociationInfo>> ListAssociationsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from association in db.BotAssociations.AsNoTracking()
                      join user in db.Users.AsNoTracking() on association.UserId equals user.Id
                      orderby association.TelegramUserId
                      select new TelegramAssociationInfo(association.TelegramUserId, user.Id, user.Name))
            .ToArrayAsync(cancellationToken);
    }

    /// <summary>Removes an association on behalf of an operator. This is not gated by the bot's self-service switch.</summary>
    public async Task<bool> RemoveAssociationAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int removed = await db.BotAssociations.Where(x => x.TelegramUserId == telegramUserId).ExecuteDeleteAsync(cancellationToken);
        if (removed == 0)
            return false;
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
