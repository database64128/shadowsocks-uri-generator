using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Storage;

public sealed class SnapshotStore(DbContextOptions<StorageContext> options)
{
    public const int CurrentSchemaVersion = 4;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var created = await db.Database.EnsureCreatedAsync(cancellationToken);
        if (created)
        {
            db.Revisions.Add(new RevisionRecord { Id = 1, SchemaVersion = CurrentSchemaVersion, NextUserId = 1 });
            db.Settings.Add(SnapshotMapper.ToRecord(new Settings()));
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

        // The schema may have changed after releasing the read snapshot and before acquiring this lock.
        await using var writeTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (schemaVersion, hasBearerTableAfterLock) = await ReadSchemaAsync(db, cancellationToken);
        if (schemaVersion == 1)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "ManagementTokens" ("UserUuid" TEXT NOT NULL, "Name" TEXT NOT NULL, "Hash" TEXT NOT NULL, CONSTRAINT "PK_ManagementTokens" PRIMARY KEY ("UserUuid", "Name"), CONSTRAINT "CK_ManagementTokens_Hash" CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'));
                CREATE UNIQUE INDEX "IX_ManagementTokens_Hash" ON "ManagementTokens" ("Hash");
                CREATE TABLE "TelegramApprovals" ("TelegramUserId" INTEGER NOT NULL CONSTRAINT "PK_TelegramApprovals" PRIMARY KEY, "UserUuid" TEXT NOT NULL);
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
        if (version != 1 && version != 2 && version != 3)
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
        var approvals = await ReadRowsAsync(db, "SELECT TelegramUserId, UserUuid FROM TelegramApprovals", reader => (reader.GetInt64(0), reader.GetString(1)), cancellationToken);
        var tokens = await ReadRowsAsync(db, "SELECT UserUuid, Name, Hash FROM ManagementTokens", reader => (reader.GetString(0), reader.GetString(1), reader.GetString(2)), cancellationToken);
        var references = groupOwners.Select(row => row.Item2).Concat(nodeOwners.Select(row => row.Item3))
            .Concat(associations.Select(row => row.Item2)).Concat(approvals.Select(row => row.Item2)).Concat(tokens.Select(row => row.Item1));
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
            CREATE TABLE TelegramApprovals_v3 (TelegramUserId INTEGER NOT NULL PRIMARY KEY, UserId INTEGER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE);
            CREATE TABLE ManagementTokens_v3 (UserId INTEGER NOT NULL REFERENCES Users(Id) ON DELETE CASCADE, Name TEXT NOT NULL, Hash TEXT NOT NULL, CONSTRAINT PK_ManagementTokens PRIMARY KEY (UserId, Name), CONSTRAINT CK_ManagementTokens_Hash CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'));
            """, cancellationToken);
        foreach (var row in associations)
            if (Resolve(row.Item2) is int userId)
                await db.Database.ExecuteSqlAsync($"INSERT INTO BotAssociations_v3 (TelegramUserId, UserId) VALUES ({row.Item1}, {userId})", cancellationToken);
        foreach (var row in approvals)
            if (Resolve(row.Item2) is int userId)
                await db.Database.ExecuteSqlAsync($"INSERT INTO TelegramApprovals_v3 (TelegramUserId, UserId) VALUES ({row.Item1}, {userId})", cancellationToken);
        foreach (var row in tokens)
            if (Resolve(row.Item1) is int userId)
                await db.Database.ExecuteSqlAsync($"INSERT INTO ManagementTokens_v3 (UserId, Name, Hash) VALUES ({userId}, {row.Item2}, {row.Item3})", cancellationToken);

        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE BotAssociations;
            ALTER TABLE BotAssociations_v3 RENAME TO BotAssociations;
            CREATE INDEX IX_BotAssociations_UserId ON BotAssociations (UserId);
            DROP TABLE TelegramApprovals;
            ALTER TABLE TelegramApprovals_v3 RENAME TO TelegramApprovals;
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

    public async Task<StorageSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var sqliteTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        var snapshot = await LoadCoreAsync(db, cancellationToken);
        try
        {
            await transaction.CommitAsync(cancellationToken);
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    internal async Task<TResult> ExecuteReadTransactionAsync<TResult>(Func<StorageContext, StorageSnapshot, CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var sqliteTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        using var snapshot = await LoadCoreAsync(db, cancellationToken);
        var result = await action(db, snapshot, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Executes one mutation under a SQLite write transaction, serializing it with other writers.
    /// The callback is not retried and must not retain or dispose the snapshot. External effects
    /// cannot be rolled back if the process fails or the database commit fails.
    /// </summary>
    public Task<TResult> ExecuteWriteAsync<TResult>(Func<StorageSnapshot, CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return ExecuteWriteIfChangedAsync(async (snapshot, token) => (await action(snapshot, token), true), cancellationToken);
    }

    /// <summary>Executes a serialized mutation, saving only when the callback reports a change.</summary>
    public Task<TResult> ExecuteWriteIfChangedAsync<TResult>(Func<StorageSnapshot, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        return ExecuteTransactionAsync((_, snapshot, token) => action(snapshot, token), cancellationToken);
    }

    internal async Task<TResult> ExecuteTransactionAsync<TResult>(Func<StorageContext, StorageSnapshot, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        using var snapshot = await LoadCoreAsync(db, cancellationToken);
        var (result, changed) = await action(db, snapshot, cancellationToken);
        if (changed)
            await SaveCoreAsync(db, snapshot, snapshot.Bot, cancellationToken);
        else
            await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<StorageSnapshot> LoadCoreAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var revisionRecord = await db.Revisions.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
        ValidateSchema(revisionRecord.SchemaVersion);
        long revision = revisionRecord.Revision;
        var settings = SnapshotMapper.ToSettings(await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken));
        var botRecord = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        var botAssociations = await db.BotAssociations.AsNoTracking().ToDictionaryAsync(x => x.TelegramUserId, x => x.UserId, cancellationToken);
        if (botRecord is null && botAssociations.Count != 0)
            throw new InvalidDataException("The database contains Telegram associations without bot settings.");
        BotData? bot = botRecord is null ? null : new BotData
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
        var users = new Users { NextUserId = revisionRecord.NextUserId };
        foreach (var row in await db.Users.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict.Add(row.Name, new User { Id = row.Id, DeliverySecret = row.DeliverySecret, DataLimitInBytes = row.DataLimitInBytes, PerGroupDataLimitInBytes = row.PerGroupDataLimitInBytes, BytesUsed = row.BytesUsed });
        users.EnsureIdentityIds();
        foreach (var row in await db.Memberships.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict[row.UserName].Memberships.Add(row.GroupName, new MemberInfo(row.Method, row.Password) { DataLimitInBytes = row.DataLimitInBytes, BytesUsed = row.BytesUsed, BytesRemaining = row.BytesRemaining });
        var usersById = users.UserDict.Values.GroupBy(user => user.Id).ToDictionary(group => group.Key, group => group.Count() == 1 ? group.Single() : null);
        var approved = new Dictionary<long, string>();
        foreach (var row in await db.TelegramApprovals.AsNoTracking().ToListAsync(cancellationToken))
            if (botAssociations.TryGetValue(row.TelegramUserId, out var userId) && row.UserId == userId && usersById.TryGetValue(userId, out var user) && user is not null)
                approved.Add(row.TelegramUserId, user.DeliverySecret);

        var nodes = new Nodes();
        try
        {
            foreach (var row in await db.Groups.AsNoTracking().ToListAsync(cancellationToken))
            {
                var group = new Group { OwnerId = row.OwnerUserId, DataLimitInBytes = row.DataLimitInBytes, PerUserDataLimitInBytes = row.PerUserDataLimitInBytes, BytesUsed = row.BytesUsed };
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
            foreach (var row in await db.Nodes.AsNoTracking().ToListAsync(cancellationToken))
                nodes.Groups[row.GroupName].NodeDict.Add(row.Name, new Node { Uuid = row.Uuid, Host = row.Host, Port = row.Port, Plugin = row.Plugin, PluginVersion = row.PluginVersion, PluginOpts = row.PluginOpts, PluginArguments = row.PluginArguments, Deactivated = row.Deactivated, OwnerId = row.OwnerUserId });
            foreach (var row in await db.NodeValues.AsNoTracking().OrderBy(x => x.Position).ToListAsync(cancellationToken))
            {
                var node = nodes.Groups[row.GroupName].NodeDict[row.NodeName];
                (row.IsIdentityPsk ? node.IdentityPSKs : node.Tags).Add(row.Value);
            }
            foreach (var row in await db.OutlineKeys.AsNoTracking().OrderBy(x => x.Position).ToListAsync(cancellationToken))
                nodes.Groups[row.GroupName].OutlineAccessKeys!.Add(new OutlineAccessKey { Id = row.Id, Name = row.Name, Password = row.Password, Port = row.Port, Method = row.Method, DataLimit = row.DataLimit is ulong limit ? new(limit) : null, AccessUrl = row.AccessUrl });
            foreach (var row in await db.OutlineUsage.AsNoTracking().ToListAsync(cancellationToken))
                nodes.Groups[row.GroupName].OutlineDataUsage!.BytesTransferredByUserId.Add(row.KeyId, row.Bytes);
            var statsByKey = new Dictionary<(string, int), SSMv1Server.SSMv1StatsWithDate>();
            foreach (var row in await db.SsmStats.AsNoTracking().OrderBy(x => x.Position).ToListAsync(cancellationToken))
            {
                var stats = new SSMv1Server.SSMv1StatsWithDate { Date = row.Date, GroupStats = new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions } };
                statsByKey.Add((row.GroupName, row.Position), stats);
                var server = nodes.Groups[row.GroupName].SSMv1Server!;
                if (row.Position == -1) server.CurrentStats = stats;
                else server.HistoricalStats.Enqueue(stats);
            }
            foreach (var row in await db.SsmUserStats.AsNoTracking().ToListAsync(cancellationToken))
                statsByKey[(row.GroupName, row.Position)].UserStats.Add(row.UserName, new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions });
            return new StorageSnapshot(revision, users, nodes, settings, bot) { ApprovedTelegramAssociations = approved };
        }
        catch
        {
            nodes.Dispose();
            throw;
        }
    }

    public Task<long> SaveAsync(StorageSnapshot snapshot, CancellationToken cancellationToken = default) => SaveAsync(snapshot, snapshot.Bot, cancellationToken);

    /// <summary>Saves a snapshot; a null bot value leaves existing bot configuration and associations unchanged.</summary>
    public async Task<long> SaveAsync(StorageSnapshot snapshot, BotData? botData, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var revision = await SaveCoreAsync(db, snapshot, botData, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return revision;
    }

    /// <summary>Rotates a delivery secret.</summary>
    public Task<string?> RotateUserDeliverySecretAsync(string username, CancellationToken cancellationToken = default) =>
        ExecuteTransactionAsync((_, snapshot, _) =>
        {
            var secret = snapshot.Users.RotateDeliverySecret(username);
            return Task.FromResult((secret, secret is not null));
        }, cancellationToken);

    private static async Task<long> SaveCoreAsync(StorageContext db, StorageSnapshot snapshot, BotData? botData, CancellationToken cancellationToken)
    {
        long nextRevision = checked(snapshot.Revision + 1);
        if (snapshot.Users.Version != Users.DefaultVersion || snapshot.Nodes.Version != Nodes.DefaultVersion || snapshot.Settings.Version != Settings.DefaultVersion || snapshot.Users.UserDict.Values.Any(user => user.Credentials is not null))
            throw new InvalidDataException("Legacy data must be upgraded before saving to SQLite.");
        snapshot.Users.EnsureIdentityIds();

        var schemaVersion = await db.Revisions.Where(x => x.Id == 1).Select(x => x.SchemaVersion).SingleAsync(cancellationToken);
        ValidateSchema(schemaVersion);
        int updated = await db.Revisions.Where(x => x.Id == 1 && x.Revision == snapshot.Revision).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Revision, x => x.Revision + 1)
            .SetProperty(x => x.NextUserId, snapshot.Users.NextUserId), cancellationToken);
        if (updated != 1)
            throw new DbUpdateConcurrencyException("The database changed since this snapshot was loaded.");
        var oldUsers = await db.Users.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        foreach (var (name, user) in snapshot.Users.UserDict)
        {
            if (oldUsers.TryGetValue(user.Id, out var oldName) && oldName != name)
            {
                await db.Memberships.Where(x => x.UserName == oldName).ExecuteDeleteAsync(cancellationToken);
                await db.Database.ExecuteSqlAsync($"UPDATE Users SET Name = {name} WHERE Id = {user.Id}", cancellationToken);
            }
        }
        var userIds = snapshot.Users.UserDict.Values.Select(x => x.Id).ToHashSet();
        foreach (var group in snapshot.Nodes.Groups.Values)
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
        if (botData is not null)
            foreach (var telegramId in botData.ChatAssociations.Where(x => !userIds.Contains(x.Value)).Select(x => x.Key).ToArray())
                botData.ChatAssociations.Remove(telegramId);
        foreach (var token in await db.ManagementTokens.ToListAsync(cancellationToken))
            if (!userIds.Contains(token.UserId)) db.ManagementTokens.Remove(token);
        var associations = botData?.ChatAssociations ?? await db.BotAssociations.AsNoTracking().ToDictionaryAsync(x => x.TelegramUserId, x => x.UserId, cancellationToken);
        foreach (var approval in await db.TelegramApprovals.ToListAsync(cancellationToken))
            if (!userIds.Contains(approval.UserId) || !associations.TryGetValue(approval.TelegramUserId, out var associated) || associated != approval.UserId)
                db.TelegramApprovals.Remove(approval);
        SnapshotMapper.AddUsers(db, snapshot.Users);
        SnapshotMapper.AddNodes(db, snapshot.Nodes, snapshot.Users);
        db.Settings.Add(SnapshotMapper.ToRecord(snapshot.Settings));
        if (botData is not null)
        {
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = botData.BotToken, ServiceName = botData.ServiceName, UsersCanSeeAllUsers = botData.UsersCanSeeAllUsers, UsersCanSeeAllGroups = botData.UsersCanSeeAllGroups, UsersCanSeeGroupDataUsage = botData.UsersCanSeeGroupDataUsage, UsersCanSeeGroupDataLimit = botData.UsersCanSeeGroupDataLimit, AllowChatAssociation = botData.AllowChatAssociation });
            foreach (var (telegramId, userId) in botData.ChatAssociations)
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserId = userId });
        }
        await SynchronizeAsync(db, db.Users, cancellationToken);
        await SynchronizeAsync(db, db.Memberships, cancellationToken);
        await SynchronizeAsync(db, db.Groups, cancellationToken);
        await SynchronizeAsync(db, db.Nodes, cancellationToken);
        await SynchronizeAsync(db, db.NodeValues, cancellationToken);
        await SynchronizeAsync(db, db.OutlineKeys, cancellationToken);
        await SynchronizeAsync(db, db.OutlineUsage, cancellationToken);
        await SynchronizeAsync(db, db.SsmStats, cancellationToken);
        await SynchronizeAsync(db, db.SsmUserStats, cancellationToken);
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
