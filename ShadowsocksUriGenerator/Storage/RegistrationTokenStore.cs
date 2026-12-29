using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes the outcome of a registration, bot-link, or delivery-secret operation.</summary>
public enum RegistrationTokenStatus
{
    /// <summary>The operation succeeded.</summary>
    Success,

    /// <summary>The provided token was malformed or not found.</summary>
    InvalidToken,

    /// <summary>The provided token has expired.</summary>
    Expired,

    /// <summary>The target user does not exist.</summary>
    UserNotFound,

    /// <summary>The requested username is invalid.</summary>
    InvalidUsername,

    /// <summary>The requested username is already in use.</summary>
    UsernameTaken,

    /// <summary>The Telegram chat is already linked to another user.</summary>
    ChatAlreadyLinked,

    /// <summary>The user is already linked to a Telegram chat.</summary>
    UserAlreadyLinked,

    /// <summary>The Telegram chat is not linked to any user.</summary>
    NotLinked,

    /// <summary>The requested operation is disabled.</summary>
    Disabled,

    /// <summary>The provided Telegram user ID is invalid.</summary>
    InvalidTelegramId,
}

/// <summary>Represents a newly issued registration or bot-link token and its expiration time.</summary>
public sealed record IssuedRegistrationToken(string Token, DateTimeOffset ExpiresAt);

/// <summary>Represents the result of redeeming a registration or bot-link token.</summary>
public sealed record RegistrationTokenResult(RegistrationTokenStatus Status, int? UserId = null, string? ManagementToken = null);

/// <summary>Represents the result of rotating a user's delivery secret.</summary>
public sealed record DeliverySecretRotationResult(
    RegistrationTokenStatus Status,
    string? DeliverySecret = null,
    int? UserId = null,
    string? UserName = null);

/// <summary>Single-use registration and Telegram linking credentials. Authorization of administrator operations is the caller's responsibility.</summary>
public sealed class RegistrationTokenStore(DbContextOptions<StorageContext> options, TimeProvider? timeProvider = null)
{
    private const string Registration = "registration";
    private const string BotLink = "bot-link";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private static readonly TimeSpan DefaultRegistrationLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan MaximumRegistrationLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan BotLinkLifetime = TimeSpan.FromHours(1);

