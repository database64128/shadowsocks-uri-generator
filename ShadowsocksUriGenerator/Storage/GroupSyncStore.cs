using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>
/// Loads and saves only the groups taking part in one pull/deploy operation.
/// User rows and memberships are loaded because server-side credential synchronization
/// can add or update users and credentials for the selected groups.
/// </summary>
public sealed class GroupSyncStore(DbContextOptions<StorageContext> options)
{
    public async Task<GroupSyncState> LoadAsync(IReadOnlyCollection<string>? groupNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
        await using var sqliteTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(sqliteTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        var state = await LoadCoreAsync(db, groupNames, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return state;
    }

    public async Task<Settings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return SnapshotMapper.ToSettings(await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken));
    }

    public async Task<OwnedGroupSyncOutcome> SyncForUserAsync(
        int userId,
        IReadOnlyList<string>? requestedGroups,
        bool pull,
        CancellationToken cancellationToken = default)
    {
        var (resolution, groupNames) = await ResolveGroupNamesAsync(userId, requestedGroups, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groupNames.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));

        using var state = await LoadAsync(groupNames, cancellationToken);
        var report = await GroupSyncService.RunAsync(state.Nodes, state.Users, state.Settings, groupNames, pull, cancellationToken);
        await SaveAsync(state, groupNames, cancellationToken);
        return new(OwnedResourceResult.Success, report);
    }

    private async Task<(OwnedResourceResult Resolution, IReadOnlyList<string> GroupNames)> ResolveGroupNamesAsync(int userId, IReadOnlyList<string>? requestedGroups, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        var exists = await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken);
        if (!exists)
            return (OwnedResourceResult.UserNotFound, []);

        var owned = await db.Groups.AsNoTracking()
            .Where(x => x.OwnerUserId == userId)
            .Select(x => x.Name)
            .ToArrayAsync(cancellationToken);
        if (requestedGroups is null || requestedGroups.Count == 0)
            return (OwnedResourceResult.Success, owned);

        var requested = requestedGroups.Distinct(StringComparer.Ordinal).ToArray();
        var existing = await db.Groups.AsNoTracking()
            .Where(x => requested.Contains(x.Name))
            .Select(x => x.Name)
            .ToArrayAsync(cancellationToken);
        if (existing.Length != requested.Length)
            return (OwnedResourceResult.NotFound, []);

        var ownedSet = owned.ToHashSet(StringComparer.Ordinal);
        foreach (string group in requested)
            if (!ownedSet.Contains(group))
                return (OwnedResourceResult.Forbidden, []);
        return (OwnedResourceResult.Success, requested);
    }

    private static async Task<GroupSyncState> LoadCoreAsync(StorageContext db, IReadOnlyCollection<string>? groupNames, CancellationToken cancellationToken)
    {
        var revisionRecord = await db.Revisions.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
        var users = new Users { NextUserId = revisionRecord.NextUserId };
        foreach (var row in await db.Users.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict.Add(row.Name, new User { Id = row.Id, DeliverySecret = row.DeliverySecret, DataLimitInBytes = row.DataLimitInBytes, PerGroupDataLimitInBytes = row.PerGroupDataLimitInBytes, BytesUsed = row.BytesUsed });
        users.EnsureIdentityIds();
        foreach (var row in await db.Memberships.AsNoTracking().ToListAsync(cancellationToken))
            users.UserDict[row.UserName].Memberships.Add(row.GroupName, new MemberInfo(row.Method, row.Password) { DataLimitInBytes = row.DataLimitInBytes, BytesUsed = row.BytesUsed, BytesRemaining = row.BytesRemaining });

        var groups = new Nodes();
        IQueryable<GroupRecord> groupQuery = db.Groups.AsNoTracking();
        IQueryable<NodeRecord> nodeQuery = db.Nodes.AsNoTracking();
        IQueryable<NodeValueRecord> valueQuery = db.NodeValues.AsNoTracking();
        IQueryable<OutlineKeyRecord> keyQuery = db.OutlineKeys.AsNoTracking();
        IQueryable<OutlineUsageRecord> usageQuery = db.OutlineUsage.AsNoTracking();
        IQueryable<SsmStatsRecord> statsQuery = db.SsmStats.AsNoTracking();
        IQueryable<SsmUserStatsRecord> userStatsQuery = db.SsmUserStats.AsNoTracking();
        if (groupNames is not null)
        {
            var names = groupNames.ToArray();
            groupQuery = groupQuery.Where(x => names.Contains(x.Name));
            nodeQuery = nodeQuery.Where(x => names.Contains(x.GroupName));
            valueQuery = valueQuery.Where(x => names.Contains(x.GroupName));
            keyQuery = keyQuery.Where(x => names.Contains(x.GroupName));
            usageQuery = usageQuery.Where(x => names.Contains(x.GroupName));
            statsQuery = statsQuery.Where(x => names.Contains(x.GroupName));
            userStatsQuery = userStatsQuery.Where(x => names.Contains(x.GroupName));
        }

        foreach (var row in await groupQuery.ToListAsync(cancellationToken))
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
            groups.Groups.Add(row.Name, group);
        }
        foreach (var row in await nodeQuery.ToListAsync(cancellationToken))
            groups.Groups[row.GroupName].NodeDict.Add(row.Name, new Node { Uuid = row.Uuid, Host = row.Host, Port = row.Port, Plugin = row.Plugin, PluginVersion = row.PluginVersion, PluginOpts = row.PluginOpts, PluginArguments = row.PluginArguments, Deactivated = row.Deactivated, OwnerId = row.OwnerUserId });
        foreach (var row in await valueQuery.OrderBy(x => x.Position).ToListAsync(cancellationToken))
        {
            var node = groups.Groups[row.GroupName].NodeDict[row.NodeName];
            (row.IsIdentityPsk ? node.IdentityPSKs : node.Tags).Add(row.Value);
        }
        foreach (var row in await keyQuery.OrderBy(x => x.Position).ToListAsync(cancellationToken))
            groups.Groups[row.GroupName].OutlineAccessKeys!.Add(new OutlineAccessKey { Id = row.Id, Name = row.Name, Password = row.Password, Port = row.Port, Method = row.Method, DataLimit = row.DataLimit is ulong limit ? new(limit) : null, AccessUrl = row.AccessUrl });
        foreach (var row in await usageQuery.ToListAsync(cancellationToken))
            groups.Groups[row.GroupName].OutlineDataUsage!.BytesTransferredByUserId.Add(row.KeyId, row.Bytes);

        var statsByKey = new Dictionary<(string, int), SSMv1Server.SSMv1StatsWithDate>();
        foreach (var row in await statsQuery.OrderBy(x => x.Position).ToListAsync(cancellationToken))
        {
            var stats = new SSMv1Server.SSMv1StatsWithDate { Date = row.Date, GroupStats = new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions } };
            statsByKey.Add((row.GroupName, row.Position), stats);
            var server = groups.Groups[row.GroupName].SSMv1Server!;
            if (row.Position == -1) server.CurrentStats = stats;
            else server.HistoricalStats.Enqueue(stats);
        }
        foreach (var row in await userStatsQuery.ToListAsync(cancellationToken))
            statsByKey[(row.GroupName, row.Position)].UserStats.Add(row.UserName, new SSMv1StatsBase { DownlinkPackets = row.DownlinkPackets, DownlinkBytes = row.DownlinkBytes, UplinkPackets = row.UplinkPackets, UplinkBytes = row.UplinkBytes, TcpSessions = row.TcpSessions, UdpSessions = row.UdpSessions });

        var settings = SnapshotMapper.ToSettings(await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken));
        return new GroupSyncState(revisionRecord.Revision, users, groups, settings);
    }

    public async Task SaveAsync(GroupSyncState state, IReadOnlyCollection<string> groupNames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int updated = await db.Revisions.Where(x => x.Id == 1 && x.Revision == state.Revision)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Revision, x => x.Revision + 1)
                .SetProperty(x => x.NextUserId, state.Users.NextUserId), cancellationToken);
        if (updated != 1)
            throw new DbUpdateConcurrencyException("The database changed since the group sync data was loaded.");

        var existingUsers = await db.Users.ToListAsync(cancellationToken);
        var stateUsersById = state.Users.UserDict.ToDictionary(x => x.Value.Id);
        foreach (var user in existingUsers)
        {
            if (!stateUsersById.TryGetValue(user.Id, out var entry))
                continue;
            user.Name = entry.Key;
            user.DeliverySecret = entry.Value.DeliverySecret;
            user.DataLimitInBytes = entry.Value.DataLimitInBytes;
            user.PerGroupDataLimitInBytes = entry.Value.PerGroupDataLimitInBytes;
            user.BytesUsed = entry.Value.BytesUsed;
        }

        var names = groupNames.ToArray();
        await db.Memberships.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.SsmUserStats.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.SsmStats.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineUsage.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineKeys.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.NodeValues.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.Nodes.Where(x => names.Contains(x.GroupName)).ExecuteDeleteAsync(cancellationToken);
        await db.Groups.Where(x => names.Contains(x.Name)).ExecuteDeleteAsync(cancellationToken);

        GroupMembershipSynchronizer.EnsurePublicMemberships(state.Users, state.Nodes);
        SnapshotMapper.AddNodes(db, state.Nodes, state.Users);
        foreach (var (name, user) in state.Users.UserDict)
            foreach (var (group, membership) in user.Memberships)
                if (names.Contains(group, StringComparer.Ordinal))
                    db.Memberships.Add(new MembershipRecord { UserName = name, GroupName = group, Method = membership.Method, Password = membership.Password, DataLimitInBytes = membership.DataLimitInBytes, BytesUsed = membership.BytesUsed, BytesRemaining = membership.BytesRemaining });

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}

/// <summary>The scoped data needed for one pull/deploy operation.</summary>
public sealed record GroupSyncState(long Revision, Users Users, Nodes Nodes, Settings Settings) : IDisposable
{
    public void Dispose() => Nodes.Dispose();
}
