using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Test-only reproduction of the pre-migration session API, used to keep legacy CLI tests honest.</summary>
public sealed class DatabaseSession : IDisposable
{
    private readonly StorageContext? _db;
    private readonly bool _ownsDb;
    private readonly int _nextUserId;
    private Users? _users;
    private Nodes? _nodes;
    private Settings? _settings;
    private BotData? _bot;

    public DatabaseSession(long revision, Users users, Nodes nodes, Settings settings, BotData? bot = null)
    {
        Revision = revision;
        _users = users;
        _nodes = nodes;
        _settings = settings;
        _bot = bot;
        UsersLoaded = true;
        NodesLoaded = true;
        SettingsLoaded = true;
        BotLoaded = true;
    }

    internal DatabaseSession(StorageContext db, long revision, int nextUserId)
    {
        _db = db;
        _ownsDb = true;
        Revision = revision;
        _nextUserId = nextUserId;
    }

    public long Revision { get; }
    public bool UsersLoaded { get; private set; }
    public bool NodesLoaded { get; private set; }
    public bool SettingsLoaded { get; private set; }
    public bool BotLoaded { get; private set; }

    public Users Users
    {
        get
        {
            if (_users is null)
            {
                _users = LoadUsers(_db!, _nextUserId);
                UsersLoaded = true;
            }
            return _users;
        }
    }

    public Nodes Nodes
    {
        get
        {
            if (_nodes is null)
            {
                _nodes = LoadNodes(_db!);
                NodesLoaded = true;
            }
            return _nodes;
        }
    }

    public Settings Settings
    {
        get
        {
            if (_settings is null)
            {
                _settings = RecordMapper.ToSettings(_db!.Settings.AsNoTracking().Single(x => x.Id == 1));
                SettingsLoaded = true;
            }
            return _settings;
        }
    }

    public BotData? Bot
    {
        get
        {
            if (!BotLoaded)
            {
                _bot = LoadBot(_db!);
                BotLoaded = true;
            }
            return _bot;
        }
        set
        {
            _bot = value;
            BotLoaded = true;
        }
    }

    public void Dispose()
    {
        _nodes?.Dispose();
        if (_ownsDb)
            _db?.Dispose();
    }

    private static Users LoadUsers(StorageContext db, int nextUserId)
    {
        var users = new Users { NextUserId = nextUserId };
        foreach (var row in db.Users.AsNoTracking().ToList())
            users.UserDict.Add(row.Name, new User { Id = row.Id, DeliverySecret = row.DeliverySecret, DataLimitInBytes = row.DataLimitInBytes, PerGroupDataLimitInBytes = row.PerGroupDataLimitInBytes, BytesUsed = row.BytesUsed });
        users.EnsureIdentityIds();
        foreach (var row in db.Memberships.AsNoTracking().ToList())
            users.UserDict[row.UserName].Memberships.Add(row.GroupName, new MemberInfo(row.Method, row.Password) { DataLimitInBytes = row.DataLimitInBytes, BytesUsed = row.BytesUsed, BytesRemaining = row.BytesRemaining });
        return users;
    }

    private static Nodes LoadNodes(StorageContext db)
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

    private static BotData? LoadBot(StorageContext db)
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

    internal static async Task<long> SaveCoreAsync(StorageContext db, DatabaseSession session, CancellationToken cancellationToken)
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
            var publicGroups = await db.Groups.AsNoTracking().Where(x => x.IsPublic).Select(x => x.Name).ToArrayAsync(cancellationToken);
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

        int schemaVersion = await db.Revisions.Where(x => x.Id == 1).Select(x => x.SchemaVersion).SingleAsync(cancellationToken);
        if (schemaVersion != StorageDatabase.CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported SQLite schema version {schemaVersion}; expected {StorageDatabase.CurrentSchemaVersion}.");
        int nextUserId = usersLoaded ? session.Users.NextUserId : await db.Revisions.Where(x => x.Id == 1).Select(x => x.NextUserId).SingleAsync(cancellationToken);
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
                        group.OwnerId = null;
                    foreach (var node in group.NodeDict.Values)
                        if (node.OwnerId is int nodeOwner && !userIds.Contains(nodeOwner))
                            node.OwnerId = null;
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
            {
                set.Remove(existing);
            }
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
}

public static class LegacyStorageSessionExtensions
{
    public static async Task<DatabaseSession> LoadAsync(this StorageDatabase store, CancellationToken cancellationToken = default)
    {
        var db = new StorageContext(store.Options);
        try
        {
            var revision = await db.Revisions.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
            if (revision.SchemaVersion != StorageDatabase.CurrentSchemaVersion)
                throw new InvalidDataException($"Unsupported SQLite schema version {revision.SchemaVersion}; expected {StorageDatabase.CurrentSchemaVersion}.");
            return new DatabaseSession(db, revision.Revision, revision.NextUserId);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public static Task<TResult> ExecuteWriteAsync<TResult>(this StorageDatabase store, Func<DatabaseSession, CancellationToken, Task<TResult>> action, CancellationToken cancellationToken = default) =>
        ExecuteTransactionAsync(store, async (session, token) => (await action(session, token), true), cancellationToken);

    public static Task<TResult> ExecuteWriteIfChangedAsync<TResult>(this StorageDatabase store, Func<DatabaseSession, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken = default) =>
        ExecuteTransactionAsync(store, action, cancellationToken);

    private static async Task<TResult> ExecuteTransactionAsync<TResult>(StorageDatabase store, Func<DatabaseSession, CancellationToken, Task<(TResult Result, bool Changed)>> action, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var revision = await db.Revisions.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
        using var session = new DatabaseSession(db, revision.Revision, revision.NextUserId);
        var (result, changed) = await action(session, cancellationToken);
        if (changed)
            await DatabaseSession.SaveCoreAsync(db, session, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public static Task<long> SaveAsync(this StorageDatabase store, DatabaseSession session, CancellationToken cancellationToken = default) =>
        SaveAsync(store, session, session.BotLoaded ? session.Bot : null, cancellationToken);

    public static async Task<long> SaveAsync(this StorageDatabase store, DatabaseSession session, BotData? bot, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (bot is not null)
            session.Bot = bot;
        var revision = await DatabaseSession.SaveCoreAsync(db, session, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return revision;
    }

    public static Task<string?> RotateUserDeliverySecretAsync(this StorageDatabase store, string username, CancellationToken cancellationToken = default) =>
        ExecuteTransactionAsync(store, (session, _) =>
        {
            var secret = session.Users.RotateDeliverySecret(username);
            return Task.FromResult((secret, secret is not null));
        }, cancellationToken);
}