    // Called by schema initialization and upgrade within the caller's transaction.
    internal static Task EnsureSchemaAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "bearer_tokens" (
                token_hash BLOB PRIMARY KEY NOT NULL CHECK(length(token_hash)=32),
                purpose TEXT NOT NULL,
                owner_user_id INTEGER NULL REFERENCES "Users"(Id) ON DELETE CASCADE,
                expires_at INTEGER NOT NULL,
                CHECK((purpose='registration' AND owner_user_id IS NULL) OR (purpose='bot-link' AND owner_user_id IS NOT NULL))
            );
            CREATE INDEX IF NOT EXISTS IX_bearer_tokens_owner_user_id ON bearer_tokens (owner_user_id);
            """, cancellationToken);

    /// <summary>Creates an administrator-issued registration credential. Expiry is bounded to one second through seven days.</summary>
    public async Task<IssuedRegistrationToken> IssueRegistrationAsync(TimeSpan? lifetime = null, CancellationToken cancellationToken = default)
    {
        var duration = lifetime ?? DefaultRegistrationLifetime;
        if (duration < TimeSpan.FromSeconds(1) || duration > MaximumRegistrationLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        await using var db = new StorageContext(options);
        return await IssueCoreAsync(db, Registration, null, duration, cancellationToken);
    }

    /// <summary>Creates a link credential for an already authenticated user. Caller must authenticate and authorize the ID.</summary>
    public async Task<RegistrationTokenResultWithToken> IssueBotLinkAsync(int authenticatedUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Id == authenticatedUserId)
            .Select(x => new { x.Id, x.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return new(RegistrationTokenStatus.UserNotFound);
        var issued = await IssueCoreAsync(db, BotLink, authenticatedUserId, BotLinkLifetime, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(RegistrationTokenStatus.Success, issued, user.Id, user.Name);
    }

    /// <summary>Authenticates a management bearer and issues a link credential under the same writer lock.</summary>
    public async Task<RegistrationTokenResultWithToken> IssueBotLinkAuthorizedAsync(string managementBearer, CancellationToken cancellationToken = default)
    {
        var hash = managementBearer is null ? null : ManagementToken.HashBearer(managementBearer);
        if (hash is null)
            return new(RegistrationTokenStatus.InvalidToken);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await (from token in db.ManagementTokens.AsNoTracking()
                          join candidate in db.Users.AsNoTracking() on token.UserId equals candidate.Id
                          where token.Hash == hash
                          select new { candidate.Id, candidate.Name }).SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return new(RegistrationTokenStatus.InvalidToken);
        var issued = await IssueCoreAsync(db, BotLink, user.Id, BotLinkLifetime, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(RegistrationTokenStatus.Success, issued, user.Id, user.Name);
    }

    /// <summary>Rotates the delivery secret after authenticating the management bearer within the write transaction.</summary>
    public async Task<DeliverySecretRotationResult> RotateDeliverySecretAuthorizedAsync(string managementBearer, CancellationToken cancellationToken = default)
    {
        var bearerHash = managementBearer is null ? null : ManagementToken.HashBearer(managementBearer);
        if (bearerHash is null)
            return new(RegistrationTokenStatus.InvalidToken);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await (from token in db.ManagementTokens.AsNoTracking()
                          join candidate in db.Users.AsNoTracking() on token.UserId equals candidate.Id
                          where token.Hash == bearerHash
                          select new { candidate.Id, candidate.Name }).SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return new(RegistrationTokenStatus.InvalidToken);
        return await RotateAsync(db, user.Id, user.Name, cancellationToken);
    }

    /// <summary>Rotates the delivery secret of a currently linked Telegram association.</summary>
    public async Task<DeliverySecretRotationResult> RotateDeliverySecretForTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        if (telegramUserId <= 0)
            return new(RegistrationTokenStatus.InvalidTelegramId);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await (from association in db.BotAssociations.AsNoTracking()
                          join candidate in db.Users.AsNoTracking() on association.UserId equals candidate.Id
                          where association.TelegramUserId == telegramUserId
                          select new { candidate.Id, candidate.Name }).SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return new(RegistrationTokenStatus.NotLinked);
        return await RotateAsync(db, user.Id, user.Name, cancellationToken);
    }

    private static async Task<DeliverySecretRotationResult> RotateAsync(StorageContext db, int userId, string userName, CancellationToken ct)
    {
        var secret = DeliverySecretGenerator.Generate();
        int updated = await db.Users.Where(x => x.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeliverySecret, secret), ct);
        if (updated == 0)
            return new(RegistrationTokenStatus.UserNotFound);
        await BumpRevisionAsync(db, ct);
        await db.Database.CurrentTransaction!.CommitAsync(ct);
        return new(RegistrationTokenStatus.Success, secret, userId, userName);
    }

    /// <summary>Consumes a registration token and creates a user and management credential atomically. An optional Telegram chat is linked in the same transaction.</summary>
    public async Task<RegistrationTokenResult> RedeemRegistrationAsync(string token, string username, long? telegramUserId = null, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(username))
            return new(RegistrationTokenStatus.InvalidUsername);
        if (telegramUserId is <= 0)
            return new(RegistrationTokenStatus.InvalidTelegramId);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, hash, _) = await FindAsync(db, token, Registration, cancellationToken);
        if (status != RegistrationTokenStatus.Success)
            return new(status);
        if (await db.Users.AnyAsync(x => x.Name == username, cancellationToken)
            || await MembershipRemoteNames.IsReservedAsync(db, username, null, cancellationToken))
            return new(RegistrationTokenStatus.UsernameTaken);
        if (telegramUserId is long chat && await db.BotAssociations.AnyAsync(x => x.TelegramUserId == chat, cancellationToken))
            return new(RegistrationTokenStatus.ChatAlreadyLinked);

        var user = new UserRecord { Name = username, DeliverySecret = DeliverySecretGenerator.Generate() };
        db.Users.Add(user);
        await db.SaveChangesAsync(cancellationToken);
        int userId = user.Id;
        int[] publicGroupIds = await db.Groups.AsNoTracking()
            .Where(x => x.IsPublic)
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);
        if (publicGroupIds.Length > 0)
        {
            var usedRemoteNamesByGroup = await MembershipRemoteNames.LoadGroupsAsync(db, publicGroupIds, cancellationToken);
            foreach (int groupId in publicGroupIds)
                db.Memberships.Add(MembershipRemoteNames.Create(userId, groupId, username, usedRemoteNamesByGroup[groupId]));
        }
        var (managementToken, managementHash) = ManagementToken.Generate();
        db.ManagementTokens.Add(new ManagementTokenRecord { UserId = userId, Name = "registration", Hash = managementHash });
        if (telegramUserId is long telegramId)
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserId = userId });
        await db.SaveChangesAsync(cancellationToken);
        await DeleteAsync(db, hash!, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(RegistrationTokenStatus.Success, userId, managementToken);
    }

    /// <summary>Consumes a link token and atomically creates a live Telegram association.</summary>
    public async Task<RegistrationTokenResult> RedeemBotLinkAsync(string token, long telegramUserId, CancellationToken cancellationToken = default)
    {
        if (telegramUserId <= 0)
            return new(RegistrationTokenStatus.InvalidTelegramId);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (status, hash, ownerId) = await FindAsync(db, token, BotLink, cancellationToken);
        if (status != RegistrationTokenStatus.Success)
            return new(status);
        if (ownerId is not int id || !await db.Users.AsNoTracking().AnyAsync(x => x.Id == id, cancellationToken))
            return new(RegistrationTokenStatus.UserNotFound);
        var existing = await db.BotAssociations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TelegramUserId == telegramUserId, cancellationToken);
        if (existing is not null)
        {
            if (existing.UserId != id)
                return new(RegistrationTokenStatus.ChatAlreadyLinked);
            await DeleteAsync(db, hash!, cancellationToken);
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(RegistrationTokenStatus.Success, id);
        }
        if (await db.BotAssociations.AnyAsync(x => x.UserId == id, cancellationToken))
            return new(RegistrationTokenStatus.UserAlreadyLinked);
        db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramUserId, UserId = id });
        await db.SaveChangesAsync(cancellationToken);
        await DeleteAsync(db, hash!, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(RegistrationTokenStatus.Success, id);
    }

    private async Task<IssuedRegistrationToken> IssueCoreAsync(StorageContext db, string purpose, int? ownerId, TimeSpan duration, CancellationToken ct)
    {
        await DeleteExpiredAsync(db, ct);
        var (token, hash) = ManagementToken.Generate();
        long expiresAtSeconds = clock.GetUtcNow().Add(duration).ToUnixTimeSeconds();
        var expires = DateTimeOffset.FromUnixTimeSeconds(expiresAtSeconds);
        await db.Database.ExecuteSqlAsync($"INSERT INTO bearer_tokens (token_hash, purpose, owner_user_id, expires_at) VALUES ({Convert.FromHexString(hash)}, {purpose}, {ownerId}, {expiresAtSeconds})", ct);
        return new IssuedRegistrationToken(token, expires);
    }

    private Task<int> DeleteExpiredAsync(StorageContext db, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"DELETE FROM bearer_tokens WHERE expires_at <= {clock.GetUtcNow().ToUnixTimeSeconds()}", ct);

    private async Task<(RegistrationTokenStatus Status, byte[]? Hash, int? OwnerId)> FindAsync(StorageContext db, string? token, string purpose, CancellationToken ct)
    {
        var encodedHash = token is null ? null : ManagementToken.HashBearer(token);
        if (encodedHash is null) return (RegistrationTokenStatus.InvalidToken, null, null);
        var hash = Convert.FromHexString(encodedHash);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT owner_user_id, expires_at FROM bearer_tokens WHERE token_hash = @hash AND purpose = @purpose";
        AddParameter(command, "@hash", hash);
        AddParameter(command, "@purpose", purpose);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (RegistrationTokenStatus.InvalidToken, null, null);
        int? owner = reader.IsDBNull(0) ? null : checked((int)reader.GetInt64(0));
        return reader.GetInt64(1) <= clock.GetUtcNow().ToUnixTimeSeconds()
            ? (RegistrationTokenStatus.Expired, null, null)
            : (RegistrationTokenStatus.Success, hash, owner);
    }

    private static Task<int> DeleteAsync(StorageContext db, byte[] hash, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"DELETE FROM bearer_tokens WHERE token_hash = {hash}", ct);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken ct) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), ct);

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

/// <summary>Represents the result of issuing a registration or bot-link token.</summary>
public sealed record RegistrationTokenResultWithToken(
    RegistrationTokenStatus Status,
    IssuedRegistrationToken? Value = null,
    int? UserId = null,
    string? UserName = null);
