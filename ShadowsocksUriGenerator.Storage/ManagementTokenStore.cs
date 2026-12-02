using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public enum ManagementTokenStatus
{
    Success, UserNotFound, AmbiguousUser, NotLinked, Unapproved, TokenNotFound, DuplicateName, DuplicateHash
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

    internal static ManagementTokenStatus ResolveUser(StorageSnapshot snapshot, string uuid, out string? userName)
    {
        var matches = snapshot.Users.UserDict.Where(pair => string.Equals(pair.Value.Uuid, uuid, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        userName = matches.Length == 1 ? matches[0].Key : null;
        return matches.Length switch { 0 => ManagementTokenStatus.UserNotFound, 1 => ManagementTokenStatus.Success, _ => ManagementTokenStatus.AmbiguousUser };
    }

    private static ManagementTokenStatus ResolveName(StorageSnapshot snapshot, string name, out string? uuid)
    {
        uuid = null;
        if (!snapshot.Users.UserDict.TryGetValue(name, out var user)) return ManagementTokenStatus.UserNotFound;
        var status = ResolveUser(snapshot, user.Uuid, out _);
        if (status == ManagementTokenStatus.Success) uuid = user.Uuid;
        return status;
    }

    internal static async Task<(ManagementTokenStatus Status, string? Uuid)> ResolveTelegramAsync(StorageContext db, StorageSnapshot snapshot, long telegramUserId, CancellationToken token)
    {
        if (snapshot.Bot is null || !snapshot.Bot.ChatAssociations.TryGetValue(telegramUserId, out var uuid))
            return (ManagementTokenStatus.NotLinked, null);
        var status = ResolveUser(snapshot, uuid, out _);
        if (status != ManagementTokenStatus.Success) return (status, null);
        var approval = await db.TelegramApprovals.AsNoTracking().SingleOrDefaultAsync(x => x.TelegramUserId == telegramUserId, token);
        return approval is not null && approval.UserUuid == uuid ? (ManagementTokenStatus.Success, uuid) : (ManagementTokenStatus.Unapproved, null);
    }

    /// <summary>Administrator binds approval to the current association and explicitly named user.</summary>
    public Task<ManagementTokenStatus> SetTelegramApprovalAsync(long telegramUserId, string userName, bool approved, CancellationToken cancellationToken = default)
    {
        ValidateName(userName);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var status = ResolveName(snapshot, userName, out var uuid);
            if (status != ManagementTokenStatus.Success) return (status, false);
            if (snapshot.Bot is null || !snapshot.Bot.ChatAssociations.TryGetValue(telegramUserId, out var linked) || !string.Equals(linked, uuid, StringComparison.OrdinalIgnoreCase))
                return (ManagementTokenStatus.NotLinked, false);
            var existing = await db.TelegramApprovals.SingleOrDefaultAsync(x => x.TelegramUserId == telegramUserId, ct);
            if (approved)
            {
                if (existing is not null && existing.UserUuid == linked) return (ManagementTokenStatus.Success, false);
                if (existing is null) db.TelegramApprovals.Add(new TelegramApprovalRecord { TelegramUserId = telegramUserId, UserUuid = linked });
                else existing.UserUuid = linked;
            }
            else
            {
                if (existing is null) return (ManagementTokenStatus.Success, false);
                db.TelegramApprovals.Remove(existing);
            }
            return (ManagementTokenStatus.Success, true);
        }, cancellationToken);
    }

    public Task<ManagementTokenStatus> CreateAsync(string userName, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(userName); ValidateName(name); ValidateHash(hash);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var status = ResolveName(snapshot, userName, out var uuid);
            return status != ManagementTokenStatus.Success ? (status, false) : await CreateCoreAsync(db, uuid!, name, hash, ct);
        }, cancellationToken);
    }

    public Task<ManagementTokenStatus> RevokeAsync(string userName, string name, CancellationToken cancellationToken = default)
    {
        ValidateName(userName); ValidateName(name);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var status = ResolveName(snapshot, userName, out var uuid);
            return status != ManagementTokenStatus.Success ? (status, false) : await RevokeCoreAsync(db, uuid!, name, ct);
        }, cancellationToken);
    }

    public Task<ManagementTokenResult<IReadOnlyList<string>>> ListAsync(string userName, CancellationToken cancellationToken = default)
    {
        ValidateName(userName);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var status = ResolveName(snapshot, userName, out var uuid);
            return (new ManagementTokenResult<IReadOnlyList<string>>(status, status == ManagementTokenStatus.Success ? await ListCoreAsync(db, uuid!, ct) : null), false);
        }, cancellationToken);
    }

    public Task<ManagementTokenStatus> CreateForTelegramAsync(long telegramUserId, string name, string hash, CancellationToken cancellationToken = default)
    {
        ValidateName(name); ValidateHash(hash);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, uuid) = await ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            return status != ManagementTokenStatus.Success ? (status, false) : await CreateCoreAsync(db, uuid!, name, hash, ct);
        }, cancellationToken);
    }

    public Task<ManagementTokenStatus> RevokeForTelegramAsync(long telegramUserId, string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, uuid) = await ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            return status != ManagementTokenStatus.Success ? (status, false) : await RevokeCoreAsync(db, uuid!, name, ct);
        }, cancellationToken);
    }

    public Task<ManagementTokenResult<IReadOnlyList<string>>> ListForTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default) =>
        store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, uuid) = await ResolveTelegramAsync(db, snapshot, telegramUserId, ct);
            return (new ManagementTokenResult<IReadOnlyList<string>>(status, status == ManagementTokenStatus.Success ? await ListCoreAsync(db, uuid!, ct) : null), false);
        }, cancellationToken);

    /// <summary>Authenticates and reads a consistent snapshot without acquiring the SQLite writer lock.</summary>
    public Task<ManagementTokenResult<T>> ReadAuthorizedAsync<T>(string hash, Func<StorageSnapshot, string, T> action, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash); ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteReadTransactionAsync(async (db, snapshot, ct) =>
        {
            var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (token is null) return new ManagementTokenResult<T>(ManagementTokenStatus.TokenNotFound);
            var status = ResolveUser(snapshot, token.UserUuid, out var userName);
            return status != ManagementTokenStatus.Success ? new ManagementTokenResult<T>(status) : new ManagementTokenResult<T>(status, action(snapshot, userName!));
        }, cancellationToken);
    }

    /// <summary>Authenticates and executes a snapshot mutation under the same write lock. The callback reports whether to save the snapshot; it must not retain or dispose it.</summary>
    public Task<ManagementTokenResult<T>> ExecuteAuthorizedAsync<T>(string hash, Func<StorageSnapshot, string, CancellationToken, Task<(T Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ValidateHash(hash); ArgumentNullException.ThrowIfNull(action);
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (token is null) return (new ManagementTokenResult<T>(ManagementTokenStatus.TokenNotFound), false);
            var status = ResolveUser(snapshot, token.UserUuid, out var userName);
            if (status != ManagementTokenStatus.Success) return (new ManagementTokenResult<T>(status), false);
            var (result, changed) = await action(snapshot, userName!, ct);
            return (new ManagementTokenResult<T>(ManagementTokenStatus.Success, result), changed);
        }, cancellationToken);
    }

    private static async Task<(ManagementTokenStatus, bool)> CreateCoreAsync(StorageContext db, string uuid, string name, string hash, CancellationToken ct)
    {
        var tokens = await db.ManagementTokens.AsNoTracking().ToListAsync(ct);
        if (tokens.Any(x => string.Equals(x.UserUuid, uuid, StringComparison.OrdinalIgnoreCase) && x.Name == name)) return (ManagementTokenStatus.DuplicateName, false);
        if (tokens.Any(x => x.Hash == hash)) return (ManagementTokenStatus.DuplicateHash, false);
        db.ManagementTokens.Add(new ManagementTokenRecord { UserUuid = uuid, Name = name, Hash = hash });
        return (ManagementTokenStatus.Success, true);
    }

    private static async Task<(ManagementTokenStatus, bool)> RevokeCoreAsync(StorageContext db, string uuid, string name, CancellationToken ct)
    {
        var tokens = await db.ManagementTokens.Where(x => x.Name == name).ToListAsync(ct);
        var token = tokens.SingleOrDefault(x => string.Equals(x.UserUuid, uuid, StringComparison.OrdinalIgnoreCase));
        if (token is null) return (ManagementTokenStatus.TokenNotFound, false);
        db.ManagementTokens.Remove(token);
        return (ManagementTokenStatus.Success, true);
    }

    private static async Task<IReadOnlyList<string>> ListCoreAsync(StorageContext db, string uuid, CancellationToken ct) =>
        (await db.ManagementTokens.AsNoTracking().ToListAsync(ct)).Where(x => string.Equals(x.UserUuid, uuid, StringComparison.OrdinalIgnoreCase)).Select(x => x.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();
}
