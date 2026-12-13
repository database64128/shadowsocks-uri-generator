using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class NewDatabaseWriter
{
    public static async Task<int> WriteAsync(
        string databasePath,
        LegacyUsersDocument users,
        LegacyNodesDocument nodes,
        LegacySettingsDocument settings,
        BotData? bot,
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
                revision.NextUserId = users.NextUserId;

                foreach (var (name, user) in users.Users)
                    db.Users.Add(new UserRecord
                    {
                        Name = name,
                        Id = user.Id,
                        DeliverySecret = user.DeliverySecret,
                        DataLimitInBytes = user.DataLimitInBytes,
                        PerGroupDataLimitInBytes = user.PerGroupDataLimitInBytes,
                    });
                var groupIdsByName = new Dictionary<string, int>(nodes.Groups.Count, StringComparer.Ordinal);
                int nextGroupId = 1;
                foreach (var (name, group) in nodes.Groups)
                {
                    int groupId = nextGroupId++;
                    groupIdsByName.Add(name, groupId);
                    db.Groups.Add(ToGroupRecord(groupId, name, group));
                }
                revision.NextGroupId = nextGroupId;
                await db.SaveChangesAsync(token);

                foreach (var (name, user) in users.Users)
                    foreach (var (groupName, membership) in user.Memberships)
                        if (groupIdsByName.TryGetValue(groupName, out int groupId))
                            db.Memberships.Add(new MembershipRecord
                            {
                                UserName = name,
                                GroupId = groupId,
                                Method = membership.Method,
                                Password = membership.Password,
                                DataLimitInBytes = membership.DataLimitInBytes,
                            });

                var userIdsByName = users.Users.ToDictionary(x => x.Key, x => x.Value.Id, StringComparer.Ordinal);
                foreach (var (groupName, group) in nodes.Groups)
                {
                    int groupId = groupIdsByName[groupName];
                    foreach (var (nodeName, node) in group.Nodes)
                    {
                        db.Nodes.Add(new NodeRecord
                        {
                            GroupId = groupId,
                            Name = nodeName,
                            Uuid = Guid.TryParse(node.Uuid, out var nodeId) && nodeId != Guid.Empty ? nodeId : Guid.CreateVersion7(),
                            Host = node.Host,
                            Port = node.Port,
                            Plugin = node.Plugin,
                            PluginVersion = node.PluginVersion,
                            PluginOpts = node.PluginOpts,
                            PluginArguments = node.PluginArguments,
                            Deactivated = node.Deactivated,
                            OwnerUserId = node.OwnerId,
                        });
                        for (int i = 0; i < node.Tags.Count; i++)
                            db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = nodeName, Position = i, Value = node.Tags[i] });
                        for (int i = 0; i < node.IdentityPSKs.Count; i++)
                            db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = nodeName, IsIdentityPsk = true, Position = i, Value = node.IdentityPSKs[i] });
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
                            db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = groupId, KeyId = keyId, Bytes = bytes });

                    if (group.SSMv1Server is { } ssm)
                    {
                        AddStats(db, groupId, ssm.CurrentStats, userIdsByName);
                        foreach (var stats in ssm.HistoricalStats)
                            AddStats(db, groupId, stats, userIdsByName);
                    }
                }

                var settingsRecord = await db.Settings.SingleAsync(x => x.Id == 1, token);
                db.Entry(settingsRecord).CurrentValues.SetValues(settings.ToRecord());
                if (bot is not null)
                {
                    db.BotSettings.Add(new BotSettingsRecord
                    {
                        Id = 1,
                        BotToken = bot.BotToken,
                        ServiceName = bot.ServiceName,
                        UsersCanSeeAllUsers = bot.UsersCanSeeAllUsers,
                        UsersCanSeeAllGroups = bot.UsersCanSeeAllGroups,
                        UsersCanSeeGroupDataUsage = bot.UsersCanSeeGroupDataUsage,
                        UsersCanSeeGroupDataLimit = bot.UsersCanSeeGroupDataLimit,
                        AllowChatAssociation = bot.AllowChatAssociation,
                    });
                    var userIds = users.Users.Values.Select(x => x.Id).ToHashSet();
                    foreach (var (telegramId, userId) in bot.ChatAssociations)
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
            DataLimitInBytes = group.DataLimitInBytes,
            PerUserDataLimitInBytes = group.PerUserDataLimitInBytes,
            OutlineApiUrl = group.OutlineApiKey?.ApiUrl.ToString(),
            OutlineCertSha256 = group.OutlineApiKey?.CertSha256,
            HasOutlineServerInfo = info is not null,
            OutlineName = info?.Name,
            OutlineServerId = info?.ServerId,
            OutlineMetricsEnabled = info?.MetricsEnabled ?? false,
            OutlineCreatedTimestamp = info?.CreatedTimestampMs ?? default,
            OutlineVersion = info?.Version,
            OutlineAccessKeyDataLimit = info?.AccessKeyDataLimit?.Bytes,
            OutlinePortForNewAccessKeys = info?.PortForNewAccessKeys ?? 0,
            OutlineHostnameForAccessKeys = info?.HostnameForAccessKeys,
            HasOutlineAccessKeys = group.OutlineAccessKeys is not null,
            HasOutlineDataUsage = group.OutlineDataUsage is not null,
            SsmBaseUri = ssm?.BaseUri.ToString(),
            // Every SSMv1 server configured in the legacy JSON storage predates the owner endpoint policy.
            SsmEndpointExempt = ssm is not null,
            SsmServerMethod = ssm?.ServerMethod,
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
            DownlinkPackets = stats.GroupStats.DownlinkPackets,
            DownlinkBytes = stats.GroupStats.DownlinkBytes,
            UplinkPackets = stats.GroupStats.UplinkPackets,
            UplinkBytes = stats.GroupStats.UplinkBytes,
            TcpSessions = stats.GroupStats.TcpSessions,
            UdpSessions = stats.GroupStats.UdpSessions,
        };
        foreach (var (userName, userStats) in stats.UserStats)
            sample.Users.Add(new SsmUserTrafficSampleRecord
            {
                UserName = userName,
                UserId = userIdsByName.TryGetValue(userName, out int userId) ? userId : null,
                DownlinkPackets = userStats.DownlinkPackets,
                DownlinkBytes = userStats.DownlinkBytes,
                UplinkPackets = userStats.UplinkPackets,
                UplinkBytes = userStats.UplinkBytes,
                TcpSessions = userStats.TcpSessions,
                UdpSessions = userStats.UdpSessions,
            });
        db.SsmTrafficSamples.Add(sample);
    }
}
