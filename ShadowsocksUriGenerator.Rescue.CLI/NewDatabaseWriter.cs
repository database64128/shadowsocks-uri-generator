using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Storage;
using System.Text;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class NewDatabaseWriter
{
    public static async Task<int> WriteAsync(
        string databasePath,
        LegacyUsersDocument users,
        LegacyNodesDocument nodes,
        LegacySettingsDocument settings,
        IReadOnlyDictionary<long, int>? telegramAssociations,
        CancellationToken cancellationToken)
    {
        try
        {
            await NewDatabase.CreateAsync(databasePath, async (store, token) =>
            {
                await using var db = new StorageContext(store.Options);
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON", token);
                var revision = await db.Revisions.SingleAsync(x => x.Id == 1, token);
                revision.Revision = 1;

                foreach (var (name, user) in users.Users)
                    db.Users.Add(new UserRecord
                    {
                        Name = name,
                        Id = user.Id,
                        DeliverySecret = user.DeliverySecret,
                        DataLimitInBytes = ToInt64(user.DataLimitInBytes, $"Users[\"{name}\"].DataLimitInBytes"),
                        PerGroupDataLimitInBytes = ToInt64(user.PerGroupDataLimitInBytes, $"Users[\"{name}\"].PerGroupDataLimitInBytes"),
                    });
                var groupIdsByName = new Dictionary<string, int>(nodes.Groups.Count, StringComparer.Ordinal);
                int nextGroupId = 1;
                foreach (var (name, group) in nodes.Groups)
                {
                    int groupId = nextGroupId++;
                    groupIdsByName.Add(name, groupId);
                    db.Groups.Add(ToGroupRecord(groupId, name, group));
                }
                await db.SaveChangesAsync(token);

                var usedRemoteNamesByGroupId = groupIdsByName.Values.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal));
                foreach (var (name, user) in users.Users)
                    foreach (var (groupName, membership) in user.Memberships)
                        if (groupIdsByName.TryGetValue(groupName, out int groupId))
                            db.Memberships.Add(MembershipRemoteNames.Create(
                                user.Id,
                                groupId,
                                name,
                                usedRemoteNamesByGroupId[groupId],
                                membership.Method,
                                membership.Password,
                                ToInt64(membership.DataLimitInBytes, $"Users[\"{name}\"].Memberships[\"{groupName}\"].DataLimitInBytes")));

                var userIdsByName = users.Users.ToDictionary(x => x.Key, x => x.Value.Id, StringComparer.Ordinal);
                var usedUuids = new HashSet<Guid>();
                // Match SQLite's BINARY ordering of UTF-8 names, including supplementary characters.
                var binary = Comparer<byte[]>.Create((a, b) => a.AsSpan().SequenceCompareTo(b));
                int nextNodeId = 1;
                foreach (var (groupName, group) in nodes.Groups)
                {
                    int groupId = groupIdsByName[groupName];
                    foreach (var (nodeName, node) in group.Nodes.OrderBy(x => Encoding.UTF8.GetBytes(x.Key), binary))
                    {
                        var record = new NodeRecord
                        {
                            Id = nextNodeId++,
                            GroupId = groupId,
                            Name = nodeName,
                            Uuid = NodeRecord.AllocateUuid(node.Uuid, usedUuids),
                            Host = node.Host,
                            Port = node.Port,
                            Plugin = node.Plugin,
                            PluginVersion = node.PluginVersion,
                            PluginOpts = node.PluginOpts,
                            PluginArguments = node.PluginArguments,
                            Deactivated = node.Deactivated,
                            OwnerUserId = node.OwnerId,
                        };
                        for (int i = 0; i < node.Tags.Count; i++)
                        {
                            if (string.Equals(node.Tags[i], "TFO", StringComparison.OrdinalIgnoreCase))
                                record.TcpFastOpen = true;
                            else
                                record.Values.Add(new NodeValueRecord { Position = i, Value = node.Tags[i] });
                        }
                        for (int i = 0; i < node.IdentityPSKs.Count; i++)
                            record.Values.Add(new NodeValueRecord { IsIdentityPsk = true, Position = i, Value = node.IdentityPSKs[i] });
                        db.Nodes.Add(record);
                    }

                    if (group.OutlineAccessKeys is { } keys)
                        for (int i = 0; i < keys.Count; i++)
                        {
                            var key = keys[i];
                            db.OutlineKeys.Add(new OutlineKeyRecord
                            {
                                GroupId = groupId,
                                Position = i,
                                Id = key.Id,
                                Name = key.Name,
                                Password = key.Password,
                                Port = key.Port,
                                Method = key.Method,
                                DataLimit = key.DataLimit?.Bytes,
                                AccessUrl = key.AccessUrl,
                            });
                        }
                    if (group.OutlineDataUsage is { } usage)
                        foreach (var (keyId, bytes) in usage.BytesTransferredByUserId)
                        {
                            if (bytes < 0L)
                                throw new InvalidDataException($"Group \"{groupName}\" OutlineDataUsage key {keyId} has a negative byte count.");
                            db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = groupId, KeyId = keyId, Bytes = bytes });
                        }

                    if (group.SSMv1Server is { } ssm)
                    {
                        AddStats(db, groupId, ssm.CurrentStats, userIdsByName);
                        foreach (var stats in ssm.HistoricalStats)
                            AddStats(db, groupId, stats, userIdsByName);
                    }
                }

                var settingsRecord = await db.Settings.SingleAsync(x => x.Id == 1, token);
                db.Entry(settingsRecord).CurrentValues.SetValues(settings.ToRecord());
                if (telegramAssociations is not null)
                {
                    var userIds = users.Users.Values.Select(x => x.Id).ToHashSet();
                    foreach (var (telegramId, userId) in telegramAssociations)
                        if (userIds.Contains(userId))
                            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = telegramId, UserId = userId });
                }
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }, cancellationToken);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or SqliteException or DbUpdateException)
        {
            Console.Error.WriteLine($"Failed to create SQLite database: {ex.Message}");
            if (ex.InnerException is not null)
                Console.Error.WriteLine($"Cause: {ex.InnerException.Message}");
            return 1;
        }
    }

    private static GroupRecord ToGroupRecord(int id, string name, LegacyGroupDocument group)
    {
        var info = group.OutlineServerInfo;
        var ssm = group.SSMv1Server;
        return new()
        {
            Id = id,
            Name = name,
            OwnerUserId = group.OwnerId,
            IsPublic = group.IsPublic,
            DataLimitInBytes = ToInt64(group.DataLimitInBytes, $"Groups[\"{name}\"].DataLimitInBytes"),
            PerUserDataLimitInBytes = ToInt64(group.PerUserDataLimitInBytes, $"Groups[\"{name}\"].PerUserDataLimitInBytes"),
            OutlineApiUrl = group.OutlineApiKey?.ApiUrl.OriginalString,
            OutlineCertSha256 = group.OutlineApiKey?.CertSha256,
            HasOutlineServerInfo = info is not null,
            OutlineName = info?.Name,
            OutlineServerId = info is not null && Guid.TryParse(info.ServerId, out var serverId) && serverId != Guid.Empty ? serverId : null,
            OutlineMetricsEnabled = info?.MetricsEnabled ?? false,
            OutlineCreatedTimestamp = info?.CreatedTimestampMs,
            OutlineVersion = info?.Version,
            OutlineAccessKeyDataLimit = info?.AccessKeyDataLimit?.Bytes,
            OutlinePortForNewAccessKeys = info?.PortForNewAccessKeys ?? 0,
            OutlineHostnameForAccessKeys = info?.HostnameForAccessKeys,
            HasOutlineAccessKeys = group.OutlineAccessKeys is not null,
            HasOutlineDataUsage = group.OutlineDataUsage is not null,
            SsmBaseUri = ssm?.BaseUri?.OriginalString,
            // Every SSMv1 server configured in the legacy JSON storage predates the owner endpoint policy.
            SsmEndpointExempt = ssm is not null,
            SsmServerMethod = ssm is null
                ? null
                : string.IsNullOrWhiteSpace(ssm.ServerMethod)
                    ? ShadowsocksMethods.DefaultSsmv1ServerMethod
                    : ssm.ServerMethod,
            SsmServerName = ssm?.ServerInfo?.Server,
            SsmApiVersion = ssm?.ServerInfo?.ApiVersion,
        };
    }

    private static void AddStats(
        StorageContext db,
        int groupId,
        LegacySsmStats stats,
        Dictionary<string, int> userIdsByName)
    {
        var sample = new SsmTrafficSampleRecord
        {
            GroupId = groupId,
            CollectedAt = new DateTimeOffset(stats.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            DownlinkPackets = ToInt64(stats.GroupStats.DownlinkPackets, "GroupStats.DownlinkPackets"),
            DownlinkBytes = ToInt64(stats.GroupStats.DownlinkBytes, "GroupStats.DownlinkBytes"),
            UplinkPackets = ToInt64(stats.GroupStats.UplinkPackets, "GroupStats.UplinkPackets"),
            UplinkBytes = ToInt64(stats.GroupStats.UplinkBytes, "GroupStats.UplinkBytes"),
            TcpSessions = ToInt64(stats.GroupStats.TcpSessions, "GroupStats.TcpSessions"),
            UdpSessions = ToInt64(stats.GroupStats.UdpSessions, "GroupStats.UdpSessions"),
        };
        foreach (var (userName, userStats) in stats.UserStats)
        {
            int? userId = userIdsByName.TryGetValue(userName, out int id) ? id : null;
            sample.Users.Add(new SsmUserTrafficSampleRecord
            {
                UserId = userId,
                UserName = userId is null ? userName : null,
                DownlinkPackets = ToInt64(userStats.DownlinkPackets, $"UserStats[\"{userName}\"].DownlinkPackets"),
                DownlinkBytes = ToInt64(userStats.DownlinkBytes, $"UserStats[\"{userName}\"].DownlinkBytes"),
                UplinkPackets = ToInt64(userStats.UplinkPackets, $"UserStats[\"{userName}\"].UplinkPackets"),
                UplinkBytes = ToInt64(userStats.UplinkBytes, $"UserStats[\"{userName}\"].UplinkBytes"),
                TcpSessions = ToInt64(userStats.TcpSessions, $"UserStats[\"{userName}\"].TcpSessions"),
                UdpSessions = ToInt64(userStats.UdpSessions, $"UserStats[\"{userName}\"].UdpSessions"),
            });
        }
        db.SsmTrafficSamples.Add(sample);
    }

    private static long ToInt64(ulong value, string fieldName) =>
        value <= long.MaxValue
            ? (long)value
            : throw new InvalidDataException($"{fieldName} exceeds the maximum supported 64-bit signed integer value.");
}
