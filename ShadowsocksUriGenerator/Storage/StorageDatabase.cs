using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data.Common;
using System.Globalization;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Manages initialization, schema upgrades, and connection pooling for the application SQLite database.</summary>
public sealed class StorageDatabase(DbContextOptions<StorageContext> options) : IDisposable
{
    /// <summary>The current SQLite schema version.</summary>
    public const int CurrentSchemaVersion = 11;

    /// <summary>Gets the EF Core options used to open <see cref="StorageContext"/> instances.</summary>
    public DbContextOptions<StorageContext> Options => options;

    /// <summary>Releases pooled SQLite connections when the host shuts down.</summary>
    public void Dispose() => SqliteConnection.ClearAllPools();

    /// <summary>Creates the database schema if it does not exist, or upgrades an existing database to the current schema.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var created = await db.Database.EnsureCreatedAsync(cancellationToken);
        if (created)
        {
            db.Revisions.Add(new RevisionRecord { Id = 1, SchemaVersion = CurrentSchemaVersion, NextUserId = 1, NextGroupId = 1 });
            db.Settings.Add(new SettingsRecord { Id = 1 });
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
            if (version == CurrentSchemaVersion && hasBearerTable && await SchemaMatchesAsync(db, cancellationToken)
                && !await HasNonCanonicalGuidStorageAsync(db, cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            await transaction.CommitAsync(cancellationToken);
        }

        // The schema may have changed after releasing the read session and before acquiring this lock.
        await using var writeTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (schemaVersion, hasBearerTableAfterLock) = await ReadSchemaAsync(db, cancellationToken);
        if (schemaVersion is 7 or 8 or 9 or 10 or 11 && !await SchemaMatchesAsync(db, cancellationToken))
        {
            // A previous development build advanced the revision while dropping the SSM history
            // tables, accumulating usage into columns this model no longer has, and adding
            // case-insensitive and unique indexes. Rewind it so the v6 to v7 step repairs everything.
            schemaVersion = 6;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 6 WHERE Id = 1", cancellationToken);
        }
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
        if (schemaVersion == 6)
        {
            await UpgradeV6ToV7Async(db, cancellationToken);
            schemaVersion = 7;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 7 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 7)
        {
            await UpgradeV7ToV8Async(db, cancellationToken);
            schemaVersion = 8;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 8 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 8)
        {
            // The v8 to v9 step only canonicalizes GUID text, which the normalization below performs.
            schemaVersion = 9;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 9 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 9)
        {
            await UpgradeV9ToV10Async(db, cancellationToken);
            schemaVersion = 10;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 10 WHERE Id = 1", cancellationToken);
        }
        if (schemaVersion == 10)
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS BotSettings;", cancellationToken);
            schemaVersion = 11;
            await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 11 WHERE Id = 1", cancellationToken);
        }
        ValidateSchema(schemaVersion);
        // Canonicalize GUID text under the writer lock. This completes the v8 to v9 upgrade and repairs older
        // v9 builds that persisted lowercase or non-canonical GUID text; EF compares Guid values against its
        // uppercase "D" format.
        await NormalizeGuidStorageAsync(db, cancellationToken);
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
        if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11))
            ValidateSchema(version);

        var objects = await ReadRowsAsync(db, "SELECT type FROM sqlite_schema WHERE name = 'bearer_tokens'", reader => reader.GetString(0), cancellationToken);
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

    private static async Task<int> UpgradeV5ToV6Async(StorageContext db, CancellationToken cancellationToken)
    {
        string membershipPredicate = await ColumnExistsAsync(db, "Memberships", "GroupName", cancellationToken)
            ? "m.GroupName = Groups.Name"
            : "m.GroupId = Groups.Id";
        return await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Groups ADD COLUMN IsPublic INTEGER NOT NULL DEFAULT 0;
            UPDATE Groups
            SET IsPublic = CASE
                WHEN (SELECT COUNT(*) FROM Users) > 0
                     AND NOT EXISTS (
                         SELECT 1 FROM Users u
                         WHERE NOT EXISTS (
                             SELECT 1 FROM Memberships m
                             WHERE {predicate} AND m.UserName = u.Name))
                THEN 1
                ELSE 0
            END;
            """.Replace("{predicate}", membershipPredicate, StringComparison.Ordinal), cancellationToken);
    }

    private static async Task<int> UpgradeV6ToV7Async(StorageContext db, CancellationToken cancellationToken)
    {
        List<string> statements = [];
        if (await ColumnExistsAsync(db, "Users", "BytesUsed", cancellationToken))
            statements.Add("ALTER TABLE Users DROP COLUMN BytesUsed;");
        if (await ColumnExistsAsync(db, "Groups", "BytesUsed", cancellationToken))
            statements.Add("ALTER TABLE Groups DROP COLUMN BytesUsed;");
        if (await ColumnExistsAsync(db, "Memberships", "BytesUsed", cancellationToken))
            statements.Add("ALTER TABLE Memberships DROP COLUMN BytesUsed;");
        if (await ColumnExistsAsync(db, "Memberships", "BytesRemaining", cancellationToken))
            statements.Add("ALTER TABLE Memberships DROP COLUMN BytesRemaining;");
        if (!await ColumnExistsAsync(db, "Settings", "SsmTrafficRetentionDays", cancellationToken))
            statements.Add("ALTER TABLE Settings ADD COLUMN SsmTrafficRetentionDays INTEGER NOT NULL DEFAULT 0;");
        statements.Add("""
            DROP INDEX IF EXISTS IX_Users_Name_NOCASE;
            DROP INDEX IF EXISTS IX_Groups_Name_NOCASE;
            """);
        if (await IndexIsUniqueAsync(db, "BotAssociations", "IX_BotAssociations_UserId", cancellationToken))
            statements.Add("""
                DROP INDEX IX_BotAssociations_UserId;
                CREATE INDEX IX_BotAssociations_UserId ON BotAssociations (UserId);
                """);
        statements.Add("""
            CREATE TABLE IF NOT EXISTS SsmTrafficSamples (
                Id INTEGER NOT NULL CONSTRAINT PK_SsmTrafficSamples PRIMARY KEY AUTOINCREMENT,
                GroupName TEXT NOT NULL,
                CollectedAtUnixTimeMilliseconds INTEGER NOT NULL,
                DownlinkPackets TEXT NOT NULL,
                DownlinkBytes TEXT NOT NULL,
                UplinkPackets TEXT NOT NULL,
                UplinkBytes TEXT NOT NULL,
                TcpSessions TEXT NOT NULL,
                UdpSessions TEXT NOT NULL,
                CONSTRAINT FK_SsmTrafficSamples_Groups_GroupName FOREIGN KEY (GroupName) REFERENCES Groups (Name) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_SsmTrafficSamples_GroupName_CollectedAtUnixTimeMilliseconds ON SsmTrafficSamples (GroupName, CollectedAtUnixTimeMilliseconds);
            CREATE TABLE IF NOT EXISTS SsmUserTrafficSamples (
                Id INTEGER NOT NULL CONSTRAINT PK_SsmUserTrafficSamples PRIMARY KEY AUTOINCREMENT,
                SampleId INTEGER NOT NULL,
                UserName TEXT NOT NULL,
                UserId INTEGER NULL,
                DownlinkPackets TEXT NOT NULL,
                DownlinkBytes TEXT NOT NULL,
                UplinkPackets TEXT NOT NULL,
                UplinkBytes TEXT NOT NULL,
                TcpSessions TEXT NOT NULL,
                UdpSessions TEXT NOT NULL,
                CONSTRAINT FK_SsmUserTrafficSamples_SsmTrafficSamples_SampleId FOREIGN KEY (SampleId) REFERENCES SsmTrafficSamples (Id) ON DELETE CASCADE,
                CONSTRAINT FK_SsmUserTrafficSamples_Users_UserId FOREIGN KEY (UserId) REFERENCES Users (Id) ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS IX_SsmUserTrafficSamples_SampleId_UserName ON SsmUserTrafficSamples (SampleId, UserName);
            CREATE INDEX IF NOT EXISTS IX_SsmUserTrafficSamples_UserId ON SsmUserTrafficSamples (UserId);
            """);
        int result = await db.Database.ExecuteSqlRawAsync(string.Join(Environment.NewLine, statements), cancellationToken);

        var oldTables = await ReadRowsAsync(
            db,
            "SELECT name FROM sqlite_schema WHERE type = 'table' AND name IN ('SsmStats', 'SsmUserStats')",
            reader => reader.GetString(0),
            cancellationToken);
        if (oldTables.Contains("SsmStats") && oldTables.Contains("SsmUserStats"))
            await MigrateLegacySsmStatsAsync(db, cancellationToken);

        await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS SsmUserStats; DROP TABLE IF EXISTS SsmStats;", cancellationToken);
        return result;
    }

    /// <summary>
    /// Copies the legacy per-day SSM statistics into the sample tables. Runs while the database is
    /// still at the v7 shape, whose sample tables key on group names, so it intentionally bypasses
    /// the entity model.
    /// </summary>
    private static async Task MigrateLegacySsmStatsAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var groupRows = await ReadRowsAsync(
            db,
            """
            SELECT GroupName, Position, Date,
                   DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions
            FROM SsmStats
            ORDER BY GroupName, Position
            """,
            reader => new LegacySsmStatsRow(
                reader.GetString(0),
                reader.GetInt32(1),
                DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                ParseUlong(reader, 3),
                ParseUlong(reader, 4),
                ParseUlong(reader, 5),
                ParseUlong(reader, 6),
                ParseUlong(reader, 7),
                ParseUlong(reader, 8)),
            cancellationToken);
        if (groupRows.Count == 0)
            return;

        var userIdsByName = await db.Users.AsNoTracking()
            .Select(x => new { x.Name, x.Id })
            .ToDictionaryAsync(x => x.Name, x => x.Id, StringComparer.Ordinal, cancellationToken);
        var sampleIds = new Dictionary<(string GroupName, int Position), long>(groupRows.Count);
        foreach (var row in groupRows)
            sampleIds.Add((row.GroupName, row.Position), await InsertLegacySampleAsync(db, row, cancellationToken));

        var userRows = await ReadRowsAsync(
            db,
            """
            SELECT GroupName, Position, UserName,
                   DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions
            FROM SsmUserStats
            ORDER BY GroupName, Position, UserName
            """,
            reader => new LegacySsmUserStatsRow(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetString(2),
                ParseUlong(reader, 3),
                ParseUlong(reader, 4),
                ParseUlong(reader, 5),
                ParseUlong(reader, 6),
                ParseUlong(reader, 7),
                ParseUlong(reader, 8)),
            cancellationToken);
        foreach (var row in userRows)
        {
            if (!sampleIds.TryGetValue((row.GroupName, row.Position), out long sampleId))
                continue;
            int? userId = userIdsByName.TryGetValue(row.UserName, out int id) ? id : null;
            await db.Database.ExecuteSqlAsync(
                $"""
                INSERT INTO SsmUserTrafficSamples (SampleId, UserName, UserId, DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions)
                VALUES ({sampleId}, {row.UserName}, {userId},
                        {row.DownlinkPackets.ToString(CultureInfo.InvariantCulture)}, {row.DownlinkBytes.ToString(CultureInfo.InvariantCulture)},
                        {row.UplinkPackets.ToString(CultureInfo.InvariantCulture)}, {row.UplinkBytes.ToString(CultureInfo.InvariantCulture)},
                        {row.TcpSessions.ToString(CultureInfo.InvariantCulture)}, {row.UdpSessions.ToString(CultureInfo.InvariantCulture)})
                """,
                cancellationToken);
        }
    }

    private static async Task<long> InsertLegacySampleAsync(StorageContext db, LegacySsmStatsRow row, CancellationToken cancellationToken)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            INSERT INTO SsmTrafficSamples (GroupName, CollectedAtUnixTimeMilliseconds,
                DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions)
            VALUES ($groupName, $collectedAt, $downlinkPackets, $downlinkBytes, $uplinkPackets, $uplinkBytes, $tcpSessions, $udpSessions)
            RETURNING Id
            """;
        command.Parameters.Add(new SqliteParameter("$groupName", row.GroupName));
        command.Parameters.Add(new SqliteParameter("$collectedAt", new DateTimeOffset(row.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds()));
        command.Parameters.Add(new SqliteParameter("$downlinkPackets", row.DownlinkPackets.ToString(CultureInfo.InvariantCulture)));
        command.Parameters.Add(new SqliteParameter("$downlinkBytes", row.DownlinkBytes.ToString(CultureInfo.InvariantCulture)));
        command.Parameters.Add(new SqliteParameter("$uplinkPackets", row.UplinkPackets.ToString(CultureInfo.InvariantCulture)));
        command.Parameters.Add(new SqliteParameter("$uplinkBytes", row.UplinkBytes.ToString(CultureInfo.InvariantCulture)));
        command.Parameters.Add(new SqliteParameter("$tcpSessions", row.TcpSessions.ToString(CultureInfo.InvariantCulture)));
        command.Parameters.Add(new SqliteParameter("$udpSessions", row.UdpSessions.ToString(CultureInfo.InvariantCulture)));
        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long id
            ? id
            : throw new InvalidDataException("Failed to insert a legacy SSM traffic sample.");
    }

    private static ulong ParseUlong(DbDataReader reader, int ordinal) =>
        ulong.Parse(reader.GetString(ordinal), CultureInfo.InvariantCulture);

    private sealed record LegacySsmStatsRow(
        string GroupName,
        int Position,
        DateOnly Date,
        ulong DownlinkPackets,
        ulong DownlinkBytes,
        ulong UplinkPackets,
        ulong UplinkBytes,
        ulong TcpSessions,
        ulong UdpSessions);

    private sealed record LegacySsmUserStatsRow(
        string GroupName,
        int Position,
        string UserName,
        ulong DownlinkPackets,
        ulong DownlinkBytes,
        ulong UplinkPackets,
        ulong UplinkBytes,
        ulong TcpSessions,
        ulong UdpSessions);

    private static async Task<bool> ColumnExistsAsync(
        StorageContext db,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        var columns = await ReadRowsAsync(db, $"PRAGMA table_info(\"{table}\")", reader => reader.GetString(1), cancellationToken);
        return columns.Contains(column, StringComparer.Ordinal);
    }

    private static async Task<bool> IndexIsUniqueAsync(
        StorageContext db,
        string table,
        string index,
        CancellationToken cancellationToken)
    {
        var indexes = await ReadRowsAsync(db, $"PRAGMA index_list(\"{table}\")", reader => (reader.GetString(1), reader.GetInt32(2)), cancellationToken);
        return indexes.Any(x => string.Equals(x.Item1, index, StringComparison.Ordinal) && x.Item2 != 0);
    }

    private static async Task<bool> SchemaMatchesAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var userColumns = await ReadRowsAsync(db, "PRAGMA table_info(\"Users\")", reader => reader.GetString(1), cancellationToken);
        if (userColumns.Contains("BytesUsed", StringComparer.Ordinal))
            return false;
        var groupColumns = await ReadRowsAsync(db, "PRAGMA table_info(\"Groups\")", reader => reader.GetString(1), cancellationToken);
        if (!groupColumns.Contains("Id", StringComparer.Ordinal))
            return false;
        var membershipColumns = await ReadRowsAsync(db, "PRAGMA table_info(\"Memberships\")", reader => reader.GetString(1), cancellationToken);
        if (!membershipColumns.Contains("GroupId", StringComparer.Ordinal))
            return false;
        foreach (string table in new[] { "Nodes", "SsmTrafficSamples" })
        {
            var columns = await ReadRowsAsync(db, $"PRAGMA table_info(\"{table}\")", reader => reader.GetString(1), cancellationToken);
            if (!columns.Contains("GroupId", StringComparer.Ordinal))
                return false;
        }
        var revisionColumns = await ReadRowsAsync(db, "PRAGMA table_info(\"Revisions\")", reader => reader.GetString(1), cancellationToken);
        if (!revisionColumns.Contains("NextGroupId", StringComparer.Ordinal))
            return false;
        var tables = await ReadRowsAsync(
            db,
            "SELECT name FROM sqlite_schema WHERE type = 'table' AND name IN ('SsmTrafficSamples', 'SsmUserTrafficSamples')",
            reader => reader.GetString(0),
            cancellationToken);
        return tables.Contains("SsmTrafficSamples") && tables.Contains("SsmUserTrafficSamples");
    }

    private sealed record LegacyUser(string Name, string Secret, int Id);

    private static async Task UpgradeV2ToV3Async(StorageContext db, CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        var users = await ReadRowsAsync(db, "SELECT Name, Uuid FROM Users ORDER BY Name COLLATE BINARY", reader => (reader.GetString(0), reader.GetString(1)), cancellationToken);
        var groupedUsers = users.Select((user, index) => new LegacyUser(user.Item1, user.Item2, checked(index + 1)))
            .GroupBy(user => user.Secret, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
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

    /// <summary>
    /// Rebuilds every group-keyed table so resources reference a stable numeric group ID instead of
    /// the mutable group name. Names are mapped to dense IDs once; renames then never touch children.
    /// </summary>
    private static async Task<int> UpgradeV7ToV8Async(StorageContext db, CancellationToken cancellationToken)
    {
        int result = 0;
        result += await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "NodeValues" (
                "GroupName" TEXT NOT NULL,
                "NodeName" TEXT NOT NULL,
                "IsIdentityPsk" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Value" TEXT NOT NULL,
                CONSTRAINT "PK_NodeValues" PRIMARY KEY ("GroupName", "NodeName", "IsIdentityPsk", "Position")
            );
            CREATE TABLE IF NOT EXISTS "OutlineKeys" (
                "GroupName" TEXT NOT NULL,
                "Position" INTEGER NOT NULL,
                "Id" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "Method" TEXT NOT NULL,
                "DataLimit" TEXT NULL,
                "AccessUrl" TEXT NOT NULL,
                CONSTRAINT "PK_OutlineKeys" PRIMARY KEY ("GroupName", "Position")
            );
            CREATE TABLE IF NOT EXISTS "OutlineUsage" (
                "GroupName" TEXT NOT NULL,
                "KeyId" INTEGER NOT NULL,
                "Bytes" TEXT NOT NULL,
                CONSTRAINT "PK_OutlineUsage" PRIMARY KEY ("GroupName", "KeyId")
            );
            """, cancellationToken);
        bool needsRebuild = false;
        foreach (string table in new[] { "Nodes", "NodeValues", "OutlineKeys", "OutlineUsage" })
            needsRebuild |= !await ColumnExistsAsync(db, table, "GroupId", cancellationToken);
        needsRebuild |= !await ColumnExistsAsync(db, "Groups", "Id", cancellationToken)
            || !await ColumnExistsAsync(db, "Memberships", "GroupId", cancellationToken);
        bool samplesNeedRebuild = !await ColumnExistsAsync(db, "SsmTrafficSamples", "GroupId", cancellationToken);
        if (!needsRebuild && samplesNeedRebuild)
        {
            // A discarded development build advanced the revision while the group-keyed tables
            // already used numeric IDs. Only the recreated sample table still keys on group names.
            result += await db.Database.ExecuteSqlRawAsync("""
                PRAGMA defer_foreign_keys = ON;
                CREATE TEMP TABLE "SsmUserTrafficSamples_backup" AS
                SELECT "Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"
                FROM "SsmUserTrafficSamples";
                CREATE TABLE "SsmTrafficSamples_v8" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmTrafficSamples" PRIMARY KEY AUTOINCREMENT,
                    "GroupId" INTEGER NOT NULL,
                    "CollectedAtUnixTimeMilliseconds" INTEGER NOT NULL,
                    "DownlinkPackets" TEXT NOT NULL,
                    "DownlinkBytes" TEXT NOT NULL,
                    "UplinkPackets" TEXT NOT NULL,
                    "UplinkBytes" TEXT NOT NULL,
                    "TcpSessions" TEXT NOT NULL,
                    "UdpSessions" TEXT NOT NULL,
                    CONSTRAINT "FK_SsmTrafficSamples_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE
                );
                INSERT INTO "SsmTrafficSamples_v8" ("Id", "GroupId", "CollectedAtUnixTimeMilliseconds",
                    "DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
                SELECT s."Id", g."Id", s."CollectedAtUnixTimeMilliseconds",
                    s."DownlinkPackets", s."DownlinkBytes", s."UplinkPackets", s."UplinkBytes", s."TcpSessions", s."UdpSessions"
                FROM "SsmTrafficSamples" s JOIN "Groups" g ON g."Name" = s."GroupName";
                DROP TABLE "SsmTrafficSamples";
                ALTER TABLE "SsmTrafficSamples_v8" RENAME TO "SsmTrafficSamples";
                DELETE FROM "SsmUserTrafficSamples";
                INSERT INTO "SsmUserTrafficSamples" ("Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
                SELECT "Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"
                FROM "SsmUserTrafficSamples_backup";
                DROP TABLE "SsmUserTrafficSamples_backup";
                CREATE INDEX "IX_SsmTrafficSamples_GroupId_CollectedAtUnixTimeMilliseconds" ON "SsmTrafficSamples" ("GroupId", "CollectedAtUnixTimeMilliseconds");
                """, cancellationToken);
        }
        else if (needsRebuild)
        {
            result = await db.Database.ExecuteSqlRawAsync("""
                PRAGMA defer_foreign_keys = ON;
                CREATE TEMP TABLE "GroupIdMap" ("Name" TEXT NOT NULL PRIMARY KEY, "Id" INTEGER NOT NULL);
                INSERT INTO "GroupIdMap" ("Name", "Id")
                SELECT "Name", ROW_NUMBER() OVER (ORDER BY "Name" COLLATE BINARY) FROM "Groups";

                CREATE TABLE "Groups_v8" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_Groups" PRIMARY KEY AUTOINCREMENT,
                    "Name" TEXT NOT NULL,
                    "OwnerUserId" INTEGER NULL,
                    "IsPublic" INTEGER NOT NULL,
                    "DataLimitInBytes" TEXT NOT NULL,
                    "PerUserDataLimitInBytes" TEXT NOT NULL,
                    "OutlineApiUrl" TEXT NULL,
                    "OutlineCertSha256" TEXT NULL,
                    "HasOutlineServerInfo" INTEGER NOT NULL,
                    "OutlineName" TEXT NULL,
                    "OutlineServerId" TEXT NULL,
                    "OutlineMetricsEnabled" INTEGER NOT NULL,
                    "OutlineCreatedTimestamp" TEXT NOT NULL,
                    "OutlineVersion" TEXT NULL,
                    "OutlineAccessKeyDataLimit" TEXT NULL,
                    "OutlinePortForNewAccessKeys" INTEGER NOT NULL,
                    "OutlineHostnameForAccessKeys" TEXT NULL,
                    "HasOutlineAccessKeys" INTEGER NOT NULL,
                    "HasOutlineDataUsage" INTEGER NOT NULL,
                    "SsmBaseUri" TEXT NULL,
                    "SsmServerMethod" TEXT NULL,
                    "SsmServerName" TEXT NULL,
                    "SsmApiVersion" TEXT NULL,
                    CONSTRAINT "FK_Groups_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
                );
                INSERT INTO "Groups_v8" ("Id", "Name", "OwnerUserId", "IsPublic", "DataLimitInBytes", "PerUserDataLimitInBytes",
                    "OutlineApiUrl", "OutlineCertSha256", "HasOutlineServerInfo", "OutlineName", "OutlineServerId",
                    "OutlineMetricsEnabled", "OutlineCreatedTimestamp", "OutlineVersion", "OutlineAccessKeyDataLimit",
                    "OutlinePortForNewAccessKeys", "OutlineHostnameForAccessKeys", "HasOutlineAccessKeys",
                    "HasOutlineDataUsage", "SsmBaseUri", "SsmServerMethod", "SsmServerName", "SsmApiVersion")
                SELECT m."Id", g."Name", g."OwnerUserId", g."IsPublic", g."DataLimitInBytes", g."PerUserDataLimitInBytes",
                    g."OutlineApiUrl", g."OutlineCertSha256", g."HasOutlineServerInfo", g."OutlineName", g."OutlineServerId",
                    g."OutlineMetricsEnabled", g."OutlineCreatedTimestamp", g."OutlineVersion", g."OutlineAccessKeyDataLimit",
                    g."OutlinePortForNewAccessKeys", g."OutlineHostnameForAccessKeys", g."HasOutlineAccessKeys",
                    g."HasOutlineDataUsage", g."SsmBaseUri", g."SsmServerMethod", g."SsmServerName", g."SsmApiVersion"
                FROM "Groups" g JOIN "GroupIdMap" m ON m."Name" = g."Name";

                CREATE TABLE "Memberships_v8" (
                    "UserName" TEXT NOT NULL,
                    "GroupId" INTEGER NOT NULL,
                    "Method" TEXT NOT NULL,
                    "Password" TEXT NOT NULL,
                    "DataLimitInBytes" TEXT NOT NULL,
                    CONSTRAINT "PK_Memberships" PRIMARY KEY ("UserName", "GroupId"),
                    CONSTRAINT "FK_Memberships_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v8" ("Id") ON DELETE CASCADE,
                    CONSTRAINT "FK_Memberships_Users_UserName" FOREIGN KEY ("UserName") REFERENCES "Users" ("Name") ON DELETE CASCADE
                );
                INSERT INTO "Memberships_v8" ("UserName", "GroupId", "Method", "Password", "DataLimitInBytes")
                SELECT m."UserName", map."Id", m."Method", m."Password", m."DataLimitInBytes"
                FROM "Memberships" m JOIN "GroupIdMap" map ON map."Name" = m."GroupName";

                CREATE TABLE "Nodes_v8" (
                    "GroupId" INTEGER NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Uuid" TEXT NOT NULL,
                    "Host" TEXT NOT NULL,
                    "Port" INTEGER NOT NULL,
                    "Plugin" TEXT NULL,
                    "PluginVersion" TEXT NULL,
                    "PluginOpts" TEXT NULL,
                    "PluginArguments" TEXT NULL,
                    "Deactivated" INTEGER NOT NULL,
                    "OwnerUserId" INTEGER NULL,
                    CONSTRAINT "PK_Nodes" PRIMARY KEY ("GroupId", "Name"),
                    CONSTRAINT "FK_Nodes_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v8" ("Id") ON DELETE CASCADE,
                    CONSTRAINT "FK_Nodes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
                );
                INSERT INTO "Nodes_v8" ("GroupId", "Name", "Uuid", "Host", "Port", "Plugin", "PluginVersion",
                    "PluginOpts", "PluginArguments", "Deactivated", "OwnerUserId")
                SELECT map."Id", n."Name", n."Uuid", n."Host", n."Port", n."Plugin", n."PluginVersion",
                    n."PluginOpts", n."PluginArguments", n."Deactivated", n."OwnerUserId"
                FROM "Nodes" n JOIN "GroupIdMap" map ON map."Name" = n."GroupName";

                CREATE TABLE "NodeValues_v8" (
                    "GroupId" INTEGER NOT NULL,
                    "NodeName" TEXT NOT NULL,
                    "IsIdentityPsk" INTEGER NOT NULL,
                    "Position" INTEGER NOT NULL,
                    "Value" TEXT NOT NULL,
                    CONSTRAINT "PK_NodeValues" PRIMARY KEY ("GroupId", "NodeName", "IsIdentityPsk", "Position"),
                    CONSTRAINT "FK_NodeValues_Nodes_GroupId_NodeName" FOREIGN KEY ("GroupId", "NodeName") REFERENCES "Nodes_v8" ("GroupId", "Name") ON DELETE CASCADE
                );
                INSERT INTO "NodeValues_v8" ("GroupId", "NodeName", "IsIdentityPsk", "Position", "Value")
                SELECT map."Id", v."NodeName", v."IsIdentityPsk", v."Position", v."Value"
                FROM "NodeValues" v JOIN "GroupIdMap" map ON map."Name" = v."GroupName";

                CREATE TABLE "OutlineKeys_v8" (
                    "GroupId" INTEGER NOT NULL,
                    "Position" INTEGER NOT NULL,
                    "Id" TEXT NOT NULL,
                    "Name" TEXT NOT NULL,
                    "Password" TEXT NOT NULL,
                    "Port" INTEGER NOT NULL,
                    "Method" TEXT NOT NULL,
                    "DataLimit" TEXT NULL,
                    "AccessUrl" TEXT NOT NULL,
                    CONSTRAINT "PK_OutlineKeys" PRIMARY KEY ("GroupId", "Position"),
                    CONSTRAINT "FK_OutlineKeys_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v8" ("Id") ON DELETE CASCADE
                );
                INSERT INTO "OutlineKeys_v8" ("GroupId", "Position", "Id", "Name", "Password", "Port", "Method", "DataLimit", "AccessUrl")
                SELECT map."Id", k."Position", k."Id", k."Name", k."Password", k."Port", k."Method", k."DataLimit", k."AccessUrl"
                FROM "OutlineKeys" k JOIN "GroupIdMap" map ON map."Name" = k."GroupName";

                CREATE TABLE "OutlineUsage_v8" (
                    "GroupId" INTEGER NOT NULL,
                    "KeyId" INTEGER NOT NULL,
                    "Bytes" TEXT NOT NULL,
                    CONSTRAINT "PK_OutlineUsage" PRIMARY KEY ("GroupId", "KeyId"),
                    CONSTRAINT "FK_OutlineUsage_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v8" ("Id") ON DELETE CASCADE
                );
                INSERT INTO "OutlineUsage_v8" ("GroupId", "KeyId", "Bytes")
                SELECT map."Id", u."KeyId", u."Bytes"
                FROM "OutlineUsage" u JOIN "GroupIdMap" map ON map."Name" = u."GroupName";

                CREATE TABLE "SsmTrafficSamples_v8" (
                    "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmTrafficSamples" PRIMARY KEY AUTOINCREMENT,
                    "GroupId" INTEGER NOT NULL,
                    "CollectedAtUnixTimeMilliseconds" INTEGER NOT NULL,
                    "DownlinkPackets" TEXT NOT NULL,
                    "DownlinkBytes" TEXT NOT NULL,
                    "UplinkPackets" TEXT NOT NULL,
                    "UplinkBytes" TEXT NOT NULL,
                    "TcpSessions" TEXT NOT NULL,
                    "UdpSessions" TEXT NOT NULL,
                    CONSTRAINT "FK_SsmTrafficSamples_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v8" ("Id") ON DELETE CASCADE
                );
                INSERT INTO "SsmTrafficSamples_v8" ("Id", "GroupId", "CollectedAtUnixTimeMilliseconds",
                    "DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
                SELECT s."Id", map."Id", s."CollectedAtUnixTimeMilliseconds",
                    s."DownlinkPackets", s."DownlinkBytes", s."UplinkPackets", s."UplinkBytes", s."TcpSessions", s."UdpSessions"
                FROM "SsmTrafficSamples" s JOIN "GroupIdMap" map ON map."Name" = s."GroupName";

                CREATE TEMP TABLE "SsmUserTrafficSamples_backup" AS
                SELECT "Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"
                FROM "SsmUserTrafficSamples";
                DROP TABLE "NodeValues";
                DROP TABLE "OutlineUsage";
                DROP TABLE "OutlineKeys";
                DROP TABLE "Memberships";
                DROP TABLE "Nodes";
                DROP TABLE "SsmTrafficSamples";
                DROP TABLE "Groups";

                ALTER TABLE "Groups_v8" RENAME TO "Groups";
                ALTER TABLE "Memberships_v8" RENAME TO "Memberships";
                ALTER TABLE "Nodes_v8" RENAME TO "Nodes";
                ALTER TABLE "NodeValues_v8" RENAME TO "NodeValues";
                ALTER TABLE "OutlineKeys_v8" RENAME TO "OutlineKeys";
                ALTER TABLE "OutlineUsage_v8" RENAME TO "OutlineUsage";
                ALTER TABLE "SsmTrafficSamples_v8" RENAME TO "SsmTrafficSamples";
                DELETE FROM "SsmUserTrafficSamples";
                INSERT INTO "SsmUserTrafficSamples" ("Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
                SELECT "Id", "SampleId", "UserName", "UserId", "DownlinkPackets", "DownlinkBytes",
                    "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"
                FROM "SsmUserTrafficSamples_backup";
                DROP TABLE "SsmUserTrafficSamples_backup";
                CREATE UNIQUE INDEX "IX_Groups_Name" ON "Groups" ("Name");
                CREATE INDEX "IX_Groups_OwnerUserId" ON "Groups" ("OwnerUserId");
                CREATE INDEX "IX_Memberships_GroupId" ON "Memberships" ("GroupId");
                CREATE INDEX "IX_Nodes_Uuid" ON "Nodes" ("Uuid");
                CREATE INDEX "IX_Nodes_OwnerUserId" ON "Nodes" ("OwnerUserId");
                CREATE INDEX "IX_SsmTrafficSamples_GroupId_CollectedAtUnixTimeMilliseconds" ON "SsmTrafficSamples" ("GroupId", "CollectedAtUnixTimeMilliseconds");
                DROP TABLE "GroupIdMap";
                """, cancellationToken);
        }
        if (!await ColumnExistsAsync(db, "Revisions", "NextGroupId", cancellationToken))
            result += await db.Database.ExecuteSqlRawAsync("ALTER TABLE Revisions ADD COLUMN NextGroupId INTEGER NOT NULL DEFAULT 1;", cancellationToken);
        result += await db.Database.ExecuteSqlRawAsync("""
            UPDATE Revisions
            SET NextGroupId = (SELECT COALESCE(MAX(Id), 0) + 1 FROM Groups)
            WHERE Id = 1 AND NextGroupId <= (SELECT COALESCE(MAX(Id), 0) FROM Groups);
            """, cancellationToken);
        return result;
    }

    /// <summary>
    /// Adds the SSMv1 endpoint policy exemption. Every SSMv1 base URI configured before v10 stays exempt,
    /// regardless of the group owner, so existing deployments on plain HTTP or private networks keep working.
    /// </summary>
    private static async Task UpgradeV9ToV10Async(StorageContext db, CancellationToken cancellationToken)
    {
        // Repairing a damaged schema rewinds it to v6 and replays this step. Never re-grant exemptions
        // that were already persisted and later cleared by an owner.
        if (await ColumnExistsAsync(db, "Groups", "SsmEndpointExempt", cancellationToken))
            return;
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Groups ADD COLUMN SsmEndpointExempt INTEGER NOT NULL DEFAULT 0;
            UPDATE Groups SET SsmEndpointExempt = 1 WHERE SsmBaseUri IS NOT NULL;
            """, cancellationToken);
    }

    private static async Task<bool> HasNonCanonicalGuidStorageAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var groupServerIds = await ReadRowsAsync(
            db,
            "SELECT OutlineServerId FROM Groups WHERE OutlineServerId IS NOT NULL",
            reader => reader.GetString(0),
            cancellationToken);
        foreach (string serverId in groupServerIds)
        {
            if (!Guid.TryParse(serverId, out var parsed) || parsed == Guid.Empty
                || !string.Equals(serverId, ToStorageGuid(parsed), StringComparison.Ordinal))
                return true;
        }

        var nodeUuids = await ReadRowsAsync(
            db,
            "SELECT Uuid FROM Nodes",
            reader => reader.GetString(0),
            cancellationToken);
        foreach (string uuid in nodeUuids)
        {
            if (!Guid.TryParse(uuid, out var parsed) || parsed == Guid.Empty
                || !string.Equals(uuid, ToStorageGuid(parsed), StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static async Task NormalizeGuidStorageAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var groups = await ReadRowsAsync(
            db,
            "SELECT Id, OutlineServerId FROM Groups WHERE OutlineServerId IS NOT NULL",
            reader => (Id: reader.GetInt32(0), ServerId: reader.GetString(1)),
            cancellationToken);
        foreach (var (groupId, serverId) in groups)
        {
            string? canonical = Guid.TryParse(serverId, out var parsed) && parsed != Guid.Empty
                ? ToStorageGuid(parsed)
                : null;
            if (string.Equals(serverId, canonical, StringComparison.Ordinal))
                continue;
            if (canonical is null)
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE Groups SET OutlineServerId = NULL WHERE Id = {groupId}",
                    cancellationToken);
            else
                await db.Database.ExecuteSqlAsync(
                    $"UPDATE Groups SET OutlineServerId = {canonical} WHERE Id = {groupId}",
                    cancellationToken);
        }

        var nodes = await ReadRowsAsync(
            db,
            "SELECT GroupId, Name, Uuid FROM Nodes",
            reader => (GroupId: reader.GetInt32(0), Name: reader.GetString(1), Uuid: reader.GetString(2)),
            cancellationToken);
        foreach (var (groupId, name, uuid) in nodes)
        {
            string canonical = Guid.TryParse(uuid, out var parsed) && parsed != Guid.Empty
                ? ToStorageGuid(parsed)
                : ToStorageGuid(Guid.CreateVersion7());
            if (string.Equals(uuid, canonical, StringComparison.Ordinal))
                continue;
            await db.Database.ExecuteSqlAsync(
                $"UPDATE Nodes SET Uuid = {canonical} WHERE GroupId = {groupId} AND Name = {name}",
                cancellationToken);
        }
    }

    private static string ToStorageGuid(Guid value) => value.ToString("D").ToUpperInvariant();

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
