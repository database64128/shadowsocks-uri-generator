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
    public const int CurrentSchemaVersion = 18;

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
            db.Revisions.Add(new RevisionRecord { Id = 1, SchemaVersion = CurrentSchemaVersion });
            db.Settings.Add(new SettingsRecord { Id = 1 });
            await db.SaveChangesAsync(cancellationToken);
            await RegistrationTokenStore.EnsureSchemaAsync(db, cancellationToken);
            await EnsureTriggersAsync(db, cancellationToken);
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
            if (version == CurrentSchemaVersion && hasBearerTable && await SchemaMatchesV18Async(db, cancellationToken)
                && !await HasNonCanonicalGuidStorageAsync(db, cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return;
            }
            await transaction.CommitAsync(cancellationToken);
        }

        // The schema may have changed after releasing the read session and before acquiring this lock.
        bool needsVacuum = false;
        await using (var writeTransaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            var (schemaVersion, hasBearerTableAfterLock) = await ReadSchemaAsync(db, cancellationToken);
            if (schemaVersion is 7 or 8 or 9 or 10 or 11 && !await SchemaMatchesV7ToV11Async(db, cancellationToken))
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
            if (schemaVersion == 11)
            {
                await UpgradeV11ToV12Async(db, hasBearerTableAfterLock, cancellationToken);
                schemaVersion = 12;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 12 WHERE Id = 1", cancellationToken);
                needsVacuum = true;
            }
            if (schemaVersion == 12)
            {
                await UpgradeV12ToV13Async(db, cancellationToken);
                schemaVersion = 13;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 13 WHERE Id = 1", cancellationToken);
                needsVacuum = true;
            }
            if (schemaVersion == 13)
            {
                await UpgradeV13ToV14Async(db, cancellationToken);
                schemaVersion = 14;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 14 WHERE Id = 1", cancellationToken);
            }
            bool migrateNodes = schemaVersion == 14;
            if (migrateNodes)
            {
                await UpgradeV14ToV15Async(db, cancellationToken);
                schemaVersion = 15;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 15 WHERE Id = 1", cancellationToken);
            }
            if (schemaVersion == 15)
            {
                await UpgradeV15ToV16Async(db, cancellationToken);
                schemaVersion = 16;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 16 WHERE Id = 1", cancellationToken);
            }
            if (schemaVersion == 16)
            {
                await UpgradeV16ToV17Async(db, cancellationToken);
                schemaVersion = 17;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 17 WHERE Id = 1", cancellationToken);
            }
            if (schemaVersion == 17)
            {
                await UpgradeV17ToV18Async(db, cancellationToken);
                schemaVersion = 18;
                await db.Database.ExecuteSqlRawAsync("UPDATE Revisions SET SchemaVersion = 18 WHERE Id = 1", cancellationToken);
            }
            ValidateSchema(schemaVersion);
            // Canonicalize GUID text under the writer lock. This completes the v8 to v9 upgrade and repairs older
            // v9 builds that persisted lowercase or non-canonical GUID text; EF compares Guid values against its
            // uppercase "D" format.
            await NormalizeGroupServerIdsAsync(db, cancellationToken);
            await RegistrationTokenStore.EnsureSchemaAsync(db, cancellationToken);
            await EnsureTriggersAsync(db, cancellationToken);
            if (!await SchemaStructureMatchesV18Async(db, cancellationToken))
                throw new InvalidDataException("SQLite schema does not match the expected v18 layout.");
            if (!migrateNodes)
                await NormalizeNodeUuidsAsync(db, cancellationToken);
            needsVacuum |= await TableExistsAsync(db, "sqlite_sequence", cancellationToken);
            await writeTransaction.CommitAsync(cancellationToken);
        }

        if (needsVacuum)
            await db.Database.ExecuteSqlRawAsync("VACUUM;", cancellationToken);
    }

    private static Task EnsureTriggersAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS "TR_Users_PreserveTrafficUserName"
            BEFORE DELETE ON "Users"
            BEGIN
                UPDATE "SsmUserTrafficSamples"
                SET "UserName" = OLD."Name"
                WHERE "UserId" = OLD."Id" AND "UserName" IS NULL;
            END;
            """, cancellationToken);

    private static async Task<(int Version, bool HasBearerTable)> ReadSchemaAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var versions = await ReadRowsAsync(db, "SELECT SchemaVersion FROM Revisions WHERE Id = 1", reader => reader.GetInt32(0), cancellationToken);
        if (versions.Count != 1)
            throw new InvalidDataException("The SQLite database is missing its storage revision.");
        int version = versions[0];
        if (version is < 1 or > CurrentSchemaVersion)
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
        string groupPredicate = await ColumnExistsAsync(db, "Memberships", "GroupName", cancellationToken)
            ? "m.GroupName = Groups.Name"
            : "m.GroupId = Groups.Id";
        string userPredicate = await ColumnExistsAsync(db, "Memberships", "UserName", cancellationToken)
            ? "m.UserName = u.Name"
            : "m.UserId = u.Id";
        return await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE Groups ADD COLUMN IsPublic INTEGER NOT NULL DEFAULT 0;
            UPDATE Groups
            SET IsPublic = CASE
                WHEN (SELECT COUNT(*) FROM Users) > 0
                     AND NOT EXISTS (
                         SELECT 1 FROM Users u
                         WHERE NOT EXISTS (
                             SELECT 1 FROM Memberships m
                             WHERE {groupPredicate} AND {userPredicate}))
                THEN 1
                ELSE 0
            END;
            """.Replace("{groupPredicate}", groupPredicate, StringComparison.Ordinal)
               .Replace("{userPredicate}", userPredicate, StringComparison.Ordinal), cancellationToken);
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
        if (!await TableExistsAsync(db, "SsmTrafficSamples", cancellationToken))
        {
            statements.Add("""
                CREATE TABLE SsmTrafficSamples (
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
                CREATE INDEX IX_SsmTrafficSamples_GroupName_CollectedAtUnixTimeMilliseconds ON SsmTrafficSamples (GroupName, CollectedAtUnixTimeMilliseconds);
                """);
        }
        if (!await TableExistsAsync(db, "SsmUserTrafficSamples", cancellationToken))
        {
            statements.Add("""
                CREATE TABLE SsmUserTrafficSamples (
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
                CREATE INDEX IX_SsmUserTrafficSamples_SampleId_UserName ON SsmUserTrafficSamples (SampleId, UserName);
                CREATE INDEX IX_SsmUserTrafficSamples_UserId ON SsmUserTrafficSamples (UserId);
                """);
        }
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

    private static async Task<bool> TableExistsAsync(
        StorageContext db,
        string table,
        CancellationToken cancellationToken)
    {
        var names = await ReadRowsAsync(
            db,
            $"SELECT name FROM sqlite_schema WHERE type = 'table' AND name = '{table}'",
            reader => reader.GetString(0),
            cancellationToken);
        return names.Count != 0;
    }

    private static async Task<bool> SchemaMatchesV7ToV11Async(StorageContext db, CancellationToken cancellationToken)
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
        var tables = await ReadRowsAsync(
            db,
            "SELECT name FROM sqlite_schema WHERE type = 'table' AND name IN ('SsmTrafficSamples', 'SsmUserTrafficSamples')",
            reader => reader.GetString(0),
            cancellationToken);
        return tables.Contains("SsmTrafficSamples") && tables.Contains("SsmUserTrafficSamples");
    }

    private static async Task<int> UpgradeV12ToV13Async(StorageContext db, CancellationToken cancellationToken)
    {
        if (await ColumnExistsAsync(db, "Settings", "ServiceRunIntervalSecs", cancellationToken))
        {
            var legacyServiceRows = await ReadRowsAsync(
                db,
                """SELECT "ServiceRunIntervalSecs", "ServicePullFromServers", "ServiceDeployToServers" FROM "Settings" LIMIT 1""",
                reader => (
                    IntervalSecs: reader.GetInt32(0),
                    PullFromServers: reader.GetInt32(1) != 0,
                    DeployToServers: reader.GetInt32(2) != 0),
                cancellationToken);
            if (legacyServiceRows is [{ } legacy]
                && (legacy.IntervalSecs != 900 || !legacy.PullFromServers || legacy.DeployToServers))
            {
                Console.Error.WriteLine(
                    $"Warning: SQLite v12 -> v13 upgrade dropped non-default scheduled task settings " +
                    $"(ServiceRunIntervalSecs={legacy.IntervalSecs}, ServicePullFromServers={legacy.PullFromServers}, ServiceDeployToServers={legacy.DeployToServers}). " +
                    "Configure them under 'ScheduledTasks' in Server appsettings.json if still needed.");
            }
        }

        bool hasSecretPath = await ColumnExistsAsync(db, "Settings", "ApiServerSecretPath", cancellationToken);
        string baseUrlExpr = hasSecretPath
            ? """
                CASE
                    WHEN trim("ApiServerBaseUrl") = '' OR rtrim(trim("ApiServerBaseUrl"), '/') = '' THEN ''
                    WHEN trim(trim("ApiServerSecretPath"), '/') = '' THEN rtrim(trim("ApiServerBaseUrl"), '/')
                    ELSE rtrim(trim("ApiServerBaseUrl"), '/') || '/' || trim(trim("ApiServerSecretPath"), '/')
                END
                """
            : """rtrim(trim("ApiServerBaseUrl"), '/')""";

        string sql = """
            CREATE TABLE "Settings_v13" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                "ApiRequestConcurrency" INTEGER NOT NULL,
                "SsmTrafficRetentionDays" INTEGER NOT NULL,
                "ApiServerBaseUrl" TEXT NOT NULL,
                CONSTRAINT "CK_Settings_PositiveConcurrency" CHECK (ApiRequestConcurrency > 0)
            );
            INSERT INTO "Settings_v13" ("Id", "ApiRequestConcurrency", "SsmTrafficRetentionDays", "ApiServerBaseUrl")
            SELECT
                "Id",
                CASE WHEN "ApiRequestConcurrency" > 0 THEN "ApiRequestConcurrency" ELSE 32 END,
                "SsmTrafficRetentionDays",
                {baseUrlExpr}
            FROM "Settings";
            DROP TABLE "Settings";
            ALTER TABLE "Settings_v13" RENAME TO "Settings";
            """.Replace("{baseUrlExpr}", baseUrlExpr, StringComparison.Ordinal).ReplaceLineEndings();

        return await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
    }

    private static async Task<int> UpgradeV13ToV14Async(StorageContext db, CancellationToken cancellationToken)
    {
        var invalidCount = await ReadRowsAsync(
            db,
            """
            SELECT COUNT(*)
            FROM "Memberships" m
            LEFT JOIN "Users" u ON u."Id" = m."UserId"
            WHERE u."Id" IS NULL OR length(u."Name") = 0
            """,
            reader => reader.GetInt64(0),
            cancellationToken);
        if (invalidCount is [> 0])
            throw new InvalidDataException("Cannot migrate Memberships to v14: one or more rows reference a missing or empty user.");

        string sql = """
            CREATE TABLE "Memberships_v14" (
                "UserId" INTEGER NOT NULL,
                "GroupId" INTEGER NOT NULL,
                "RemoteUserName" TEXT NOT NULL,
                "Method" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "DataLimitInBytes" INTEGER NOT NULL,
                CONSTRAINT "PK_Memberships" PRIMARY KEY ("UserId", "GroupId"),
                CONSTRAINT "CK_Memberships_NonNegative" CHECK (DataLimitInBytes >= 0),
                CONSTRAINT "CK_Memberships_RemoteUserName" CHECK (length(RemoteUserName) > 0),
                CONSTRAINT "FK_Memberships_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Memberships_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "Memberships_v14" ("UserId", "GroupId", "RemoteUserName", "Method", "Password", "DataLimitInBytes")
            SELECT m."UserId", m."GroupId", u."Name", m."Method", m."Password", m."DataLimitInBytes"
            FROM "Memberships" m
            JOIN "Users" u ON u."Id" = m."UserId";
            DROP TABLE "Memberships";
            ALTER TABLE "Memberships_v14" RENAME TO "Memberships";
            CREATE UNIQUE INDEX "IX_Memberships_GroupId_RemoteUserName" ON "Memberships" ("GroupId", "RemoteUserName");
            """.ReplaceLineEndings();

        int result = await db.Database.ExecuteSqlRawAsync(sql, cancellationToken);
        var fkViolations = await ReadRowsAsync(db, """PRAGMA foreign_key_check("Memberships");""", reader => reader.GetString(0), cancellationToken);
        if (fkViolations.Count != 0)
            throw new InvalidDataException($"SQLite foreign key check failed during v14 migration on table \"{fkViolations[0]}\".");
        return result;
    }

    private static async Task UpgradeV14ToV15Async(StorageContext db, CancellationToken cancellationToken)
    {
        var orphans = await ReadRowsAsync(db, """
            SELECT 1 FROM "NodeValues" v
            LEFT JOIN "Nodes" n ON n."GroupId" = v."GroupId" AND n."Name" = v."NodeName"
            WHERE n."Name" IS NULL LIMIT 1
            """, reader => reader.GetInt32(0), cancellationToken);
        if (orphans.Count != 0)
            throw new InvalidDataException("Cannot migrate NodeValues to v15: one or more rows reference a missing node.");

        // SQLite assigns dense row IDs in the order of the SELECT. Keep the old tables until both copies succeed.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "Nodes_v15" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Nodes" PRIMARY KEY,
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
                "EndpointVersion" INTEGER NOT NULL,
                CONSTRAINT "CK_Nodes_EndpointVersion" CHECK (typeof(EndpointVersion) = 'integer' AND EndpointVersion >= 0),
                CONSTRAINT "FK_Nodes_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Nodes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
            );
            INSERT INTO "Nodes_v15" ("GroupId", "Name", "Uuid", "Host", "Port", "Plugin", "PluginVersion",
                "PluginOpts", "PluginArguments", "Deactivated", "OwnerUserId", "EndpointVersion")
            SELECT "GroupId", "Name", COALESCE("Uuid", ''), "Host", "Port", "Plugin", "PluginVersion",
                "PluginOpts", "PluginArguments", "Deactivated", "OwnerUserId", 0
            FROM "Nodes" ORDER BY "GroupId", "Name" COLLATE BINARY;
            CREATE UNIQUE INDEX "IX_Nodes_GroupId_Name" ON "Nodes_v15" ("GroupId", "Name");

            CREATE TABLE "NodeValues_v15" (
                "NodeId" INTEGER NOT NULL,
                "IsIdentityPsk" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Value" TEXT NOT NULL,
                CONSTRAINT "PK_NodeValues" PRIMARY KEY ("NodeId", "IsIdentityPsk", "Position"),
                CONSTRAINT "FK_NodeValues_Nodes_NodeId" FOREIGN KEY ("NodeId") REFERENCES "Nodes_v15" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "NodeValues_v15" ("NodeId", "IsIdentityPsk", "Position", "Value")
            SELECT n."Id", v."IsIdentityPsk", v."Position", v."Value"
            FROM "NodeValues" v LEFT JOIN "Nodes_v15" n ON n."GroupId" = v."GroupId" AND n."Name" = v."NodeName";
            DROP TABLE "NodeValues";
            DROP TABLE "Nodes";
            ALTER TABLE "Nodes_v15" RENAME TO "Nodes";
            ALTER TABLE "NodeValues_v15" RENAME TO "NodeValues";
            CREATE INDEX "IX_Nodes_OwnerUserId" ON "Nodes" ("OwnerUserId");
            """.ReplaceLineEndings(), cancellationToken);

        await NormalizeNodeUuidsAsync(db, cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""CREATE UNIQUE INDEX "IX_Nodes_Uuid" ON "Nodes" ("Uuid");""", cancellationToken);
        await CheckForeignKeysAsync(db, 15, ["Nodes", "NodeValues"], cancellationToken);
    }

    private static async Task UpgradeV15ToV16Async(StorageContext db, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "Probes" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Probes" PRIMARY KEY,
                "OwnerUserId" INTEGER NOT NULL,
                "Name" TEXT NOT NULL,
                "TokenHash" TEXT NOT NULL,
                "DownConsecutiveFailures" INTEGER NOT NULL DEFAULT 3,
                "CreatedAt" INTEGER NOT NULL,
                CONSTRAINT "CK_Probes_CreatedAt" CHECK (typeof(CreatedAt) = 'integer' AND CreatedAt BETWEEN 0 AND 253402300799),
                CONSTRAINT "CK_Probes_DownConsecutiveFailures" CHECK (typeof(DownConsecutiveFailures) = 'integer' AND DownConsecutiveFailures BETWEEN 1 AND 100),
                CONSTRAINT "CK_Probes_TokenHash" CHECK (typeof(TokenHash) = 'text' AND length(TokenHash) = 64 AND length(CAST(TokenHash AS BLOB)) = 64 AND TokenHash NOT GLOB '*[^0-9a-f]*'),
                CONSTRAINT "FK_Probes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            CREATE TABLE "ProbeRuns" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_ProbeRuns" PRIMARY KEY,
                "ProbeId" INTEGER NOT NULL,
                "StartedAt" INTEGER NOT NULL,
                "CompletedAt" INTEGER NULL,
                "IPv4" INTEGER NOT NULL,
                "IPv6" INTEGER NOT NULL,
                CONSTRAINT "CK_ProbeRuns_AddressFamily" CHECK (IPv4 IN (0, 1) AND IPv6 IN (0, 1) AND (IPv4 = 1 OR IPv6 = 1)),
                CONSTRAINT "CK_ProbeRuns_CompletedAt" CHECK (CompletedAt IS NULL OR (typeof(CompletedAt) = 'integer' AND CompletedAt BETWEEN 0 AND 253402300799 AND CompletedAt >= StartedAt)),
                CONSTRAINT "CK_ProbeRuns_StartedAt" CHECK (typeof(StartedAt) = 'integer' AND StartedAt BETWEEN 0 AND 253402300799),
                CONSTRAINT "FK_ProbeRuns_Probes_ProbeId" FOREIGN KEY ("ProbeId") REFERENCES "Probes" ("Id") ON DELETE CASCADE
            );
            CREATE TABLE "ProbeNodeStates" (
                "ProbeId" INTEGER NOT NULL,
                "NodeId" INTEGER NOT NULL,
                "EndpointVersion" INTEGER NOT NULL,
                "CredentialHash" TEXT NOT NULL,
                "ConsecutiveFailures" INTEGER NOT NULL,
                "LastObservedAt" INTEGER NOT NULL,
                "LastSuccessAt" INTEGER NULL,
                "LastTcpOutcome" INTEGER NOT NULL,
                "LastTcpLatencyMs" INTEGER NULL,
                "LastUdpOutcome" INTEGER NOT NULL,
                "LastUdpLatencyMs" INTEGER NULL,
                CONSTRAINT "PK_ProbeNodeStates" PRIMARY KEY ("ProbeId", "NodeId"),
                CONSTRAINT "CK_ProbeNodeStates_ConsecutiveFailures" CHECK (typeof(ConsecutiveFailures) = 'integer' AND ConsecutiveFailures BETWEEN 0 AND 2147483647),
                CONSTRAINT "CK_ProbeNodeStates_CredentialHash" CHECK (typeof(CredentialHash) = 'text' AND length(CredentialHash) = 64 AND length(CAST(CredentialHash AS BLOB)) = 64 AND CredentialHash NOT GLOB '*[^0-9a-f]*'),
                CONSTRAINT "CK_ProbeNodeStates_EndpointVersion" CHECK (typeof(EndpointVersion) = 'integer' AND EndpointVersion >= 0),
                CONSTRAINT "CK_ProbeNodeStates_LastObservedAt" CHECK (typeof(LastObservedAt) = 'integer' AND LastObservedAt BETWEEN 0 AND 253402300799),
                CONSTRAINT "CK_ProbeNodeStates_LastSuccessAt" CHECK (LastSuccessAt IS NULL OR (typeof(LastSuccessAt) = 'integer' AND LastSuccessAt BETWEEN 0 AND 253402300799)),
                CONSTRAINT "CK_ProbeNodeStates_LastTcp" CHECK (typeof(LastTcpOutcome) = 'integer' AND ((LastTcpOutcome = 0 AND LastTcpLatencyMs IS NOT NULL AND typeof(LastTcpLatencyMs) = 'integer' AND LastTcpLatencyMs BETWEEN 0 AND 2147483647) OR (LastTcpOutcome IN (1, 2, 3, 4, 5) AND LastTcpLatencyMs IS NULL))),
                CONSTRAINT "CK_ProbeNodeStates_LastUdp" CHECK (typeof(LastUdpOutcome) = 'integer' AND ((LastUdpOutcome = 0 AND LastUdpLatencyMs IS NOT NULL AND typeof(LastUdpLatencyMs) = 'integer' AND LastUdpLatencyMs BETWEEN 0 AND 2147483647) OR (LastUdpOutcome IN (1, 2, 3, 4, 5) AND LastUdpLatencyMs IS NULL))),
                CONSTRAINT "FK_ProbeNodeStates_Nodes_NodeId" FOREIGN KEY ("NodeId") REFERENCES "Nodes" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_ProbeNodeStates_Probes_ProbeId" FOREIGN KEY ("ProbeId") REFERENCES "Probes" ("Id") ON DELETE CASCADE
            );
            CREATE TABLE "ProbeResults" (
                "RunId" INTEGER NOT NULL,
                "NodeId" INTEGER NOT NULL,
                "TcpOutcome" INTEGER NOT NULL,
                "TcpLatencyMs" INTEGER NULL,
                "UdpOutcome" INTEGER NOT NULL,
                "UdpLatencyMs" INTEGER NULL,
                CONSTRAINT "PK_ProbeResults" PRIMARY KEY ("RunId", "NodeId"),
                CONSTRAINT "CK_ProbeResults_Tcp" CHECK (typeof(TcpOutcome) = 'integer' AND ((TcpOutcome = 0 AND TcpLatencyMs IS NOT NULL AND typeof(TcpLatencyMs) = 'integer' AND TcpLatencyMs BETWEEN 0 AND 2147483647) OR (TcpOutcome IN (1, 2, 3, 4, 5) AND TcpLatencyMs IS NULL))),
                CONSTRAINT "CK_ProbeResults_Udp" CHECK (typeof(UdpOutcome) = 'integer' AND ((UdpOutcome = 0 AND UdpLatencyMs IS NOT NULL AND typeof(UdpLatencyMs) = 'integer' AND UdpLatencyMs BETWEEN 0 AND 2147483647) OR (UdpOutcome IN (1, 2, 3, 4, 5) AND UdpLatencyMs IS NULL))),
                CONSTRAINT "FK_ProbeResults_Nodes_NodeId" FOREIGN KEY ("NodeId") REFERENCES "Nodes" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_ProbeResults_ProbeRuns_RunId" FOREIGN KEY ("RunId") REFERENCES "ProbeRuns" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX "IX_Probes_Name" ON "Probes" ("Name");
            CREATE UNIQUE INDEX "IX_Probes_TokenHash" ON "Probes" ("TokenHash");
            CREATE INDEX "IX_Probes_OwnerUserId" ON "Probes" ("OwnerUserId");
            CREATE INDEX "IX_ProbeRuns_ProbeId_StartedAt" ON "ProbeRuns" ("ProbeId", "StartedAt");
            CREATE INDEX "IX_ProbeRuns_StartedAt" ON "ProbeRuns" ("StartedAt");
            CREATE INDEX "IX_ProbeNodeStates_NodeId" ON "ProbeNodeStates" ("NodeId");
            CREATE INDEX "IX_ProbeResults_NodeId_RunId" ON "ProbeResults" ("NodeId", "RunId");
            """.ReplaceLineEndings(), cancellationToken);
        await CheckForeignKeysAsync(db, 16, ["Probes", "ProbeRuns", "ProbeNodeStates", "ProbeResults"], cancellationToken);
    }

    private static Task UpgradeV16ToV17Async(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE "Nodes" ADD COLUMN "TcpFastOpen" INTEGER NOT NULL DEFAULT 0;
            UPDATE "Nodes" SET "TcpFastOpen" = 1, "EndpointVersion" = "EndpointVersion" + 1
            WHERE "Id" IN (SELECT "NodeId" FROM "NodeValues" WHERE "IsIdentityPsk" = 0 AND "Value" = 'TFO' COLLATE NOCASE);
            DELETE FROM "NodeValues" WHERE "IsIdentityPsk" = 0 AND "Value" = 'TFO' COLLATE NOCASE;
            """, cancellationToken);

    private static Task UpgradeV17ToV18Async(StorageContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "TagRules" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_TagRules" PRIMARY KEY,
                "Tag" TEXT NOT NULL,
                CONSTRAINT "CK_TagRules_Tag" CHECK (typeof(Tag) = 'text' AND length(Tag) BETWEEN 1 AND 512 AND instr(Tag, char(0)) = 0 AND trim(Tag) <> '')
            );
            CREATE TABLE "TagRuleConditions" (
                "RuleId" INTEGER NOT NULL,
                "Kind" INTEGER NOT NULL,
                "ProbeId" INTEGER NOT NULL,
                CONSTRAINT "PK_TagRuleConditions" PRIMARY KEY ("RuleId", "Kind", "ProbeId"),
                CONSTRAINT "CK_TagRuleConditions_Kind" CHECK (typeof(Kind) = 'integer' AND Kind IN (0, 1, 2, 3)),
                CONSTRAINT "FK_TagRuleConditions_Probes_ProbeId" FOREIGN KEY ("ProbeId") REFERENCES "Probes" ("Id") ON DELETE RESTRICT,
                CONSTRAINT "FK_TagRuleConditions_TagRules_RuleId" FOREIGN KEY ("RuleId") REFERENCES "TagRules" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX "IX_TagRules_Tag" ON "TagRules" ("Tag");
            CREATE INDEX "IX_TagRuleConditions_ProbeId" ON "TagRuleConditions" ("ProbeId");
            """, cancellationToken);

    private static async Task CheckForeignKeysAsync(StorageContext db, int version, string[] tables, CancellationToken cancellationToken)
    {
        foreach (string table in tables)
        {
            var violations = await ReadRowsAsync(db, $"PRAGMA foreign_key_check(\"{table}\")", reader => reader.GetString(0), cancellationToken);
            if (violations.Count != 0)
                throw new InvalidDataException($"SQLite foreign key check failed during v{version} migration on table \"{table}\".");
        }
    }

    private static async Task<bool> SchemaMatchesV18Async(StorageContext db, CancellationToken cancellationToken) =>
        !await TableExistsAsync(db, "sqlite_sequence", cancellationToken)
        && await SchemaStructureMatchesV18Async(db, cancellationToken);

    private static async Task<bool> SchemaStructureMatchesV18Async(StorageContext db, CancellationToken cancellationToken)
    {
        var userCols = await ReadRowsAsync(db, "PRAGMA table_info(\"Users\")", reader => (Name: reader.GetString(1), Type: reader.GetString(2), Pk: reader.GetInt32(5)), cancellationToken);
        if (userCols.Any(x => string.Equals(x.Name, "BytesUsed", StringComparison.Ordinal))
            || !userCols.Any(x => string.Equals(x.Name, "Id", StringComparison.Ordinal) && x.Pk == 1)
            || !userCols.Any(x => string.Equals(x.Name, "DataLimitInBytes", StringComparison.Ordinal) && string.Equals(x.Type, "INTEGER", StringComparison.OrdinalIgnoreCase)))
            return false;
        var revCols = await ReadRowsAsync(db, "PRAGMA table_info(\"Revisions\")", reader => reader.GetString(1), cancellationToken);
        if (revCols.Contains("NextUserId", StringComparer.Ordinal) || revCols.Contains("NextGroupId", StringComparer.Ordinal))
            return false;
        var settingsCols = await ReadRowsAsync(db, "PRAGMA table_info(\"Settings\")", reader => (Name: reader.GetString(1), Type: reader.GetString(2), Pk: reader.GetInt32(5)), cancellationToken);
        if (settingsCols.Count != 4
            || !settingsCols.Any(x => string.Equals(x.Name, "Id", StringComparison.Ordinal) && x.Pk == 1)
            || !settingsCols.Any(x => string.Equals(x.Name, "ApiRequestConcurrency", StringComparison.Ordinal) && string.Equals(x.Type, "INTEGER", StringComparison.OrdinalIgnoreCase))
            || !settingsCols.Any(x => string.Equals(x.Name, "SsmTrafficRetentionDays", StringComparison.Ordinal) && string.Equals(x.Type, "INTEGER", StringComparison.OrdinalIgnoreCase))
            || !settingsCols.Any(x => string.Equals(x.Name, "ApiServerBaseUrl", StringComparison.Ordinal) && string.Equals(x.Type, "TEXT", StringComparison.OrdinalIgnoreCase)))
            return false;
        var settingsSql = await ReadRowsAsync(
            db,
            "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = 'Settings'",
            reader => reader.IsDBNull(0) ? "" : reader.GetString(0),
            cancellationToken);
        if (settingsSql.Count != 1 || !settingsSql[0].Contains("CK_Settings_PositiveConcurrency", StringComparison.Ordinal))
            return false;
        var memberCols = await ReadRowsAsync(db, "PRAGMA table_info(\"Memberships\")", reader => (Name: reader.GetString(1), Type: reader.GetString(2), NotNull: reader.GetInt32(3) != 0), cancellationToken);
        if (!memberCols.Any(x => string.Equals(x.Name, "UserId", StringComparison.Ordinal))
            || !memberCols.Any(x => string.Equals(x.Name, "RemoteUserName", StringComparison.Ordinal) && string.Equals(x.Type, "TEXT", StringComparison.OrdinalIgnoreCase) && x.NotNull)
            || memberCols.Any(x => string.Equals(x.Name, "UserName", StringComparison.Ordinal)))
            return false;
        var membershipsSql = await ReadRowsAsync(
            db,
            "SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = 'Memberships'",
            reader => reader.IsDBNull(0) ? "" : reader.GetString(0),
            cancellationToken);
        if (membershipsSql.Count != 1
            || !membershipsSql[0].Contains("CK_Memberships_NonNegative", StringComparison.Ordinal)
            || !membershipsSql[0].Contains("CK_Memberships_RemoteUserName", StringComparison.Ordinal)
            || !await IndexMatchesAsync(db, "Memberships", "IX_Memberships_GroupId_RemoteUserName", true, ["GroupId", "RemoteUserName"], cancellationToken)
            || !await NodeSchemaMatchesAsync(db, cancellationToken)
            || !await ProbeSchemaMatchesAsync(db, cancellationToken)
            || !await TagRuleSchemaMatchesAsync(db, cancellationToken))
            return false;
        var sampleCols = await ReadRowsAsync(db, "PRAGMA table_info(\"SsmTrafficSamples\")", reader => (Name: reader.GetString(1), Type: reader.GetString(2)), cancellationToken);
        if (!sampleCols.Any(x => string.Equals(x.Name, "CollectedAt", StringComparison.Ordinal))
            || !sampleCols.Any(x => string.Equals(x.Name, "DownlinkBytes", StringComparison.Ordinal) && string.Equals(x.Type, "INTEGER", StringComparison.OrdinalIgnoreCase)))
            return false;
        var userSampleCols = await ReadRowsAsync(db, "PRAGMA table_info(\"SsmUserTrafficSamples\")", reader => (Name: reader.GetString(1), Type: reader.GetString(2)), cancellationToken);
        if (!userSampleCols.Any(x => string.Equals(x.Name, "DownlinkBytes", StringComparison.Ordinal) && string.Equals(x.Type, "INTEGER", StringComparison.OrdinalIgnoreCase)))
            return false;
        var triggers = await ReadRowsAsync(
            db,
            "SELECT name FROM sqlite_schema WHERE type = 'trigger' AND name = 'TR_Users_PreserveTrafficUserName'",
            reader => reader.GetString(0),
            cancellationToken);
        if (triggers.Count == 0)
            return false;
        var bearerIndexes = await ReadRowsAsync(
            db,
            "SELECT name FROM sqlite_schema WHERE type = 'index' AND name = 'IX_bearer_tokens_owner_user_id'",
            reader => reader.GetString(0),
            cancellationToken);
        return bearerIndexes.Count != 0;
    }

    private static async Task<bool> NodeSchemaMatchesAsync(StorageContext db, CancellationToken cancellationToken) =>
        await TableMatchesAsync(db, "Nodes",
            [
                ("Id", "INTEGER", true, 1), ("GroupId", "INTEGER", true, 0), ("Name", "TEXT", true, 0),
                ("Uuid", "TEXT", true, 0), ("Host", "TEXT", true, 0), ("Port", "INTEGER", true, 0),
                ("Plugin", "TEXT", false, 0), ("PluginVersion", "TEXT", false, 0), ("PluginOpts", "TEXT", false, 0),
                ("PluginArguments", "TEXT", false, 0), ("Deactivated", "INTEGER", true, 0),
                ("OwnerUserId", "INTEGER", false, 0), ("EndpointVersion", "INTEGER", true, 0),
                ("TcpFastOpen", "INTEGER", true, 0),
            ],
            [("TcpFastOpen", "0")],
            [("Groups", "GroupId", "Id", "CASCADE"), ("Users", "OwnerUserId", "Id", "SET NULL")],
            [("CK_Nodes_EndpointVersion", "typeof(EndpointVersion) = 'integer' AND EndpointVersion >= 0")], cancellationToken)
        && await TableMatchesAsync(db, "NodeValues",
            [
                ("NodeId", "INTEGER", true, 1), ("IsIdentityPsk", "INTEGER", true, 2),
                ("Position", "INTEGER", true, 3), ("Value", "TEXT", true, 0),
            ],
            [], [("Nodes", "NodeId", "Id", "CASCADE")], [], cancellationToken)
        && await IndexMatchesAsync(db, "Nodes", "IX_Nodes_GroupId_Name", true, ["GroupId", "Name"], cancellationToken)
        && await IndexMatchesAsync(db, "Nodes", "IX_Nodes_Uuid", true, ["Uuid"], cancellationToken)
        && await IndexMatchesAsync(db, "Nodes", "IX_Nodes_OwnerUserId", false, ["OwnerUserId"], cancellationToken)
        && await IndexMatchesAsync(db, "NodeValues", "sqlite_autoindex_NodeValues_1", true, ["NodeId", "IsIdentityPsk", "Position"], cancellationToken);

    private static async Task<bool> ProbeSchemaMatchesAsync(StorageContext db, CancellationToken cancellationToken) =>
        await TableMatchesAsync(db, "Probes",
            [
                ("Id", "INTEGER", true, 1), ("OwnerUserId", "INTEGER", true, 0), ("Name", "TEXT", true, 0),
                ("TokenHash", "TEXT", true, 0), ("DownConsecutiveFailures", "INTEGER", true, 0), ("CreatedAt", "INTEGER", true, 0),
            ],
            [("DownConsecutiveFailures", "3")], [("Users", "OwnerUserId", "Id", "CASCADE")], ProbeChecks.Probes, cancellationToken)
        && await TableMatchesAsync(db, "ProbeRuns",
            [
                ("Id", "INTEGER", true, 1), ("ProbeId", "INTEGER", true, 0),
                ("StartedAt", "INTEGER", true, 0), ("CompletedAt", "INTEGER", false, 0),
                ("IPv4", "INTEGER", true, 0), ("IPv6", "INTEGER", true, 0),
            ],
            [], [("Probes", "ProbeId", "Id", "CASCADE")], ProbeChecks.ProbeRuns, cancellationToken)
        && await TableMatchesAsync(db, "ProbeNodeStates",
            [
                ("ProbeId", "INTEGER", true, 1), ("NodeId", "INTEGER", true, 2), ("EndpointVersion", "INTEGER", true, 0),
                ("CredentialHash", "TEXT", true, 0), ("ConsecutiveFailures", "INTEGER", true, 0),
                ("LastObservedAt", "INTEGER", true, 0), ("LastSuccessAt", "INTEGER", false, 0),
                ("LastTcpOutcome", "INTEGER", true, 0), ("LastTcpLatencyMs", "INTEGER", false, 0),
                ("LastUdpOutcome", "INTEGER", true, 0), ("LastUdpLatencyMs", "INTEGER", false, 0),
            ],
            [], [("Nodes", "NodeId", "Id", "CASCADE"), ("Probes", "ProbeId", "Id", "CASCADE")], ProbeChecks.ProbeNodeStates, cancellationToken)
        && await TableMatchesAsync(db, "ProbeResults",
            [
                ("RunId", "INTEGER", true, 1), ("NodeId", "INTEGER", true, 2),
                ("TcpOutcome", "INTEGER", true, 0), ("TcpLatencyMs", "INTEGER", false, 0),
                ("UdpOutcome", "INTEGER", true, 0), ("UdpLatencyMs", "INTEGER", false, 0),
            ],
            [], [("Nodes", "NodeId", "Id", "CASCADE"), ("ProbeRuns", "RunId", "Id", "CASCADE")], ProbeChecks.ProbeResults, cancellationToken)
        && await IndexMatchesAsync(db, "Probes", "IX_Probes_Name", true, ["Name"], cancellationToken)
        && await IndexMatchesAsync(db, "Probes", "IX_Probes_TokenHash", true, ["TokenHash"], cancellationToken)
        && await IndexMatchesAsync(db, "Probes", "IX_Probes_OwnerUserId", false, ["OwnerUserId"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeRuns", "IX_ProbeRuns_ProbeId_StartedAt", false, ["ProbeId", "StartedAt"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeRuns", "IX_ProbeRuns_StartedAt", false, ["StartedAt"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeNodeStates", "sqlite_autoindex_ProbeNodeStates_1", true, ["ProbeId", "NodeId"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeNodeStates", "IX_ProbeNodeStates_NodeId", false, ["NodeId"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeResults", "sqlite_autoindex_ProbeResults_1", true, ["RunId", "NodeId"], cancellationToken)
        && await IndexMatchesAsync(db, "ProbeResults", "IX_ProbeResults_NodeId_RunId", false, ["NodeId", "RunId"], cancellationToken);

    private static async Task<bool> TagRuleSchemaMatchesAsync(StorageContext db, CancellationToken cancellationToken) =>
        await TableMatchesAsync(db, "TagRules",
            [("Id", "INTEGER", true, 1), ("Tag", "TEXT", true, 0)],
            [], [], ProbeChecks.TagRules, cancellationToken)
        && await TableMatchesAsync(db, "TagRuleConditions",
            [("RuleId", "INTEGER", true, 1), ("Kind", "INTEGER", true, 2), ("ProbeId", "INTEGER", true, 3)],
            [], [("TagRules", "RuleId", "Id", "CASCADE"), ("Probes", "ProbeId", "Id", "RESTRICT")], ProbeChecks.TagRuleConditions, cancellationToken)
        // An extra unique index on Tag would silently prevent OR alternatives.
        && await IndexMatchesAsync(db, "TagRules", "IX_TagRules_Tag", false, ["Tag"], cancellationToken, expectedCount: 1)
        && await IndexMatchesAsync(db, "TagRuleConditions", "sqlite_autoindex_TagRuleConditions_1", true, ["RuleId", "Kind", "ProbeId"], cancellationToken)
        && await IndexMatchesAsync(db, "TagRuleConditions", "IX_TagRuleConditions_ProbeId", false, ["ProbeId"], cancellationToken, expectedCount: 2);

    private static async Task<bool> TableMatchesAsync(
        StorageContext db,
        string table,
        (string Name, string Type, bool NotNull, int PrimaryKey)[] columns,
        (string Column, string Value)[] defaults,
        (string Table, string From, string To, string OnDelete)[] foreignKeys,
        (string Name, string Sql)[] checks,
        CancellationToken cancellationToken)
    {
        var tables = await ReadRowsAsync(db, $"SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = '{table}'",
            reader => reader.GetString(0), cancellationToken);
        if (tables.Count != 1)
            return false;
        // Compare whole constraints regardless of line breaks. A comment could hide a constraint that no longer applies.
        string sql = string.Join(' ', tables[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (checks.Any(check => !sql.Contains($"CONSTRAINT \"{check.Name}\" CHECK ({check.Sql})", StringComparison.Ordinal))
            || sql.Contains("--", StringComparison.Ordinal) || sql.Contains("/*", StringComparison.Ordinal)
            || sql.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase))
            return false;

        var actualColumns = await ReadRowsAsync(db, $"PRAGMA table_info(\"{table}\")",
            reader => (Column: (reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), reader.GetInt32(5)),
                Default: reader.IsDBNull(4) ? null : reader.GetString(4)), cancellationToken);
        var actualForeignKeys = await ReadRowsAsync(db, $"PRAGMA foreign_key_list(\"{table}\")",
            reader => (reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(6)), cancellationToken);
        return actualColumns.Select(x => x.Column).SequenceEqual(columns)
            && actualColumns.Where(x => x.Default is not null).Select(x => (x.Column.Item1, x.Default!)).SequenceEqual(defaults)
            && actualForeignKeys.Count == foreignKeys.Length && foreignKeys.All(actualForeignKeys.Contains);
    }

    private static async Task<bool> IndexMatchesAsync(
        StorageContext db, string table, string indexName, bool unique, string[] keys, CancellationToken cancellationToken, int? expectedCount = null)
    {
        var indexes = await ReadRowsAsync(
            db,
            $"PRAGMA index_list(\"{table}\")",
            reader => (Name: reader.GetString(1), Unique: reader.GetInt32(2) != 0, Partial: reader.GetInt32(4) != 0),
            cancellationToken);
        if ((expectedCount is not null && indexes.Count != expectedCount) || !indexes.Contains((indexName, unique, false)))
            return false;

        // Rows whose last column is 0 are the row ID that SQLite appends, not key columns.
        var columns = await ReadRowsAsync(
            db,
            $"PRAGMA index_xinfo(\"{indexName}\")",
            reader => (
                Name: reader.IsDBNull(2) ? "" : reader.GetString(2),
                Descending: reader.GetInt32(3) != 0,
                Collation: reader.IsDBNull(4) ? "" : reader.GetString(4),
                IsKey: reader.GetInt32(5) != 0),
            cancellationToken);
        return columns.Where(x => x.IsKey).SequenceEqual(keys.Select(name => (name, false, "BINARY", true)));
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

    /// <summary>
    /// Rebuilds the schema to use native INTEGER storage for counters, limits, and Unix-second timestamps,
    /// removes AUTOINCREMENT and ID-allocator columns, makes Users.Id the primary key, switches Memberships
    /// to UserId, and drops redundant UserName copies from known-user traffic samples.
    /// </summary>
    private static async Task UpgradeV11ToV12Async(StorageContext db, bool hasBearerTable, CancellationToken cancellationToken)
    {
        await ValidateNonNegativeInt64ColumnsAsync(db, "Users", ["DataLimitInBytes", "PerGroupDataLimitInBytes"], [], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "Memberships", ["DataLimitInBytes"], [], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "Groups", ["DataLimitInBytes", "PerUserDataLimitInBytes"], ["OutlineAccessKeyDataLimit"], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "OutlineKeys", [], ["DataLimit"], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "OutlineUsage", ["Bytes"], [], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "SsmTrafficSamples",
            ["DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"], [], cancellationToken);
        await ValidateNonNegativeInt64ColumnsAsync(db, "SsmUserTrafficSamples",
            ["DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions"], [], cancellationToken);

        var outlineTimestamps = await ReadRowsAsync(
            db,
            "SELECT Id, HasOutlineServerInfo, OutlineCreatedTimestamp FROM Groups",
            reader =>
            {
                int id = reader.GetInt32(0);
                bool hasInfo = reader.GetInt64(1) != 0;
                long? seconds = null;
                if (hasInfo && !reader.IsDBNull(2))
                {
                    object raw = reader.GetValue(2);
                    if (raw is long existingSeconds)
                        seconds = existingSeconds;
                    else if (raw is string text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                        && parsed != DateTimeOffset.MinValue)
                        seconds = parsed.ToUnixTimeSeconds();
                }
                return (Id: id, CreatedAt: seconds);
            },
            cancellationToken);

        bool membershipsHasUserName = await ColumnExistsAsync(db, "Memberships", "UserName", cancellationToken);
        bool samplesHasMilliseconds = await ColumnExistsAsync(db, "SsmTrafficSamples", "CollectedAtUnixTimeMilliseconds", cancellationToken);

        string membershipInsert = membershipsHasUserName
            ? """
              INSERT INTO "Memberships_v12" ("UserId", "GroupId", "Method", "Password", "DataLimitInBytes")
              SELECT u."Id", m."GroupId", m."Method", m."Password", CAST(m."DataLimitInBytes" AS INTEGER)
              FROM "Memberships" m JOIN "Users" u ON u."Name" = m."UserName";
              """
            : """
              INSERT INTO "Memberships_v12" ("UserId", "GroupId", "Method", "Password", "DataLimitInBytes")
              SELECT "UserId", "GroupId", "Method", "Password", CAST("DataLimitInBytes" AS INTEGER)
              FROM "Memberships";
              """;

        string collectedAtExpr = samplesHasMilliseconds
            ? """CASE WHEN "CollectedAtUnixTimeMilliseconds" >= 0 OR "CollectedAtUnixTimeMilliseconds" % 1000 = 0 THEN "CollectedAtUnixTimeMilliseconds" / 1000 ELSE ("CollectedAtUnixTimeMilliseconds" / 1000) - 1 END"""
            : "\"CollectedAt\"";

        bool hasLegacySettingsColumns = await ColumnExistsAsync(db, "Settings", "ApiServerSecretPath", cancellationToken);
        string settingsSelect = hasLegacySettingsColumns
            ? """
                SELECT "Id", "UserDataUsageDefaultSortBy", "GroupDataUsageDefaultSortBy",
                    "OutlineServerApplyDefaultUserOnAssociation", "OutlineServerApplyDataLimitOnAssociation",
                    "OutlineServerGlobalDefaultUser", "ApiRequestConcurrency", "SsmTrafficRetentionDays",
                    "ApiServerBaseUrl", "ApiServerSecretPath", "ServiceRunIntervalSecs",
                    "ServicePullFromServers", "ServiceDeployToServers"
                FROM "Settings"
                """
            : """
                SELECT "Id", 0, 0, 1, 1, '', "ApiRequestConcurrency", "SsmTrafficRetentionDays",
                    "ApiServerBaseUrl", '', 900, 1, 0
                FROM "Settings"
                """;

        await db.Database.ExecuteSqlRawAsync("""
            PRAGMA defer_foreign_keys = ON;

            CREATE TABLE "Revisions_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Revisions" PRIMARY KEY,
                "SchemaVersion" INTEGER NOT NULL,
                "Revision" INTEGER NOT NULL
            );
            INSERT INTO "Revisions_v12" ("Id", "SchemaVersion", "Revision")
            SELECT "Id", "SchemaVersion", "Revision" FROM "Revisions";

            CREATE TABLE "Settings_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                "UserDataUsageDefaultSortBy" INTEGER NOT NULL,
                "GroupDataUsageDefaultSortBy" INTEGER NOT NULL,
                "OutlineServerApplyDefaultUserOnAssociation" INTEGER NOT NULL,
                "OutlineServerApplyDataLimitOnAssociation" INTEGER NOT NULL,
                "OutlineServerGlobalDefaultUser" TEXT NOT NULL,
                "ApiRequestConcurrency" INTEGER NOT NULL,
                "SsmTrafficRetentionDays" INTEGER NOT NULL,
                "ApiServerBaseUrl" TEXT NOT NULL,
                "ApiServerSecretPath" TEXT NOT NULL,
                "ServiceRunIntervalSecs" INTEGER NOT NULL,
                "ServicePullFromServers" INTEGER NOT NULL,
                "ServiceDeployToServers" INTEGER NOT NULL
            );
            INSERT INTO "Settings_v12" ("Id", "UserDataUsageDefaultSortBy", "GroupDataUsageDefaultSortBy",
                "OutlineServerApplyDefaultUserOnAssociation", "OutlineServerApplyDataLimitOnAssociation",
                "OutlineServerGlobalDefaultUser", "ApiRequestConcurrency", "SsmTrafficRetentionDays",
                "ApiServerBaseUrl", "ApiServerSecretPath", "ServiceRunIntervalSecs",
                "ServicePullFromServers", "ServiceDeployToServers")
            {settingsSelect};

            CREATE TABLE "Users_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "DeliverySecret" TEXT NOT NULL,
                "DataLimitInBytes" INTEGER NOT NULL,
                "PerGroupDataLimitInBytes" INTEGER NOT NULL,
                CONSTRAINT "CK_Users_NonNegative" CHECK (DataLimitInBytes >= 0 AND PerGroupDataLimitInBytes >= 0)
            );
            INSERT INTO "Users_v12" ("Id", "Name", "DeliverySecret", "DataLimitInBytes", "PerGroupDataLimitInBytes")
            SELECT "Id", "Name", "DeliverySecret", CAST("DataLimitInBytes" AS INTEGER), CAST("PerGroupDataLimitInBytes" AS INTEGER)
            FROM "Users";

            CREATE TABLE "Groups_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Groups" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "OwnerUserId" INTEGER NULL,
                "IsPublic" INTEGER NOT NULL,
                "DataLimitInBytes" INTEGER NOT NULL,
                "PerUserDataLimitInBytes" INTEGER NOT NULL,
                "OutlineApiUrl" TEXT NULL,
                "OutlineCertSha256" TEXT NULL,
                "HasOutlineServerInfo" INTEGER NOT NULL,
                "OutlineName" TEXT NULL,
                "OutlineServerId" TEXT NULL,
                "OutlineMetricsEnabled" INTEGER NOT NULL,
                "OutlineCreatedTimestamp" INTEGER NULL,
                "OutlineVersion" TEXT NULL,
                "OutlineAccessKeyDataLimit" INTEGER NULL,
                "OutlinePortForNewAccessKeys" INTEGER NOT NULL,
                "OutlineHostnameForAccessKeys" TEXT NULL,
                "HasOutlineAccessKeys" INTEGER NOT NULL,
                "HasOutlineDataUsage" INTEGER NOT NULL,
                "SsmBaseUri" TEXT NULL,
                "SsmEndpointExempt" INTEGER NOT NULL,
                "SsmServerMethod" TEXT NULL,
                "SsmServerName" TEXT NULL,
                "SsmApiVersion" TEXT NULL,
                CONSTRAINT "CK_Groups_NonNegative" CHECK (DataLimitInBytes >= 0 AND PerUserDataLimitInBytes >= 0 AND (OutlineAccessKeyDataLimit IS NULL OR OutlineAccessKeyDataLimit >= 0)),
                CONSTRAINT "FK_Groups_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users_v12" ("Id") ON DELETE SET NULL
            );
            INSERT INTO "Groups_v12" ("Id", "Name", "OwnerUserId", "IsPublic", "DataLimitInBytes", "PerUserDataLimitInBytes",
                "OutlineApiUrl", "OutlineCertSha256", "HasOutlineServerInfo", "OutlineName", "OutlineServerId",
                "OutlineMetricsEnabled", "OutlineCreatedTimestamp", "OutlineVersion", "OutlineAccessKeyDataLimit",
                "OutlinePortForNewAccessKeys", "OutlineHostnameForAccessKeys", "HasOutlineAccessKeys",
                "HasOutlineDataUsage", "SsmBaseUri", "SsmEndpointExempt", "SsmServerMethod", "SsmServerName", "SsmApiVersion")
            SELECT "Id", "Name", "OwnerUserId", "IsPublic", CAST("DataLimitInBytes" AS INTEGER), CAST("PerUserDataLimitInBytes" AS INTEGER),
                "OutlineApiUrl", "OutlineCertSha256", "HasOutlineServerInfo", "OutlineName", "OutlineServerId",
                "OutlineMetricsEnabled", NULL, "OutlineVersion",
                CASE WHEN "OutlineAccessKeyDataLimit" IS NULL THEN NULL ELSE CAST("OutlineAccessKeyDataLimit" AS INTEGER) END,
                "OutlinePortForNewAccessKeys", "OutlineHostnameForAccessKeys", "HasOutlineAccessKeys",
                "HasOutlineDataUsage", "SsmBaseUri", "SsmEndpointExempt", "SsmServerMethod", "SsmServerName", "SsmApiVersion"
            FROM "Groups";

            CREATE TABLE "Memberships_v12" (
                "UserId" INTEGER NOT NULL,
                "GroupId" INTEGER NOT NULL,
                "Method" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "DataLimitInBytes" INTEGER NOT NULL,
                CONSTRAINT "PK_Memberships" PRIMARY KEY ("UserId", "GroupId"),
                CONSTRAINT "CK_Memberships_NonNegative" CHECK (DataLimitInBytes >= 0),
                CONSTRAINT "FK_Memberships_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v12" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Memberships_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users_v12" ("Id") ON DELETE CASCADE
            );
            {membershipInsert}

            CREATE TABLE "Nodes_v12" (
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
                CONSTRAINT "FK_Nodes_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v12" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Nodes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users_v12" ("Id") ON DELETE SET NULL
            );
            INSERT INTO "Nodes_v12" ("GroupId", "Name", "Uuid", "Host", "Port", "Plugin", "PluginVersion",
                "PluginOpts", "PluginArguments", "Deactivated", "OwnerUserId")
            SELECT "GroupId", "Name", "Uuid", "Host", "Port", "Plugin", "PluginVersion",
                "PluginOpts", "PluginArguments", "Deactivated", "OwnerUserId"
            FROM "Nodes";

            CREATE TABLE "NodeValues_v12" (
                "GroupId" INTEGER NOT NULL,
                "NodeName" TEXT NOT NULL,
                "IsIdentityPsk" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Value" TEXT NOT NULL,
                CONSTRAINT "PK_NodeValues" PRIMARY KEY ("GroupId", "NodeName", "IsIdentityPsk", "Position"),
                CONSTRAINT "FK_NodeValues_Nodes_GroupId_NodeName" FOREIGN KEY ("GroupId", "NodeName") REFERENCES "Nodes_v12" ("GroupId", "Name") ON DELETE CASCADE
            );
            INSERT INTO "NodeValues_v12" ("GroupId", "NodeName", "IsIdentityPsk", "Position", "Value")
            SELECT "GroupId", "NodeName", "IsIdentityPsk", "Position", "Value"
            FROM "NodeValues";

            CREATE TABLE "OutlineKeys_v12" (
                "GroupId" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Id" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "Method" TEXT NOT NULL,
                "DataLimit" INTEGER NULL,
                "AccessUrl" TEXT NOT NULL,
                CONSTRAINT "PK_OutlineKeys" PRIMARY KEY ("GroupId", "Position"),
                CONSTRAINT "CK_OutlineKeys_NonNegative" CHECK (DataLimit IS NULL OR DataLimit >= 0),
                CONSTRAINT "FK_OutlineKeys_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v12" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "OutlineKeys_v12" ("GroupId", "Position", "Id", "Name", "Password", "Port", "Method", "DataLimit", "AccessUrl")
            SELECT "GroupId", "Position", COALESCE("Id", ''), "Name", "Password", "Port", "Method",
                CASE WHEN "DataLimit" IS NULL THEN NULL ELSE CAST("DataLimit" AS INTEGER) END,
                "AccessUrl"
            FROM "OutlineKeys";

            CREATE TABLE "OutlineUsage_v12" (
                "GroupId" INTEGER NOT NULL,
                "KeyId" INTEGER NOT NULL,
                "Bytes" INTEGER NOT NULL,
                CONSTRAINT "PK_OutlineUsage" PRIMARY KEY ("GroupId", "KeyId"),
                CONSTRAINT "CK_OutlineUsage_NonNegative" CHECK (Bytes >= 0),
                CONSTRAINT "FK_OutlineUsage_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v12" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "OutlineUsage_v12" ("GroupId", "KeyId", "Bytes")
            SELECT "GroupId", "KeyId", CAST("Bytes" AS INTEGER)
            FROM "OutlineUsage";

            CREATE TABLE "SsmTrafficSamples_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmTrafficSamples" PRIMARY KEY,
                "GroupId" INTEGER NOT NULL,
                "CollectedAt" INTEGER NOT NULL,
                "DownlinkPackets" INTEGER NOT NULL,
                "DownlinkBytes" INTEGER NOT NULL,
                "UplinkPackets" INTEGER NOT NULL,
                "UplinkBytes" INTEGER NOT NULL,
                "TcpSessions" INTEGER NOT NULL,
                "UdpSessions" INTEGER NOT NULL,
                CONSTRAINT "CK_SsmTrafficSamples_NonNegative" CHECK (DownlinkPackets >= 0 AND DownlinkBytes >= 0 AND UplinkPackets >= 0 AND UplinkBytes >= 0 AND TcpSessions >= 0 AND UdpSessions >= 0),
                CONSTRAINT "FK_SsmTrafficSamples_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups_v12" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "SsmTrafficSamples_v12" ("Id", "GroupId", "CollectedAt",
                "DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
            SELECT "Id", "GroupId", {collectedAtExpr},
                CAST("DownlinkPackets" AS INTEGER), CAST("DownlinkBytes" AS INTEGER),
                CAST("UplinkPackets" AS INTEGER), CAST("UplinkBytes" AS INTEGER),
                CAST("TcpSessions" AS INTEGER), CAST("UdpSessions" AS INTEGER)
            FROM "SsmTrafficSamples";

            CREATE TABLE "SsmUserTrafficSamples_v12" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmUserTrafficSamples" PRIMARY KEY,
                "SampleId" INTEGER NOT NULL,
                "UserId" INTEGER NULL,
                "UserName" TEXT NULL,
                "DownlinkPackets" INTEGER NOT NULL,
                "DownlinkBytes" INTEGER NOT NULL,
                "UplinkPackets" INTEGER NOT NULL,
                "UplinkBytes" INTEGER NOT NULL,
                "TcpSessions" INTEGER NOT NULL,
                "UdpSessions" INTEGER NOT NULL,
                CONSTRAINT "CK_SsmUserTrafficSamples_NonNegative" CHECK (DownlinkPackets >= 0 AND DownlinkBytes >= 0 AND UplinkPackets >= 0 AND UplinkBytes >= 0 AND TcpSessions >= 0 AND UdpSessions >= 0),
                CONSTRAINT "CK_SsmUserTrafficSamples_UserIdentity" CHECK (UserId IS NOT NULL OR UserName IS NOT NULL),
                CONSTRAINT "FK_SsmUserTrafficSamples_SsmTrafficSamples_SampleId" FOREIGN KEY ("SampleId") REFERENCES "SsmTrafficSamples_v12" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_SsmUserTrafficSamples_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users_v12" ("Id") ON DELETE SET NULL
            );
            INSERT INTO "SsmUserTrafficSamples_v12" ("Id", "SampleId", "UserId", "UserName",
                "DownlinkPackets", "DownlinkBytes", "UplinkPackets", "UplinkBytes", "TcpSessions", "UdpSessions")
            SELECT "Id", "SampleId", "UserId",
                CASE WHEN "UserId" IS NOT NULL THEN NULL ELSE COALESCE("UserName", '') END,
                CAST("DownlinkPackets" AS INTEGER), CAST("DownlinkBytes" AS INTEGER),
                CAST("UplinkPackets" AS INTEGER), CAST("UplinkBytes" AS INTEGER),
                CAST("TcpSessions" AS INTEGER), CAST("UdpSessions" AS INTEGER)
            FROM "SsmUserTrafficSamples";

            CREATE TABLE "BotAssociations_v12" (
                "TelegramUserId" INTEGER NOT NULL CONSTRAINT "PK_BotAssociations" PRIMARY KEY,
                "UserId" INTEGER NOT NULL,
                CONSTRAINT "FK_BotAssociations_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users_v12" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "BotAssociations_v12" ("TelegramUserId", "UserId")
            SELECT "TelegramUserId", "UserId" FROM "BotAssociations";

            CREATE TABLE "ManagementTokens_v12" (
                "UserId" INTEGER NOT NULL,
                "Name" TEXT NOT NULL,
                "Hash" TEXT NOT NULL,
                CONSTRAINT "PK_ManagementTokens" PRIMARY KEY ("UserId", "Name"),
                CONSTRAINT "CK_ManagementTokens_Hash" CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'),
                CONSTRAINT "FK_ManagementTokens_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users_v12" ("Id") ON DELETE CASCADE
            );
            INSERT INTO "ManagementTokens_v12" ("UserId", "Name", "Hash")
            SELECT "UserId", "Name", "Hash" FROM "ManagementTokens";
            """.Replace("{settingsSelect}", settingsSelect, StringComparison.Ordinal)
               .Replace("{membershipInsert}", membershipInsert, StringComparison.Ordinal)
               .Replace("{collectedAtExpr}", collectedAtExpr, StringComparison.Ordinal), cancellationToken);

        foreach (var (groupId, createdAt) in outlineTimestamps)
        {
            if (createdAt is long seconds)
                await db.Database.ExecuteSqlAsync($"UPDATE Groups_v12 SET OutlineCreatedTimestamp = {seconds} WHERE Id = {groupId}", cancellationToken);
        }

        if (hasBearerTable)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE bearer_tokens_v12 (
                    token_hash BLOB PRIMARY KEY NOT NULL CHECK(length(token_hash)=32),
                    purpose TEXT NOT NULL,
                    owner_user_id INTEGER NULL REFERENCES "Users_v12"(Id) ON DELETE CASCADE,
                    expires_at INTEGER NOT NULL,
                    CHECK((purpose='registration' AND owner_user_id IS NULL) OR (purpose='bot-link' AND owner_user_id IS NOT NULL))
                );
                INSERT INTO bearer_tokens_v12 (token_hash, purpose, owner_user_id, expires_at)
                SELECT token_hash, purpose, owner_user_id,
                    CASE
                        WHEN expires_at >= 10000000000 THEN expires_at / 1000
                        WHEN expires_at <= -10000000000 THEN CASE WHEN expires_at % 1000 = 0 THEN expires_at / 1000 ELSE (expires_at / 1000) - 1 END
                        ELSE expires_at
                    END
                FROM bearer_tokens;
                DROP TABLE bearer_tokens;
                """, cancellationToken);
        }

        await db.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER IF EXISTS "TR_Users_PreserveTrafficUserName";
            DROP TABLE "ManagementTokens";
            DROP TABLE "BotAssociations";
            DROP TABLE "SsmUserTrafficSamples";
            DROP TABLE "SsmTrafficSamples";
            DROP TABLE "OutlineUsage";
            DROP TABLE "OutlineKeys";
            DROP TABLE "NodeValues";
            DROP TABLE "Nodes";
            DROP TABLE "Memberships";
            DROP TABLE "Groups";
            DROP TABLE "Users";
            DROP TABLE "Settings";
            DROP TABLE "Revisions";

            ALTER TABLE "Revisions_v12" RENAME TO "Revisions";
            ALTER TABLE "Settings_v12" RENAME TO "Settings";
            ALTER TABLE "Users_v12" RENAME TO "Users";
            ALTER TABLE "Groups_v12" RENAME TO "Groups";
            ALTER TABLE "Memberships_v12" RENAME TO "Memberships";
            ALTER TABLE "Nodes_v12" RENAME TO "Nodes";
            ALTER TABLE "NodeValues_v12" RENAME TO "NodeValues";
            ALTER TABLE "OutlineKeys_v12" RENAME TO "OutlineKeys";
            ALTER TABLE "OutlineUsage_v12" RENAME TO "OutlineUsage";
            ALTER TABLE "SsmTrafficSamples_v12" RENAME TO "SsmTrafficSamples";
            ALTER TABLE "SsmUserTrafficSamples_v12" RENAME TO "SsmUserTrafficSamples";
            ALTER TABLE "BotAssociations_v12" RENAME TO "BotAssociations";
            ALTER TABLE "ManagementTokens_v12" RENAME TO "ManagementTokens";

            CREATE UNIQUE INDEX "IX_Users_Name" ON "Users" ("Name");
            CREATE INDEX "IX_Users_DeliverySecret" ON "Users" ("DeliverySecret");
            CREATE UNIQUE INDEX "IX_Groups_Name" ON "Groups" ("Name");
            CREATE INDEX "IX_Groups_OwnerUserId" ON "Groups" ("OwnerUserId");
            CREATE INDEX "IX_Memberships_GroupId" ON "Memberships" ("GroupId");
            CREATE INDEX "IX_Nodes_Uuid" ON "Nodes" ("Uuid");
            CREATE INDEX "IX_Nodes_OwnerUserId" ON "Nodes" ("OwnerUserId");
            CREATE INDEX "IX_SsmTrafficSamples_GroupId_CollectedAt" ON "SsmTrafficSamples" ("GroupId", "CollectedAt");
            CREATE INDEX "IX_SsmUserTrafficSamples_SampleId" ON "SsmUserTrafficSamples" ("SampleId");
            CREATE INDEX "IX_SsmUserTrafficSamples_UserId" ON "SsmUserTrafficSamples" ("UserId");
            CREATE INDEX "IX_BotAssociations_UserId" ON "BotAssociations" ("UserId");
            CREATE UNIQUE INDEX "IX_ManagementTokens_Hash" ON "ManagementTokens" ("Hash");
            """, cancellationToken);

        if (hasBearerTable)
        {
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE bearer_tokens_v12 RENAME TO "bearer_tokens";
                CREATE INDEX IX_bearer_tokens_owner_user_id ON bearer_tokens (owner_user_id);
                """, cancellationToken);
        }

        var fkViolations = await ReadRowsAsync(db, "PRAGMA foreign_key_check;", reader => reader.GetString(0), cancellationToken);
        if (fkViolations.Count != 0)
            throw new InvalidDataException($"SQLite foreign key check failed during v12 migration on table \"{fkViolations[0]}\".");
    }

    private static async Task ValidateNonNegativeInt64ColumnsAsync(
        StorageContext db,
        string table,
        string[] requiredColumns,
        string[] nullableColumns,
        CancellationToken cancellationToken)
    {
        foreach (string column in requiredColumns)
        {
            await ValidateSingleNonNegativeInt64ColumnAsync(db, table, column, nullable: false, cancellationToken);
        }
        foreach (string column in nullableColumns)
        {
            await ValidateSingleNonNegativeInt64ColumnAsync(db, table, column, nullable: true, cancellationToken);
        }
    }

    private static async Task ValidateSingleNonNegativeInt64ColumnAsync(
        StorageContext db,
        string table,
        string column,
        bool nullable,
        CancellationToken cancellationToken)
    {
        string nullClause = nullable ? $"\"{column}\" IS NOT NULL AND " : "";
        string sql = $"""
            SELECT "{column}" FROM "{table}"
            WHERE {nullClause}NOT (
                (typeof("{column}") = 'integer' AND "{column}" >= 0)
                OR (typeof("{column}") = 'text' AND CAST("{column}" AS INTEGER) >= 0 AND CAST(CAST("{column}" AS INTEGER) AS TEXT) = "{column}")
            )
            LIMIT 1
            """;
        var invalidValues = await ReadRowsAsync(
            db,
            sql,
            reader => reader.IsDBNull(0) ? "<null>" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? "",
            cancellationToken);
        if (invalidValues.Count == 0)
            return;

        // Allow leading/trailing zeros or whitespace only if every remaining value still parses cleanly as a non-negative Int64.
        string allInvalidSql = $"""
            SELECT "{column}" FROM "{table}"
            WHERE {nullClause}NOT (
                (typeof("{column}") = 'integer' AND "{column}" >= 0)
                OR (typeof("{column}") = 'text' AND CAST("{column}" AS INTEGER) >= 0 AND CAST(CAST("{column}" AS INTEGER) AS TEXT) = "{column}")
            )
            """;
        var candidates = await ReadRowsAsync(
            db,
            allInvalidSql,
            reader => reader.IsDBNull(0) ? null : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture),
            cancellationToken);
        foreach (string? value in candidates)
        {
            if (value is null || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) || parsed < 0)
                throw new InvalidDataException($"Cannot migrate {table}.{column}: value \"{value}\" is not a valid non-negative 64-bit signed integer.");
        }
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

    private static async Task NormalizeGroupServerIdsAsync(StorageContext db, CancellationToken cancellationToken)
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
    }

    private static async Task NormalizeNodeUuidsAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var nodes = await ReadRowsAsync(db, "SELECT Id, Uuid FROM Nodes ORDER BY GroupId, Name COLLATE BINARY",
            reader => (Id: reader.GetInt32(0), Uuid: reader.GetString(1)), cancellationToken);
        var used = new HashSet<Guid>();
        var repairs = new List<(int Id, string Uuid)>();
        foreach (var (id, uuid) in nodes)
        {
            string canonical = ToStorageGuid(NodeRecord.AllocateUuid(uuid, used));
            if (uuid != canonical)
                repairs.Add((id, canonical));
        }

        // On a database that already has the unique index, free later duplicates before canonicalizing the first occurrence.
        for (int i = repairs.Count - 1; i >= 0; i--)
        {
            var (id, uuid) = repairs[i];
            await db.Database.ExecuteSqlAsync($"UPDATE Nodes SET Uuid = {uuid} WHERE Id = {id}", cancellationToken);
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
