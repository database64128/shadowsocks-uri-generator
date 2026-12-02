using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;

namespace ShadowsocksUriGenerator.Storage;

public sealed class SnapshotStore(DbContextOptions<StorageContext> options)
{
    public const int CurrentSchemaVersion = 2;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var created = await db.Database.EnsureCreatedAsync(cancellationToken);
        if (created)
        {
            db.Revisions.Add(new RevisionRecord { Id = 1, SchemaVersion = CurrentSchemaVersion });
            db.Settings.Add(SnapshotMapper.ToRecord(new Settings()));
            await db.SaveChangesAsync(cancellationToken);
        }
        else
            await UpgradeAsync(cancellationToken);
    }

    /// <summary>Upgrades an existing database under a serialized transaction.</summary>
    public async Task UpgradeAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var revision = await db.Revisions.SingleOrDefaultAsync(x => x.Id == 1, cancellationToken)
            ?? throw new InvalidDataException("The SQLite database is missing its storage revision.");
        if (revision.SchemaVersion == 1)
        {
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TABLE "ManagementTokens" ("UserUuid" TEXT NOT NULL, "Name" TEXT NOT NULL, "Hash" TEXT NOT NULL, CONSTRAINT "PK_ManagementTokens" PRIMARY KEY ("UserUuid", "Name"), CONSTRAINT "CK_ManagementTokens_Hash" CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'));
                CREATE UNIQUE INDEX "IX_ManagementTokens_Hash" ON "ManagementTokens" ("Hash");
                CREATE TABLE "TelegramApprovals" ("TelegramUserId" INTEGER NOT NULL CONSTRAINT "PK_TelegramApprovals" PRIMARY KEY, "UserUuid" TEXT NOT NULL);
                """, cancellationToken);
            revision.SchemaVersion = CurrentSchemaVersion;
            await db.SaveChangesAsync(cancellationToken);
        }
        else
            ValidateSchema(revision.SchemaVersion);
        await transaction.CommitAsync(cancellationToken);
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
        var botAssociations = await db.BotAssociations.AsNoTracking().ToDictionaryAsync(x => x.TelegramUserId, x => x.UserUuid, cancellationToken);
        if (botRecord is null && botAssociations.Count != 0)
            throw new InvalidDataException("The database contains Telegram associations without bot settings.");
        BotData? bot = botRecord is null ? null : new BotData
        {
            BotToken = botRecord.BotToken, ServiceName = botRecord.ServiceName, UsersCanSeeAllUsers = botRecord.UsersCanSeeAllUsers,
            UsersCanSeeAllGroups = botRecord.UsersCanSeeAllGroups, UsersCanSeeGroupDataUsage = botRecord.UsersCanSeeGroupDataUsage,
            UsersCanSeeGroupDataLimit = botRecord.UsersCanSeeGroupDataLimit, AllowChatAssociation = botRecord.AllowChatAssociation,
            ChatAssociations = botAssociations,
        };
        var users = new Users();
        foreach (var row in await db.Users.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict.Add(row.Name, new User { Uuid = row.Uuid, DataLimitInBytes = row.DataLimitInBytes, PerGroupDataLimitInBytes = row.PerGroupDataLimitInBytes, BytesUsed = row.BytesUsed });
        foreach (var row in await db.Memberships.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict[row.UserName].Memberships.Add(row.GroupName, new MemberInfo(row.Method, row.Password) { DataLimitInBytes = row.DataLimitInBytes, BytesUsed = row.BytesUsed, BytesRemaining = row.BytesRemaining });
        var userCounts = users.UserDict.Values.GroupBy(user => user.Uuid, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var approved = new Dictionary<long, string>();
        foreach (var row in await db.TelegramApprovals.AsNoTracking().ToListAsync(cancellationToken))
            if (botAssociations.TryGetValue(row.TelegramUserId, out var uuid) && row.UserUuid == uuid && userCounts.TryGetValue(uuid, out var count) && count == 1)
                approved.Add(row.TelegramUserId, uuid);

        var nodes = new Nodes();
        try
        {
            foreach (var row in await db.Groups.AsNoTracking().ToListAsync(cancellationToken))
            {
                var group = new Group { OwnerUuid = row.OwnerUuid, DataLimitInBytes = row.DataLimitInBytes, PerUserDataLimitInBytes = row.PerUserDataLimitInBytes, BytesUsed = row.BytesUsed };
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
                nodes.Groups[row.GroupName].NodeDict.Add(row.Name, new Node { Uuid = row.Uuid, Host = row.Host, Port = row.Port, Plugin = row.Plugin, PluginVersion = row.PluginVersion, PluginOpts = row.PluginOpts, PluginArguments = row.PluginArguments, Deactivated = row.Deactivated, OwnerUuid = row.OwnerUuid });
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

    private static async Task<long> SaveCoreAsync(StorageContext db, StorageSnapshot snapshot, BotData? botData, CancellationToken cancellationToken)
    {
        long nextRevision = checked(snapshot.Revision + 1);
        if (snapshot.Users.Version != Users.DefaultVersion || snapshot.Nodes.Version != Nodes.DefaultVersion || snapshot.Settings.Version != Settings.DefaultVersion || snapshot.Users.UserDict.Values.Any(user => user.Credentials is not null))
            throw new InvalidDataException("Legacy data must be upgraded before saving to SQLite.");

        var schemaVersion = await db.Revisions.Where(x => x.Id == 1).Select(x => x.SchemaVersion).SingleAsync(cancellationToken);
        ValidateSchema(schemaVersion);
        int updated = await db.Revisions.Where(x => x.Id == 1 && x.Revision == snapshot.Revision).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        if (updated != 1)
            throw new DbUpdateConcurrencyException("The database changed since this snapshot was loaded.");
        var userCounts = snapshot.Users.UserDict.Values.Where(x => x.Uuid is not null).GroupBy(x => x.Uuid, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);
        bool IsUniqueUser(string uuid) => userCounts.TryGetValue(uuid, out var count) && count == 1;
        foreach (var token in await db.ManagementTokens.ToListAsync(cancellationToken))
            if (!IsUniqueUser(token.UserUuid)) db.ManagementTokens.Remove(token);
        var associations = botData?.ChatAssociations ?? await db.BotAssociations.AsNoTracking().ToDictionaryAsync(x => x.TelegramUserId, x => x.UserUuid, cancellationToken);
        foreach (var approval in await db.TelegramApprovals.ToListAsync(cancellationToken))
            if (!IsUniqueUser(approval.UserUuid) || !associations.TryGetValue(approval.TelegramUserId, out var associated) || associated != approval.UserUuid)
                db.TelegramApprovals.Remove(approval);
        SnapshotMapper.AddUsers(db, snapshot.Users);
        SnapshotMapper.AddNodes(db, snapshot.Nodes);
        db.Settings.Add(SnapshotMapper.ToRecord(snapshot.Settings));
        if (botData is not null)
        {
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = botData.BotToken, ServiceName = botData.ServiceName, UsersCanSeeAllUsers = botData.UsersCanSeeAllUsers, UsersCanSeeAllGroups = botData.UsersCanSeeAllGroups, UsersCanSeeGroupDataUsage = botData.UsersCanSeeGroupDataUsage, UsersCanSeeGroupDataLimit = botData.UsersCanSeeGroupDataLimit, AllowChatAssociation = botData.AllowChatAssociation });
            foreach (var (telegramId, userUuid) in botData.ChatAssociations)
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserUuid = userUuid });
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
            return keyProperties.Select(property => values[property.Name]).ToArray();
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
