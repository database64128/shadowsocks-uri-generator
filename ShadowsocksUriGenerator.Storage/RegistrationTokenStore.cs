using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public enum RegistrationTokenStatus
{
    Success, InvalidToken, Expired, UserNotFound, InvalidUsername, UsernameTaken, ChatAlreadyLinked, UserAlreadyLinked, NotLinked, Unapproved, Disabled, InvalidTelegramId
}

public sealed record IssuedRegistrationToken(string Token, DateTimeOffset ExpiresAt);
public sealed record RegistrationTokenResult(RegistrationTokenStatus Status, int? UserId = null, string? ManagementToken = null);
public sealed record DeliverySecretRotationResult(RegistrationTokenStatus Status, string? DeliverySecret = null);

/// <summary>Single-use registration and Telegram linking credentials. Authorization of administrator operations is the caller's responsibility.</summary>
public sealed class RegistrationTokenStore(SnapshotStore store, TimeProvider? timeProvider = null)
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
            CREATE TABLE IF NOT EXISTS bearer_tokens (
                token_hash BLOB PRIMARY KEY NOT NULL CHECK(length(token_hash)=32),
                purpose TEXT NOT NULL,
                owner_user_id INTEGER NULL REFERENCES Users(Id) ON DELETE CASCADE,
                expires_at INTEGER NOT NULL,
                CHECK((purpose='registration' AND owner_user_id IS NULL) OR (purpose='bot-link' AND owner_user_id IS NOT NULL))
            );
            """, cancellationToken);

    /// <summary>Creates an administrator-issued registration credential. Expiry is bounded to one second through seven days.</summary>
    public Task<IssuedRegistrationToken> IssueRegistrationAsync(TimeSpan? lifetime = null, CancellationToken cancellationToken = default)
    {
        var duration = lifetime ?? DefaultRegistrationLifetime;
        if (duration < TimeSpan.FromSeconds(1) || duration > MaximumRegistrationLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        return store.ExecuteTransactionAsync(async (db, _, ct) => (await IssueCoreAsync(db, Registration, null, duration, ct), false), cancellationToken);
    }

    /// <summary>Creates a link credential for an already authenticated user. Caller must authenticate and authorize the ID.</summary>
    public Task<RegistrationTokenResultWithToken> IssueBotLinkAsync(int authenticatedUserId, CancellationToken cancellationToken = default) =>
        store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            if (!snapshot.Users.TryGetUserById(authenticatedUserId, out _))
                return (new RegistrationTokenResultWithToken(RegistrationTokenStatus.UserNotFound), false);
            return (new RegistrationTokenResultWithToken(RegistrationTokenStatus.Success, await IssueCoreAsync(db, BotLink, authenticatedUserId, BotLinkLifetime, ct)), false);
        }, cancellationToken);

    /// <summary>Authenticates a management bearer and issues a link credential under the same writer lock.</summary>
    public Task<RegistrationTokenResultWithToken> IssueBotLinkAuthorizedAsync(string managementBearer, CancellationToken cancellationToken = default)
    {
        var hash = managementBearer is null ? null : ManagementToken.HashBearer(managementBearer);
        if (hash is null) return Task.FromResult(new RegistrationTokenResultWithToken(RegistrationTokenStatus.InvalidToken));
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var management = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (management is null) return (new RegistrationTokenResultWithToken(RegistrationTokenStatus.InvalidToken), false);
            if (!snapshot.Users.TryGetUserById(management.UserId, out _)) return (new RegistrationTokenResultWithToken(RegistrationTokenStatus.UserNotFound), false);
            return (new RegistrationTokenResultWithToken(RegistrationTokenStatus.Success, await IssueCoreAsync(db, BotLink, management.UserId, BotLinkLifetime, ct)), false);
        }, cancellationToken);
    }

    /// <summary>Rotates the delivery secret after authenticating the management bearer within the write transaction. Static-file cleanup cannot be rolled back if the database commit fails.</summary>
    public Task<DeliverySecretRotationResult> RotateDeliverySecretAuthorizedAsync(string managementBearer, CancellationToken cancellationToken = default)
    {
        var hash = managementBearer is null ? null : ManagementToken.HashBearer(managementBearer);
        if (hash is null) return Task.FromResult(new DeliverySecretRotationResult(RegistrationTokenStatus.InvalidToken));
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var token = await db.ManagementTokens.AsNoTracking().SingleOrDefaultAsync(x => x.Hash == hash, ct);
            if (token is null) return (new DeliverySecretRotationResult(RegistrationTokenStatus.InvalidToken), false);
            if (!snapshot.Users.TryGetUserById(token.UserId, out var user)) return (new DeliverySecretRotationResult(RegistrationTokenStatus.UserNotFound), false);
            var secret = snapshot.Users.RotateDeliverySecret(user.Key, snapshot.Settings);
            return (new DeliverySecretRotationResult(RegistrationTokenStatus.Success, secret), true);
        }, cancellationToken);
    }

    /// <summary>Rotates the delivery secret of a currently approved Telegram association. Static-file cleanup cannot be rolled back if the database commit fails.</summary>
    public Task<DeliverySecretRotationResult> RotateDeliverySecretForTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default) =>
        telegramUserId <= 0 ? Task.FromResult(new DeliverySecretRotationResult(RegistrationTokenStatus.InvalidTelegramId)) :
        store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            if (snapshot.Bot is null || !snapshot.Bot.ChatAssociations.TryGetValue(telegramUserId, out var userId))
                return (new DeliverySecretRotationResult(RegistrationTokenStatus.NotLinked), false);
            var approval = await db.TelegramApprovals.AsNoTracking().SingleOrDefaultAsync(x => x.TelegramUserId == telegramUserId, ct);
            if (approval is null || approval.UserId != userId) return (new DeliverySecretRotationResult(RegistrationTokenStatus.Unapproved), false);
            if (!snapshot.Users.TryGetUserById(userId, out var user)) return (new DeliverySecretRotationResult(RegistrationTokenStatus.UserNotFound), false);
            var secret = snapshot.Users.RotateDeliverySecret(user.Key, snapshot.Settings);
            return (new DeliverySecretRotationResult(RegistrationTokenStatus.Success, secret), true);
        }, cancellationToken);

    /// <summary>Consumes a registration token and creates a user and management credential atomically. An optional Telegram chat is linked and approved in the same transaction.</summary>
    public Task<RegistrationTokenResult> RedeemRegistrationAsync(string token, string username, long? telegramUserId = null, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsSafeFileComponent(username))
            return Task.FromResult(new RegistrationTokenResult(RegistrationTokenStatus.InvalidUsername));
        if (telegramUserId is <= 0)
            return Task.FromResult(new RegistrationTokenResult(RegistrationTokenStatus.InvalidTelegramId));
        return store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, hash, _) = await FindAsync(db, token, Registration, ct);
            if (status != RegistrationTokenStatus.Success) return (new RegistrationTokenResult(status), false);
            if (telegramUserId.HasValue && snapshot.Bot is { AllowChatAssociation: false })
                return (new RegistrationTokenResult(RegistrationTokenStatus.Disabled), false);
            if (snapshot.Users.UserDict.Keys.Any(existing => string.Equals(existing, username, StringComparison.OrdinalIgnoreCase)))
                return (new RegistrationTokenResult(RegistrationTokenStatus.UsernameTaken), false);
            if (telegramUserId is long chat && snapshot.Bot?.ChatAssociations.ContainsKey(chat) == true)
                return (new RegistrationTokenResult(RegistrationTokenStatus.ChatAlreadyLinked), false);
            snapshot.Users.AddUser(username);
            var user = snapshot.Users.UserDict[username];
            var (managementToken, managementHash) = ManagementToken.Generate();
            db.ManagementTokens.Add(new ManagementTokenRecord { UserId = user.Id, Name = "registration", Hash = managementHash });
            if (telegramUserId is long telegramId)
            {
                var bot = snapshot.Bot ??= new BotData();
                bot.ChatAssociations.Add(telegramId, user.Id);
                var approval = await db.TelegramApprovals.SingleOrDefaultAsync(x => x.TelegramUserId == telegramId, ct);
                if (approval is null) db.TelegramApprovals.Add(new TelegramApprovalRecord { TelegramUserId = telegramId, UserId = user.Id });
                else approval.UserId = user.Id;
            }
            await DeleteAsync(db, hash!, ct);
            return (new RegistrationTokenResult(RegistrationTokenStatus.Success, user.Id, managementToken), true);
        }, cancellationToken);
    }

    /// <summary>Consumes a link token and atomically creates an approved Telegram association.</summary>
    public Task<RegistrationTokenResult> RedeemBotLinkAsync(string token, long telegramUserId, CancellationToken cancellationToken = default) =>
        telegramUserId <= 0 ? Task.FromResult(new RegistrationTokenResult(RegistrationTokenStatus.InvalidTelegramId)) :
        store.ExecuteTransactionAsync(async (db, snapshot, ct) =>
        {
            var (status, hash, ownerId) = await FindAsync(db, token, BotLink, ct);
            if (status != RegistrationTokenStatus.Success) return (new RegistrationTokenResult(status), false);
            if (snapshot.Bot is { AllowChatAssociation: false }) return (new RegistrationTokenResult(RegistrationTokenStatus.Disabled), false);
            if (ownerId is not int id || !snapshot.Users.TryGetUserById(id, out _)) return (new RegistrationTokenResult(RegistrationTokenStatus.UserNotFound), false);
            var bot = snapshot.Bot ?? new BotData();
            bool alreadyAssociated = bot.ChatAssociations.TryGetValue(telegramUserId, out var linkedId);
            if (alreadyAssociated && linkedId != id) return (new RegistrationTokenResult(RegistrationTokenStatus.ChatAlreadyLinked), false);
            if (bot.ChatAssociations.Any(x => x.Key != telegramUserId && x.Value == id)) return (new RegistrationTokenResult(RegistrationTokenStatus.UserAlreadyLinked), false);
            var existingApproval = await db.TelegramApprovals.SingleOrDefaultAsync(x => x.TelegramUserId == telegramUserId, ct);
            if (alreadyAssociated && existingApproval?.UserId == id) return (new RegistrationTokenResult(RegistrationTokenStatus.ChatAlreadyLinked), false);
            snapshot.Bot = bot;
            if (!alreadyAssociated) bot.ChatAssociations.Add(telegramUserId, id);
            if (existingApproval is null) db.TelegramApprovals.Add(new TelegramApprovalRecord { TelegramUserId = telegramUserId, UserId = id });
            else existingApproval.UserId = id;
            await DeleteAsync(db, hash!, ct);
            return (new RegistrationTokenResult(RegistrationTokenStatus.Success, id), true);
        }, cancellationToken);

    private async Task<IssuedRegistrationToken> IssueCoreAsync(StorageContext db, string purpose, int? ownerId, TimeSpan duration, CancellationToken ct)
    {
        var (token, hash) = ManagementToken.Generate();
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().Add(duration).ToUnixTimeMilliseconds());
        await db.Database.ExecuteSqlAsync($"INSERT INTO bearer_tokens (token_hash, purpose, owner_user_id, expires_at) VALUES ({Convert.FromHexString(hash)}, {purpose}, {ownerId}, {expires.ToUnixTimeMilliseconds()})", ct);
        return new IssuedRegistrationToken(token, expires);
    }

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
        return reader.GetInt64(1) <= clock.GetUtcNow().ToUnixTimeMilliseconds()
            ? (RegistrationTokenStatus.Expired, null, null)
            : (RegistrationTokenStatus.Success, hash, owner);
    }

    private static Task<int> DeleteAsync(StorageContext db, byte[] hash, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"DELETE FROM bearer_tokens WHERE token_hash = {hash}", ct);

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}

public sealed record RegistrationTokenResultWithToken(RegistrationTokenStatus Status, IssuedRegistrationToken? Value = null);
