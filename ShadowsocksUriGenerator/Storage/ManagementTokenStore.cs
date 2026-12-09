using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

public enum ManagementTokenStatus
{
    Success, UserNotFound, AmbiguousUser, NotLinked, TokenNotFound, DuplicateName, DuplicateHash
}

public sealed record ManagementTokenResult<T>(ManagementTokenStatus Status, T? Value = default);

/// <summary>Stores only canonical lowercase SHA-256 hashes. Callers must never pass plaintext tokens.</summary>
public sealed class ManagementTokenStore(SnapshotStore store)
{
    private static void ValidateHash(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != 64 || hash.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Expected a lowercase 64-character SHA-256 hex hash.", nameof(hash));
    }

    private static void ValidateName(string name) => ArgumentException.ThrowIfNullOrWhiteSpace(name);

    internal static ManagementTokenStatus ResolveUser(StorageSnapshot snapshot, int userId, out string? userName)
    {
        var matches = snapshot.Users.UserDict.Where(pair => pair.Value.Id == userId).Take(2).ToArray();
        userName = matches.Length == 1 ? matches[0].Key : null;
        return matches.Length switch { 0 => ManagementTokenStatus.UserNotFound, 1 => ManagementTokenStatus.Success, _ => ManagementTokenStatus.AmbiguousUser };
    }

    /// <summary>Legacy snapshot helper used by the remaining CLI and sync paths.</summary>
    internal static (ManagementTokenStatus Status, int? UserId) ResolveTelegram(StorageSnapshot snapshot, long telegramUserId)
    {
        if (telegramUserId <= 0 || snapshot.Bot is null || !snapshot.Bot.ChatAssociations.TryGetValue(telegramUserId, out var userId))
            return (ManagementTokenStatus.NotLinked, null);
        var status = ResolveUser(snapshot, userId, out _);
        return status == ManagementTokenStatus.Success ? (status, userId) : (status, null);
    }

    public async Task<ManagementTokenStatus> CreateAsync(string userName, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(userName); ValidateName(name); ValidateHash(hash);
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, userId) = await ResolveNameAsync(db, userName, cancellationToken);
        if (status != ManagementTokenStatus.Success)
            return status;
        var result = await CreateCoreAsync(db, userId!.Value, name, hash, cancellationToken);
        if (result == ManagementTokenStatus.Success)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<ManagementTokenStatus> RevokeAsync(string userName, string name, CancellationToken cancellationToken = default)
    {
        ValidateName(userName); ValidateName(name);
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, userId) = await ResolveNameAsync(db, userName, cancellationToken);
        if (status != ManagementTokenStatus.Success)
            return status;
        var result = await RevokeCoreAsync(db, userId!.Value, name, cancellationToken);
        if (result == ManagementTokenStatus.Success)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<ManagementTokenResult<IReadOnlyList<string>>> ListAsync(string userName, CancellationToken cancellationToken = default)
    {
        ValidateName(userName);
        await using var db = new StorageContext(store.Options);
        var (status, userId) = await ResolveNameAsync(db, userName, cancellationToken);
        return new(status, status == ManagementTokenStatus.Success
            ? await ListCoreAsync(db, userId!.Value, cancellationToken)
            : null);
    }

