using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;

namespace ShadowsocksUriGenerator.Storage;

internal static class SnapshotMapper
{
    public static void AddUsers(StorageContext db, Users users)
    {
        foreach (var (name, user) in users.UserDict)
        {
            db.Users.Add(new UserRecord { Name = name, Id = user.Id, DeliverySecret = user.DeliverySecret, DataLimitInBytes = user.DataLimitInBytes, PerGroupDataLimitInBytes = user.PerGroupDataLimitInBytes, BytesUsed = user.BytesUsed });
            foreach (var (group, membership) in user.Memberships)
                db.Memberships.Add(new MembershipRecord { UserName = name, GroupName = group, Method = membership.Method, Password = membership.Password, DataLimitInBytes = membership.DataLimitInBytes, BytesUsed = membership.BytesUsed, BytesRemaining = membership.BytesRemaining });
        }
    }

    public static void AddNodes(StorageContext db, Nodes nodes, Users users)
    {
        foreach (var (name, group) in nodes.Groups)
        {
            var info = group.OutlineServerInfo;
            var ssm = group.SSMv1Server;
            db.Groups.Add(new GroupRecord
            {
                Name = name, OwnerUserId = ResolveOwnerId(users, group.OwnerId, group.OwnerUuid), DataLimitInBytes = group.DataLimitInBytes, PerUserDataLimitInBytes = group.PerUserDataLimitInBytes, BytesUsed = group.BytesUsed,
                OutlineApiUrl = group.OutlineApiKey?.ApiUrl.ToString(), OutlineCertSha256 = group.OutlineApiKey?.CertSha256,
                HasOutlineServerInfo = info is not null, OutlineName = info?.Name, OutlineServerId = info?.ServerId, OutlineMetricsEnabled = info?.MetricsEnabled ?? false,
                OutlineCreatedTimestamp = info?.CreatedTimestampMs ?? default, OutlineVersion = info?.Version, OutlineAccessKeyDataLimit = info?.AccessKeyDataLimit?.Bytes,
                OutlinePortForNewAccessKeys = info?.PortForNewAccessKeys ?? 0, OutlineHostnameForAccessKeys = info?.HostnameForAccessKeys,
                HasOutlineAccessKeys = group.OutlineAccessKeys is not null, HasOutlineDataUsage = group.OutlineDataUsage is not null,
                SsmBaseUri = ssm?.BaseUri.ToString(), SsmServerMethod = ssm?.ServerMethod, SsmServerName = ssm?.ServerInfo?.Server, SsmApiVersion = ssm?.ServerInfo?.ApiVersion,
            });
            foreach (var (nodeName, node) in group.NodeDict)
            {
                db.Nodes.Add(new NodeRecord { GroupName = name, Name = nodeName, Uuid = node.Uuid, Host = node.Host, Port = node.Port, Plugin = node.Plugin, PluginVersion = node.PluginVersion, PluginOpts = node.PluginOpts, PluginArguments = node.PluginArguments, Deactivated = node.Deactivated, OwnerUserId = ResolveOwnerId(users, node.OwnerId, node.OwnerUuid) });
                for (int i = 0; i < node.Tags.Count; i++)
                    db.NodeValues.Add(new NodeValueRecord { GroupName = name, NodeName = nodeName, Position = i, Value = node.Tags[i] });
                for (int i = 0; i < node.IdentityPSKs.Count; i++)
                    db.NodeValues.Add(new NodeValueRecord { GroupName = name, NodeName = nodeName, IsIdentityPsk = true, Position = i, Value = node.IdentityPSKs[i] });
            }
            if (group.OutlineAccessKeys is not null)
                for (int i = 0; i < group.OutlineAccessKeys.Count; i++)
                {
                    var key = group.OutlineAccessKeys[i];
                    db.OutlineKeys.Add(new OutlineKeyRecord { GroupName = name, Position = i, Id = key.Id, Name = key.Name, Password = key.Password, Port = key.Port, Method = key.Method, DataLimit = key.DataLimit?.Bytes, AccessUrl = key.AccessUrl });
                }
            if (group.OutlineDataUsage is not null)
                foreach (var (keyId, bytes) in group.OutlineDataUsage.BytesTransferredByUserId)
                    db.OutlineUsage.Add(new OutlineUsageRecord { GroupName = name, KeyId = keyId, Bytes = bytes });
            if (ssm is not null)
            {
                AddStats(db, name, -1, ssm.CurrentStats);
                int i = 0;
                foreach (var stats in ssm.HistoricalStats)
                    AddStats(db, name, i++, stats);
            }
        }
    }

