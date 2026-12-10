using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

public enum ManagementTokenStatus
{
    Success, UserNotFound, AmbiguousUser, NotLinked, TokenNotFound, DuplicateName, DuplicateHash
}

public sealed record ManagementTokenResult<T>(ManagementTokenStatus Status, T? Value = default);

/// <summary>Stores only canonical lowercase SHA-256 hashes. Callers must never pass plaintext tokens.</summary>
public sealed class ManagementTokenStore(DbContextOptions<StorageContext> options)
{
    private static void ValidateHash(string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != 64 || hash.Any(c => !(c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Expected a lowercase 64-character SHA-256 hex hash.", nameof(hash));
    }

    private static void ValidateName(string name) => ArgumentException.ThrowIfNullOrWhiteSpace(name);

    public async Task<ManagementTokenStatus> CreateAsync(string userName, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(userName); ValidateName(name); ValidateHash(hash);
        await using var db = new StorageContext(options);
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
        await using var db = new StorageContext(options);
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
        await using var db = new StorageContext(options);
        var (status, userId) = await ResolveNameAsync(db, userName, cancellationToken);
        return new(status, status == ManagementTokenStatus.Success
            ? await ListCoreAsync(db, userId!.Value, cancellationToken)
            : null);
    }

    public async Task<ManagementTokenStatus> CreateForTelegramAsync(long telegramUserId, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(name); ValidateHash(hash);
        await using var db = new StorageContext(options);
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
        await using var db = new StorageContext(options);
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
        await using var db = new StorageContext(options);
        var (status, userId) = await ResolveTelegramAsync(db, telegramUserId, cancellationToken);
        return new(status, status == ManagementTokenStatus.Success
            ? await ListCoreAsync(db, userId!.Value, cancellationToken)
            : null);
    }

    /// <summary>Authenticates a token hash and reads the associated user name.</summary>
    public async Task<ManagementTokenResult<string>> ReadAuthorizedAsync(string hash, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash);
        await using var db = new StorageContext(options);
        var result = await ResolveHashAsync(db, hash, cancellationToken);
        return result.Status == ManagementTokenStatus.Success
            ? new(result.Status, result.UserName)
            : new(result.Status);
    }

    /// <summary>Authenticates a token hash and runs a read-only action with the associated user name.</summary>
    public async Task<ManagementTokenResult<T>> ReadAuthorizedAsync<T>(string hash, Func<string, T> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        var result = await ReadAuthorizedAsync(hash, cancellationToken);
        return result.Status == ManagementTokenStatus.Success
            ? new(result.Status, action(result.Value!))
            : new(result.Status);
    }

    /// <summary>Authenticates a token hash and runs a callback while holding a write transaction.</summary>
    public async Task<ManagementTokenResult<T>> ExecuteAuthorizedAsync<T>(string hash, Func<string, CancellationToken, Task<T>> action, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash);
        ArgumentNullException.ThrowIfNull(action);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await ResolveHashAsync(db, hash, cancellationToken);
        if (result.Status != ManagementTokenStatus.Success)
            return new(result.Status);
        var value = await action(result.UserName!, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(result.Status, value);
    }

    private static async Task<(ManagementTokenStatus Status, string? UserName)> ResolveHashAsync(StorageContext db, string hash, CancellationToken cancellationToken)
    {
        var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, cancellationToken);
        if (token is null)
            return (ManagementTokenStatus.TokenNotFound, null);
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Id == token.UserId)
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken);
        return user is null ? (ManagementTokenStatus.UserNotFound, null) : (ManagementTokenStatus.Success, user);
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

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken ct) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), ct);

    private static async Task<IReadOnlyList<string>> ListCoreAsync(StorageContext db, int userId, CancellationToken ct) =>
        await db.ManagementTokens.AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderBy(x => x.Name)
            .Select(x => x.Name)
            .ToArrayAsync(ct);
}
