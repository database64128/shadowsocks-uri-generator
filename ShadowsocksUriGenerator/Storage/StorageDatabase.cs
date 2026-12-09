using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Storage;

public sealed class StorageDatabase(DbContextOptions<StorageContext> options)
{
    public const int CurrentSchemaVersion = 6;

    public DbContextOptions<StorageContext> Options => options;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var created = await db.Database.EnsureCreatedAsync(cancellationToken);
        if (created)
        {
            db.Revisions.Add(new RevisionRecord { Id = 1, SchemaVersion = CurrentSchemaVersion, NextUserId = 1 });
            db.Settings.Add(RecordMapper.ToRecord(new Settings()));
            await db.SaveChangesAsync(cancellationToken);
            await RegistrationTokenStore.EnsureSchemaAsync(db, cancellationToken);
        }
        else
            await UpgradeAsync(cancellationToken);
    }

    /// <summary>Upgrades an existing database, taking a writer lock only when changes are needed.</summary>
    public async Task UpgradeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using (var readTransaction = connection.BeginTransaction(deferred: true))
        await using (var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction."))
        {
            var (version, hasBearerTable) = await ReadSchemaAsync(db, cancellationToken);
            if (version == CurrentSchemaVersion && hasBearerTable)
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            await transaction.CommitAsync(cancellationToken);
        }

        // The schema may have changed after releasing the read session and before acquiring this lock.
        await using var writeTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (schemaVersion, hasBearerTableAfterLock) = await ReadSchemaAsync(db, cancellationToken);
        if (schemaVersion == 1)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "ManagementTokens" ("UserUuid" TEXT NOT NULL, "Name" TEXT NOT NULL, "Hash" TEXT NOT NULL, CONSTRAINT "PK_ManagementTokens" PRIMARY KEY ("UserUuid", "Name"), CONSTRAINT "CK_ManagementTokens_Hash" CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'));
                CREATE UNIQUE INDEX "IX_ManagementTokens_Hash" ON "ManagementTokens" ("Hash");
                """, cancellationToken);
            schemaVersion = 2;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 2 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 2)
        {
            await UpgradeV2ToV3Async(db, cancellationToken);
            schemaVersion = 3;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 3 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 3)
        {
            await UpgradeV3ToV4Async(db, cancellationToken);
            schemaVersion = 4;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 4 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 4)
        {
            // Telegram associations are authorized directly. Early development builds kept a
            // separate administrator approval table, which has no remaining readers or writers.
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS TelegramApprovals;", cancellationToken);
            schemaVersion = 5;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 5 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 5)
        {
            await UpgradeV5ToV6Async(db, cancellationToken);
            schemaVersion = 6;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 6 WHERE Id = 1", cancellationToken);
        }
        ValidateSchema(schemaVersion);
        if (!hasBearerTableAfterLock)
            await RegistrationTokenStore.EnsureSchemaAsync(db, cancellationToken);
        await writeTransaction.CommitAsync(cancellationToken);
    }

    private static async Task<(int Version, bool HasBearerTable)> ReadSchemaAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var versions = await ReadRowsAsync(db, "SELECT SchemaVersion FROM Revisions WHERE Id = 1", reader => reader.GetInt32(0), cancellationToken);
        if (versions.Count != 1)
            throw new InvalidDataException("The SQLite database is missing its storage revision.");
        int version = versions[0];
        if (version != 1 && version != 2 && version != 3 && version != 4 && version != 5)
            ValidateSchema(version);

        var objects = await ReadRowsAsync(db, "SELECT type FROM sqlite_schema WHERE name = 'bearer_tokens' COLLATE NOCASE", reader => reader.GetString(0), cancellationToken);
        if (objects.Count != 0 && (objects.Count != 1 || objects[0] != "table"))
            throw new InvalidDataException("The SQLite bearer token schema is invalid.");
        if (objects.Count == 1)
            await ReadRowsAsync(db, "SELECT token_hash, purpose, owner_user_id, expires_at FROM bearer_tokens LIMIT 0", reader => 0, cancellationToken);
        return (version, objects.Count == 1);
    }

    private static Task<int> UpgradeV3ToV4Async(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Settings DROP COLUMN OnlineConfigSortByName;
            ALTER TABLE Settings DROP COLUMN OnlineConfigDeliverByGroup;
            ALTER TABLE Settings DROP COLUMN OnlineConfigCleanOnUserRemoval;
            ALTER TABLE Settings DROP COLUMN OnlineConfigOutputDirectory;
            ALTER TABLE Settings DROP COLUMN OnlineConfigDeliveryRootUri;
            ALTER TABLE Settings DROP COLUMN ServiceGenerateOnlineConfig;
            ALTER TABLE Settings DROP COLUMN ServiceRegenerateOnlineConfig;
            """, cancellationToken);

    private static Task<int> UpgradeV5ToV6Async(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Groups ADD COLUMN IsPublic INTEGER NOT NULL DEFAULT 0;
            UPDATE Groups
            SET IsPublic = CASE
                WHEN (SELECT COUNT(*) FROM Users) > 0
                     AND NOT EXISTS (
                         SELECT 1 FROM Users u
                         WHERE NOT EXISTS (
                             SELECT 1 FROM Memberships m
                             WHERE m.GroupName = Groups.Name AND m.UserName = u.Name))
                THEN 1
                ELSE 0
            END;
            """, cancellationToken);

    private sealed record LegacyUser(string Name, string Secret, int Id);

    private static async Task UpgradeV2ToV3Async(StorageContext db, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        var users = await ReadRowsAsync(db, "SELECT Name, Uuid FROM Users ORDER BY Name COLLATE BINARY", reader => (reader.GetString(0), reader.GetString(1)), cancellationToken);
        var groupedUsers = users.Select((user, index) => new LegacyUser(user.Item1, user.Item2, checked(index + 1)))
            .GroupBy(user => user.Secret, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        if (groupedUsers.Values.Any(group => group.Length > 1))
            throw new InvalidDataException("Cannot upgrade SQLite schema: multiple users have the same legacy delivery secret.");
        var groupOwners = await ReadRowsAsync(db, "SELECT Name, OwnerUuid FROM Groups WHERE OwnerUuid IS NOT NULL", reader => (reader.GetString(0), reader.GetString(1)), cancellationToken);
        var nodeOwners = await ReadRowsAsync(db, "SELECT GroupName, Name, OwnerUuid FROM Nodes WHERE OwnerUuid IS NOT NULL", reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)), cancellationToken);
        var associations = await ReadRowsAsync(db, "SELECT TelegramUserId, UserUuid FROM BotAssociations", reader => (reader.GetInt64(0), reader.GetString(1)), cancellationToken);
        var tokens = await ReadRowsAsync(db, "SELECT UserUuid, Name, Hash FROM ManagementTokens", reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)), cancellationToken);
        var references = groupOwners.Select(row => row.Item2).Concat(nodeOwners.Select(row => row.Item3))
            .Concat(associations.Select(row => row.Item2)).Concat(tokens.Select(row => row.Item1));
        foreach (var secret in references)
            if (!groupedUsers.TryGetValue(secret, out var matches))
                throw new InvalidDataException("Cannot upgrade SQLite schema: a legacy user reference has no matching user.");
            else if (matches.Length > 1)
                throw new InvalidDataException("Cannot upgrade SQLite schema: a legacy user reference matches multiple users.");

        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Revisions ADD COLUMN NextUserId INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE Users ADD COLUMN Id INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE Users ADD COLUMN DeliverySecret TEXT NOT NULL DEFAULT '';
            CREATE INDEX IX_Users_DeliverySecret ON Users (DeliverySecret);
            """, cancellationToken);

        foreach (var user in users.Select((value, index) => new LegacyUser(value.Item1, value.Item2, checked(index + 1))))
            await db.Database.ExecuteSqlAsync($"UPDATE Users SET Id = {user.Id}, DeliverySecret = {user.Secret} WHERE Name = {user.Name}", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            DROP INDEX IF EXISTS IX_Users_Uuid;
            ALTER TABLE Users DROP COLUMN Uuid;
            CREATE UNIQUE INDEX IX_Users_Id ON Users (Id);
            ALTER TABLE Groups ADD COLUMN OwnerUserId INTEGER NULL REFERENCES Users(Id) ON DELETE SET NULL;
            ALTER TABLE Nodes ADD COLUMN OwnerUserId INTEGER NULL REFERENCES Users(Id) ON DELETE SET NULL;
            CREATE INDEX IX_Groups_OwnerUserId ON Groups (OwnerUserId);
            CREATE INDEX IX_Nodes_OwnerUserId ON Nodes (OwnerUserId);
            """, cancellationToken);
        int nextUserId = checked(users.Count + 1);
        await db.Database.ExecuteSqlAsync($"UPDATE Revisions SET NextUserId = {nextUserId} WHERE Id = 1", cancellationToken);

        int? Resolve(string secret) => groupedUsers.TryGetValue(secret, out var matches) && matches.Length == 1 ? matches[0].Id : null;
        foreach (var row in groupOwners)
            if (Resolve(row.Item2) is int userId)
                await db.Database.ExecuteSqlAsync($"UPDATE Groups SET OwnerUserId = {userId} WHERE Name = {row.Item1}", cancellationToken);
        foreach (var row in nodeOwners)
            if (Resolve(row.Item3) is int userId)
                await db.Database.ExecuteSqlAsync($"UPDATE Nodes SET OwnerUserId = {userId} WHERE GroupName = {row.Item1} AND Name = {row.Item2}", cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE BotAssociations_v3 (TelegramUserId INTEGER NOT NULL PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE);
            CREATE TABLE ManagementTokens_v3 (UserId INTEGER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE, Name TEXT NOT NULL, Hash TEXT NOT NULL, CONSTRAINT PK_ManagementTokens PRIMARY KEY (UserId, Name), CONSTRAINT CK_ManagementTokens_Hash CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'));
            """, cancellationToken);
        foreach (var row in associations)
            if (Resolve(row.Item2) is int userId)
                await db.Database.ExecuteSqlAsync($"INSERT INTO BotAssociations_v3 (TelegramUserId, UserId) VALUES ({row.Item1}, {userId})", cancellationToken);
        foreach (var row in tokens)
            if (Resolve(row.Item1) is int userId)
                await db.Database.ExecuteSqlAsync($"INSERT INTO ManagementTokens_v3 (UserId, Name, Hash) VALUES ({userId}, {row.Item2}, {row.Item3})", cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE BotAssociations;
            ALTER TABLE BotAssociations_v3 RENAME TO BotAssociations;
            CREATE INDEX IX_BotAssociations_UserId ON BotAssociations (UserId);
            DROP TABLE IF EXISTS TelegramApprovals;
            DROP TABLE ManagementTokens;
            ALTER TABLE ManagementTokens_v3 RENAME TO ManagementTokens;
            CREATE UNIQUE INDEX IX_ManagementTokens_Hash ON ManagementTokens (Hash);
            DROP INDEX IF EXISTS IX_Groups_OwnerUuid;
            DROP INDEX IF EXISTS IX_Nodes_OwnerUuid;
            ALTER TABLE Groups DROP COLUMN OwnerUuid;
            ALTER TABLE Nodes DROP COLUMN OwnerUuid;
            """, cancellationToken);
    }

    private static async Task<List<T>> ReadRowsAsync<T>(StorageContext db, string sql, Func<DbDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(map(reader));
        return rows;
    }

    private static void ValidateSchema(int version)
    {
        if (version != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported SQLite schema version {version}; expected {CurrentSchemaVersion}.");
    }
}