    private static int? ResolveOwnerId(Users users, int? ownerId, string? legacySecret)
    {
        if (ownerId is not null || legacySecret is null)
            return ownerId;
        var matches = users.UserDict.Values.Where(user => string.Equals(user.DeliverySecret, legacySecret, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidDataException("A legacy owner reference matches multiple users.");
        return matches.Length == 1 ? matches[0].Id : throw new InvalidDataException("Legacy owner reference has no matching user.");
    }

    private static void AddStats(StorageContext db, string name, int position, SSMv1Server.SSMv1StatsWithDate stats)
    {
        var group = stats.GroupStats;
        db.SsmStats.Add(new SsmStatsRecord { GroupName = name, Position = position, Date = stats.Date, DownlinkPackets = group.DownlinkPackets, DownlinkBytes = group.DownlinkBytes, UplinkPackets = group.UplinkPackets, UplinkBytes = group.UplinkBytes, TcpSessions = group.TcpSessions, UdpSessions = group.UdpSessions });
        foreach (var (userName, user) in stats.UserStats)
            db.SsmUserStats.Add(new SsmUserStatsRecord { GroupName = name, Position = position, UserName = userName, DownlinkPackets = user.DownlinkPackets, DownlinkBytes = user.DownlinkBytes, UplinkPackets = user.UplinkPackets, UplinkBytes = user.UplinkBytes, TcpSessions = user.TcpSessions, UdpSessions = user.UdpSessions });
    }

    public static SettingsRecord ToRecord(Settings x) => new()
    {
        Id = 1, UserDataUsageDefaultSortBy = x.UserDataUsageDefaultSortBy, GroupDataUsageDefaultSortBy = x.GroupDataUsageDefaultSortBy,
        OnlineConfigSortByName = x.OnlineConfigSortByName, OnlineConfigDeliverByGroup = x.OnlineConfigDeliverByGroup, OnlineConfigCleanOnUserRemoval = x.OnlineConfigCleanOnUserRemoval,
        OnlineConfigOutputDirectory = x.OnlineConfigOutputDirectory, OnlineConfigDeliveryRootUri = x.OnlineConfigDeliveryRootUri,
        OutlineServerApplyDefaultUserOnAssociation = x.OutlineServerApplyDefaultUserOnAssociation, OutlineServerApplyDataLimitOnAssociation = x.OutlineServerApplyDataLimitOnAssociation,
        OutlineServerGlobalDefaultUser = x.OutlineServerGlobalDefaultUser, ApiRequestConcurrency = x.ApiRequestConcurrency, ApiServerBaseUrl = x.ApiServerBaseUrl,
        ApiServerSecretPath = x.ApiServerSecretPath, ServiceRunIntervalSecs = x.ServiceRunIntervalSecs, ServicePullFromServers = x.ServicePullFromServers,
        ServiceDeployToServers = x.ServiceDeployToServers, ServiceGenerateOnlineConfig = x.ServiceGenerateOnlineConfig, ServiceRegenerateOnlineConfig = x.ServiceRegenerateOnlineConfig,
    };

    public static Settings ToSettings(SettingsRecord x) => new()
    {
        UserDataUsageDefaultSortBy = x.UserDataUsageDefaultSortBy, GroupDataUsageDefaultSortBy = x.GroupDataUsageDefaultSortBy,
        OnlineConfigSortByName = x.OnlineConfigSortByName, OnlineConfigDeliverByGroup = x.OnlineConfigDeliverByGroup, OnlineConfigCleanOnUserRemoval = x.OnlineConfigCleanOnUserRemoval,
        OnlineConfigOutputDirectory = x.OnlineConfigOutputDirectory, OnlineConfigDeliveryRootUri = x.OnlineConfigDeliveryRootUri,
        OutlineServerApplyDefaultUserOnAssociation = x.OutlineServerApplyDefaultUserOnAssociation, OutlineServerApplyDataLimitOnAssociation = x.OutlineServerApplyDataLimitOnAssociation,
        OutlineServerGlobalDefaultUser = x.OutlineServerGlobalDefaultUser, ApiRequestConcurrency = x.ApiRequestConcurrency, ApiServerBaseUrl = x.ApiServerBaseUrl,
        ApiServerSecretPath = x.ApiServerSecretPath, ServiceRunIntervalSecs = x.ServiceRunIntervalSecs, ServicePullFromServers = x.ServicePullFromServers,
        ServiceDeployToServers = x.ServiceDeployToServers, ServiceGenerateOnlineConfig = x.ServiceGenerateOnlineConfig, ServiceRegenerateOnlineConfig = x.ServiceRegenerateOnlineConfig,
    };
}
