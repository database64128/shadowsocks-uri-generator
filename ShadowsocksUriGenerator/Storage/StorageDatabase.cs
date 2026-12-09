using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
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

    public async Task<DatabaseSession> LoadAsync(CancellationToken cancellationToken = default)
    {
        var db = new StorageContext(options);
        try
        {
            await db.Database.OpenConnectionAsync(cancellationToken);
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var sqliteTransaction = connection.BeginTransaction(deferred: true);
            await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction, cancellationToken)
                ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
            var (revision, nextUserId) = ReadRevision(db);
            await transaction.CommitAsync(cancellationToken);
            return new DatabaseSession(db, revision, nextUserId);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    internal async Task<TResult> ExecuteReadTransactionAsync<TResult>(Func<StorageContext, DatabaseSession, CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var sqliteTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        var (revision, nextUserId) = ReadRevision(db);
        using var session = new DatabaseSession(db, revision, nextUserId);
        var result = await action(db, session, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static (long Revision, int NextUserId) ReadRevision(StorageContext db)
    {
        var record = db.Revisions.AsNoTracking().Single(x => x.Id == 1);
        ValidateSchema(record.SchemaVersion);
        return (record.Revision, record.NextUserId);
    }

    /// <summary>
    /// Executes one mutation under a SQLite write transaction, serializing it with other writers.
    /// The callback is not retried and must not retain or dispose the session. External effects
    /// cannot be rolled back if the process fails or the database commit fails.
    /// </summary>
    public Task<TResult> ExecuteWriteAsync<TResult>(Func<DatabaseSession, CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return ExecuteWriteIfChangedAsync(async (session, token) => (await action(session, token), true), cancellationToken);
    }

    /// <summary>Executes a serialized mutation, saving only when the callback reports a change.</summary>
    public Task<TResult> ExecuteWriteIfChangedAsync<TResult>(Func<DatabaseSession, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return ExecuteTransactionAsync((_, session, token) => action(session, token), cancellationToken);
    }

    internal async Task<TResult> ExecuteTransactionAsync<TResult>(Func<StorageContext, DatabaseSession, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (revision, nextUserId) = ReadRevision(db);
        using var session = new DatabaseSession(db, revision, nextUserId);
        var (result, changed) = await action(db, session, cancellationToken);
        if (changed)
            await SaveCoreAsync(db, session, cancellationToken);
        else
            await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static Users LoadUsers(StorageContext db, int nextUserId)
    {
        var users = new Users { NextUserId = nextUserId };
        foreach (var row in db.Users.AsNoTracking().ToList())
            users.UserDict.Add(row.Name, new User { Id = row.Id, DeliverySecret = row.DeliverySecret, DataLimitInBytes = row.DataLimitInBytes, PerGroupDataLimitInBytes = row.PerGroupDataLimitInBytes, BytesUsed = row.BytesUsed });
        users.EnsureIdentityIds();
        foreach (var row in db.Memberships.AsNoTracking().ToList())
            users.UserDict[row.UserName].Memberships.Add(row.GroupName, new MemberInfo(row.Method, row.Password) { DataLimitInBytes = row.DataLimitInBytes, BytesUsed = row.BytesUsed, BytesRemaining = row.BytesRemaining });
        return users;
    }

    internal static Nodes LoadNodes(StorageContext db)
    {
        var nodes = new Nodes();
        try
        {
            foreach (var row in db.Groups.AsNoTracking().ToList())
            {
                var group = new Group { OwnerId = row.OwnerUserId, IsPublic = row.IsPublic, DataLimitInBytes = row.DataLimitInBytes, PerUserDataLimitInBytes = row.PerUserDataLimitInBytes, BytesUsed = row.BytesUsed };
                if (row.OutlineApiUrl is not null)
                    group.OutlineApiKey = new(new Uri(row.OutlineApiUrl), row.OutlineCertSha256);
                if (row.HasOutlineServerInfo)
                    group.OutlineServerInfo = new OutlineServerInfo { Name = row.OutlineName!, ServerId = row.OutlineServerId!, MetricsEnabled = row.OutlineMetricsEnabled, CreatedTimestampMs = row.OutlineCreatedTimestamp, Version = row.OutlineVersion!, AccessKeyDataLimit = row.OutlineAccessKeyDataLimit is ulong limit ? new(limit) : null, PortForNewAccessKeys = row.OutlinePortForNewAccessKeys, HostnameForAccessKeys = row.OutlineHostnameForAccessKeys! };
                if (row.HasOutlineAccessKeys)
                    group.OutlineAccessKeys = [];
                if (row.HasOutlineDataUsage)
                    group.OutlineDataUsage = new([]);
                if (row.SsmBaseUri is not null)
                {
                    group.SSMv1Server = new SSMv1Server { BaseUri = new Uri(row.SsmBaseUri), ServerMethod = row.SsmServerMethod! };
                    if (row.SsmServerName is not null && row.SsmApiVersion is not null)
                        group.SSMv1Server.ServerInfo = new SSMv1ServerInfo { Server = row.SsmServerName, ApiVersion = row.SsmApiVersion };
                }
                nodes.Groups.Add(row.Name, group);
            }
            foreach (var row in db.Nodes.AsNoTracking().ToList())
                nodes.Groups[row.GroupName].NodeDict.Add(row.Name, new Node { Uuid = row.Uuid, Host = row.Host, Port = row.Port, Plugin = row.Plugin, PluginVersion = row.PluginVersion, PluginOpts = row.PluginOpts, PluginArguments = row.PluginArguments, Deactivated = row.Deactivated, OwnerId = row.OwnerUserId });
            foreach (var row in db.NodeValues.AsNoTracking().OrderBy(x => x.Position).ToList())
            {
                var node = nodes.Groups[row.GroupName].NodeDict[row.NodeName];
                (row.IsIdentityPsk ? node.IdentityPSKs : node.Tags).Add(row.Value);
            }
            foreach (var row in db.OutlineKeys.AsNoTracking().OrderBy(x => x.Position).ToList())
                nodes.Groups[row.GroupName].OutlineAccessKeys!.Add(new OutlineAccessKey { Id = row.Id, Name = row.Name, Password = row.Password, Port = row.Port, Method = row.Method, DataLimit = row.DataLimit is ulong limit ? new(limit) : null, AccessUrl = row.AccessUrl });
            foreach (var row in db.OutlineUsage.AsNoTracking().ToList())
                nodes.Groups[row.GroupName].OutlineDataUsage!.BytesTransferredByUserId.Add(row.KeyId, row.Bytes);
            var statsByKey = new Dictionary<(string, int), SSMv1Server.SSMv1StatsWithDate>();
            foreach (var row in db.SsmStats.AsNoTracking().OrderBy(x => x.Position).ToList())
            {
                var stats = new SSMv1Server.SSMv1StatsWithDate { Date = row.Date, GroupStats = new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions } };
                statsByKey.Add((row.GroupName, row.Position), stats);
                var server = nodes.Groups[row.GroupName].SSMv1Server!;
                if (row.Position == -1) server.CurrentStats = stats;
                else server.HistoricalStats.Enqueue(stats);
            }
            foreach (var row in db.SsmUserStats.AsNoTracking().ToList())
                statsByKey[(row.GroupName, row.Position)].UserStats.Add(row.UserName, new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions });
            return nodes;
        }
        catch
        {
            nodes.Dispose();
            throw;
        }
    }

    internal static Settings LoadSettings(StorageContext db) =>
        RecordMapper.ToSettings(db.Settings.AsNoTracking().Single(x => x.Id == 1));

    internal static BotData? LoadBot(StorageContext db)
    {
        var botRecord = db.BotSettings.AsNoTracking().SingleOrDefault(x => x.Id == 1);
        var botAssociations = db.BotAssociations.AsNoTracking().ToDictionary(x => x.TelegramUserId, x => x.UserId);
        if (botRecord is null && botAssociations.Count != 0)
            throw new InvalidDataException("The database contains Telegram associations without bot settings.");
        return botRecord is null ? null : new BotData
        {
            BotToken = botRecord.BotToken,
            ServiceName = botRecord.ServiceName,
            UsersCanSeeAllUsers = botRecord.UsersCanSeeAllUsers,
            UsersCanSeeAllGroups = botRecord.UsersCanSeeAllGroups,
            UsersCanSeeGroupDataUsage = botRecord.UsersCanSeeGroupDataUsage,
            UsersCanSeeGroupDataLimit = botRecord.UsersCanSeeGroupDataLimit,
            AllowChatAssociation = botRecord.AllowChatAssociation,
            ChatAssociations = botAssociations,
        };
    }


    public Task<long> SaveAsync(DatabaseSession session, CancellationToken cancellationToken = default) =>
        SaveAsync(session, session.BotLoaded ? session.Bot : null, cancellationToken);

    /// <summary>Saves the sections materialized in the session; a null bot value leaves bot configuration unchanged.</summary>
    public async Task<long> SaveAsync(DatabaseSession session, BotData? botData, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (botData is not null)
            session.Bot = botData;
        var revision = await SaveCoreAsync(db, session, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return revision;
    }

    /// <summary>Rotates a delivery secret.</summary>
    public Task<string?> RotateUserDeliverySecretAsync(string username, CancellationToken cancellationToken = default) =>
        ExecuteTransactionAsync((_, session, _) =>
        {
            var secret = session.Users.RotateDeliverySecret(username);
            return Task.FromResult((secret, secret is not null));
        }, cancellationToken);

    private static async Task<long> SaveCoreAsync(StorageContext db, DatabaseSession session, CancellationToken cancellationToken)
    {
        bool usersLoaded = session.UsersLoaded;
        bool nodesLoaded = session.NodesLoaded;
        bool settingsLoaded = session.SettingsLoaded;
        bool botLoaded = session.BotLoaded;
        if (nodesLoaded && !usersLoaded && session.Nodes.Groups.Values.Any(group => group.IsPublic))
        {
            _ = session.Users;
            usersLoaded = true;
        }
        if (usersLoaded && !nodesLoaded)
        {
            var publicGroups = await db.Groups.AsNoTracking()
                .Where(x => x.IsPublic)
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken);
            foreach (var user in session.Users.UserDict.Values)
                foreach (string group in publicGroups)
                    user.Memberships.TryAdd(group, new MemberInfo());
        }
        if (nodesLoaded && usersLoaded)
            GroupMembershipSynchronizer.EnsurePublicMemberships(session.Users, session.Nodes);
        long nextRevision = checked(session.Revision + 1);

        if (usersLoaded && (session.Users.Version != Users.DefaultVersion || session.Users.UserDict.Values.Any(user => user.Credentials is not null)))
            throw new InvalidDataException("Legacy users must be upgraded before saving to SQLite.");
        if (nodesLoaded && session.Nodes.Version != Nodes.DefaultVersion)
            throw new InvalidDataException("Legacy nodes must be upgraded before saving to SQLite.");
        if (settingsLoaded && session.Settings.Version != Settings.DefaultVersion)
            throw new InvalidDataException("Legacy settings must be upgraded before saving to SQLite.");
        if (usersLoaded)
            session.Users.EnsureIdentityIds();

        var schemaVersion = await db.Revisions.Where(x => x.Id == 1).Select(x => x.SchemaVersion).SingleAsync(cancellationToken);
        ValidateSchema(schemaVersion);
        int nextUserId = usersLoaded
            ? session.Users.NextUserId
            : await db.Revisions.Where(x => x.Id == 1).Select(x => x.NextUserId).SingleAsync(cancellationToken);
        int updated = await db.Revisions.Where(x => x.Id == 1 && x.Revision == session.Revision).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Revision, x => x.Revision + 1)
            .SetProperty(x => x.NextUserId, nextUserId), cancellationToken);
        if (updated != 1)
            throw new DbUpdateConcurrencyException("The database changed since this session was loaded.");

        if (usersLoaded)
        {
            var oldUsers = await db.Users.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            foreach (var (name, user) in session.Users.UserDict)
            {
                if (oldUsers.TryGetValue(user.Id, out var oldName) && oldName != name)
                {
                    await db.Memberships.Where(x => x.UserName == oldName).ExecuteDeleteAsync(cancellationToken);
                    await db.Database.ExecuteSqlAsync($"UPDATE Users SET Name = {name} WHERE Id = {user.Id}", cancellationToken);
                }
            }
            var userIds = session.Users.UserDict.Values.Select(x => x.Id).ToHashSet();
            foreach (var token in await db.ManagementTokens.ToListAsync(cancellationToken))
                if (!userIds.Contains(token.UserId))
                    db.ManagementTokens.Remove(token);
            RecordMapper.AddUsers(db, session.Users);
        }

        if (nodesLoaded)
        {
            if (usersLoaded)
            {
                var userIds = session.Users.UserDict.Values.Select(x => x.Id).ToHashSet();
                foreach (var group in session.Nodes.Groups.Values)
                {
                    if (group.OwnerId is int groupOwner && !userIds.Contains(groupOwner))
                    {
                        group.OwnerId = null;
                        group.OwnerUuid = null;
                    }
                    foreach (var node in group.NodeDict.Values)
                        if (node.OwnerId is int nodeOwner && !userIds.Contains(nodeOwner))
                        {
                            node.OwnerId = null;
                            node.OwnerUuid = null;
                        }
                }
            }
            RecordMapper.AddNodes(db, session.Nodes, usersLoaded ? session.Users : null);
        }

        if (settingsLoaded)
            db.Settings.Add(RecordMapper.ToRecord(session.Settings));

        BotData? botData = botLoaded ? session.Bot : null;
        if (botData is not null)
        {
            if (usersLoaded)
            {
                var userIds = session.Users.UserDict.Values.Select(x => x.Id).ToHashSet();
                foreach (var telegramId in botData.ChatAssociations.Where(x => !userIds.Contains(x.Value)).Select(x => x.Key).ToArray())
                    botData.ChatAssociations.Remove(telegramId);
            }
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = botData.BotToken, ServiceName = botData.ServiceName, UsersCanSeeAllUsers = botData.UsersCanSeeAllUsers, UsersCanSeeAllGroups = botData.UsersCanSeeAllGroups, UsersCanSeeGroupDataUsage = botData.UsersCanSeeGroupDataUsage, UsersCanSeeGroupDataLimit = botData.UsersCanSeeGroupDataLimit, AllowChatAssociation = botData.AllowChatAssociation });
            foreach (var (telegramId, userId) in botData.ChatAssociations)
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserId = userId });
        }

        if (usersLoaded)
        {
            await SynchronizeAsync(db, db.Users, cancellationToken);
            await SynchronizeAsync(db, db.Memberships, cancellationToken);
        }
        if (nodesLoaded)
        {
            await SynchronizeAsync(db, db.Groups, cancellationToken);
            await SynchronizeAsync(db, db.Nodes, cancellationToken);
            await SynchronizeAsync(db, db.NodeValues, cancellationToken);
            await SynchronizeAsync(db, db.OutlineKeys, cancellationToken);
            await SynchronizeAsync(db, db.OutlineUsage, cancellationToken);
            await SynchronizeAsync(db, db.SsmStats, cancellationToken);
            await SynchronizeAsync(db, db.SsmUserStats, cancellationToken);
        }
        if (settingsLoaded)
            await SynchronizeAsync(db, db.Settings, cancellationToken);
        if (botData is not null)
        {
            await SynchronizeAsync(db, db.BotSettings, cancellationToken);
            await SynchronizeAsync(db, db.BotAssociations, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return nextRevision;
    }

    private static async Task SynchronizeAsync<TEntity>(StorageContext db, DbSet<TEntity> set, CancellationToken cancellationToken) where TEntity : class
    {
        var keyProperties = db.Model.FindEntityType(typeof(TEntity))!.FindPrimaryKey()!.Properties;
        object?[] Key(TEntity entity)
        {
            var values = db.Entry(entity).CurrentValues;
            return [.. keyProperties.Select(property => values[property.Name])];
        }

        var desired = db.ChangeTracker.Entries<TEntity>()
            .Where(entry => entry.State == EntityState.Added)
            .ToDictionary(entry => Key(entry.Entity), entry => entry, KeyComparer.Instance);
        foreach (var existing in await set.AsNoTracking().ToListAsync(cancellationToken))
        {
            if (desired.TryGetValue(Key(existing), out var entry))
            {
                entry.State = EntityState.Unchanged;
                entry.OriginalValues.SetValues(existing);
            }
            else
                set.Remove(existing);
        }
    }

    private sealed class KeyComparer : IEqualityComparer<object?[]>
    {
        public static KeyComparer Instance { get; } = new();
        public bool Equals(object?[]? x, object?[]? y) => ReferenceEquals(x, y) || (x is not null && y is not null && x.SequenceEqual(y));
        public int GetHashCode(object?[] values)
        {
            var hash = new HashCode();
            foreach (var value in values)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private static void ValidateSchema(int version)
    {
        if (version != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported SQLite schema version {version}; expected {CurrentSchemaVersion}.");
    }
}