    public async Task<ManagementTokenStatus> CreateForTelegramAsync(long telegramUserId, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(name); ValidateHash(hash);
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, userId) = await ResolveTelegramAsync(db, telegramUserId, cancellationToken);
        if (status != ManagementTokenStatus.Success)
            return status;
        var result = await CreateCoreAsync(db, userId!.Value, name, hash, cancellationToken);
        if (result == ManagementTokenStatus.Success)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<ManagementTokenStatus> RevokeForTelegramAsync(long telegramUserId, string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, userId) = await ResolveTelegramAsync(db, telegramUserId, cancellationToken);
        if (status != ManagementTokenStatus.Success)
            return status;
        var result = await RevokeCoreAsync(db, userId!.Value, name, cancellationToken);
        if (result == ManagementTokenStatus.Success)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<ManagementTokenResult<IReadOnlyList<string>>> ListForTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(store.Options);
        var (status, userId) = await ResolveTelegramAsync(db, telegramUserId, cancellationToken);
        return new(status, status == ManagementTokenStatus.Success
            ? await ListCoreAsync(db, userId!.Value, cancellationToken)
            : null);
    }

    /// <summary>Authenticates and reads a consistent snapshot without acquiring the SQLite writer lock. Legacy sync path.</summary>
    public Task<ManagementTokenResult<T>> ReadAuthorizedAsync<T>(string hash, Func<StorageSnapshot, string, T> action, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash); ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteReadTransactionAsync(async (db, snapshot, ct) =>
        {
            var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (token is null) return new ManagementTokenResult<T>(ManagementTokenStatus.TokenNotFound);
            var status = ResolveUser(snapshot, token.UserId, out var userName);
            return status != ManagementTokenStatus.Success ? new ManagementTokenResult<T>(status) : new ManagementTokenResult<T>(status, action(snapshot, userName!));
        }, cancellationToken);
    }

    /// <summary>Authenticates and executes a snapshot mutation under the same write lock. Legacy sync path.</summary>
    public Task<ManagementTokenResult<T>> ExecuteAuthorizedAsync<T>(string hash, Func<StorageSnapshot, string, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash); ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (token is null) return (new ManagementTokenResult<T>(ManagementTokenStatus.TokenNotFound), false);
            var status = ResolveUser(snapshot, token.UserId, out var userName);
            if (status != ManagementTokenStatus.Success) return (new ManagementTokenResult<T>(status), false);
            var (result, changed) = await action(snapshot, userName!, ct);
            return (new ManagementTokenResult<T>(ManagementTokenStatus.Success, result), changed);
        }, cancellationToken);
    }

    private static async Task<(ManagementTokenStatus Status, int? UserId)> ResolveNameAsync(StorageContext db, string name, CancellationToken ct)
    {
        var matches = await db.Users.AsNoTracking()
            .Where(x => x.Name == name)
            .Select(x => x.Id)
            .Take(2)
            .ToArrayAsync(ct);
        return matches.Length switch
        {
            0 => (ManagementTokenStatus.UserNotFound, null),
            1 => (ManagementTokenStatus.Success, matches[0]),
            _ => (ManagementTokenStatus.AmbiguousUser, null),
        };
    }

    private static async Task<(ManagementTokenStatus Status, int? UserId)> ResolveTelegramAsync(StorageContext db, long telegramUserId, CancellationToken ct)
    {
        if (telegramUserId <= 0)
            return (ManagementTokenStatus.NotLinked, null);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, ct);
        if (settings is not { AllowChatAssociation: true })
            return (ManagementTokenStatus.NotLinked, null);
        var userId = await (from association in db.BotAssociations.AsNoTracking()
                            join user in db.Users.AsNoTracking() on association.UserId equals user.Id
                            where association.TelegramUserId == telegramUserId
                            select (int?)user.Id).SingleOrDefaultAsync(ct);
        return userId is null ? (ManagementTokenStatus.NotLinked, null) : (ManagementTokenStatus.Success, userId);
    }

    private static async Task<ManagementTokenStatus> CreateCoreAsync(StorageContext db, int userId, string name, string hash, CancellationToken ct)
    {
        if (await db.ManagementTokens.AnyAsync(x => x.UserId == userId && x.Name == name, ct))
            return ManagementTokenStatus.DuplicateName;
        if (await db.ManagementTokens.AnyAsync(x => x.Hash == hash, ct))
            return ManagementTokenStatus.DuplicateHash;
        db.ManagementTokens.Add(new ManagementTokenRecord { UserId = userId, Name = name, Hash = hash });
        await db.SaveChangesAsync(ct);
        await BumpRevisionAsync(db, ct);
        return ManagementTokenStatus.Success;
    }

    private static async Task<ManagementTokenStatus> RevokeCoreAsync(StorageContext db, int userId, string name, CancellationToken ct)
    {
        int removed = await db.ManagementTokens
            .Where(x => x.UserId == userId && x.Name == name)
            .ExecuteDeleteAsync(ct);
        if (removed != 0)
            await BumpRevisionAsync(db, ct);
        return removed == 0 ? ManagementTokenStatus.TokenNotFound : ManagementTokenStatus.Success;
    }

    private static Task BumpRevisionAsync(StorageContext db, CancellationToken ct) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), ct);

    private static async Task<IReadOnlyList<string>> ListCoreAsync(StorageContext db, int userId, CancellationToken ct) =>
        await db.ManagementTokens.AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderBy(x => x.Name)
            .Select(x => x.Name)
            .ToArrayAsync(ct);
}
