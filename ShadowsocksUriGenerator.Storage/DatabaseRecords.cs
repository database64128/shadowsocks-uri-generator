namespace ShadowsocksUriGenerator.Storage;

public sealed class RevisionRecord
{
    public int Id { get; set; }
    public int SchemaVersion { get; set; }
    public long Revision { get; set; }
    public int NextUserId { get; set; } = 1;
}

public sealed class UserRecord
{
    public string Name { get; set; } = "";
    public int Id { get; set; }
    public string DeliverySecret { get; set; } = "";
    public ulong DataLimitInBytes { get; set; }
    public ulong PerGroupDataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
}

public sealed class MembershipRecord
{
    public string UserName { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Method { get; set; } = "";
    public string Password { get; set; } = "";
    public ulong DataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
    public ulong BytesRemaining { get; set; }
}

public sealed class GroupRecord
{
    public string Name { get; set; } = "";
    public int? OwnerUserId { get; set; }
    public ulong DataLimitInBytes { get; set; }
    public ulong PerUserDataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
    public string? OutlineApiUrl { get; set; }
    public string? OutlineCertSha256 { get; set; }
    public bool HasOutlineServerInfo { get; set; }
    public string? OutlineName { get; set; }
    public string? OutlineServerId { get; set; }
    public bool OutlineMetricsEnabled { get; set; }
    public DateTimeOffset OutlineCreatedTimestamp { get; set; }
    public string? OutlineVersion { get; set; }
    public ulong? OutlineAccessKeyDataLimit { get; set; }
    public int OutlinePortForNewAccessKeys { get; set; }
    public string? OutlineHostnameForAccessKeys { get; set; }
    public bool HasOutlineAccessKeys { get; set; }
    public bool HasOutlineDataUsage { get; set; }
    public string? SsmBaseUri { get; set; }
    public string? SsmServerMethod { get; set; }
    public string? SsmServerName { get; set; }
    public string? SsmApiVersion { get; set; }
}

public sealed class NodeRecord
{
    public string GroupName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string? Plugin { get; set; }
    public string? PluginVersion { get; set; }
    public string? PluginOpts { get; set; }
    public string? PluginArguments { get; set; }
    public bool Deactivated { get; set; }
    public int? OwnerUserId { get; set; }
}

public sealed class NodeValueRecord
{
    public string GroupName { get; set; } = "";
    public string NodeName { get; set; } = "";
    public bool IsIdentityPsk { get; set; }
    public int Position { get; set; }
    public string Value { get; set; } = "";
}

public sealed class OutlineKeyRecord
{
    public string GroupName { get; set; } = "";
    public int Position { get; set; }
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Password { get; set; } = "";
    public int Port { get; set; }
    public string Method { get; set; } = "";
    public ulong? DataLimit { get; set; }
    public string AccessUrl { get; set; } = "";
}

public sealed class OutlineUsageRecord
{
    public string GroupName { get; set; } = "";
    public int KeyId { get; set; }
    public ulong Bytes { get; set; }
}

public sealed class SsmStatsRecord
{
    public string GroupName { get; set; } = "";
    public int Position { get; set; }
    public DateOnly Date { get; set; }
    public ulong DownlinkPackets { get; set; }
    public ulong DownlinkBytes { get; set; }
    public ulong UplinkPackets { get; set; }
    public ulong UplinkBytes { get; set; }
    public ulong TcpSessions { get; set; }
    public ulong UdpSessions { get; set; }
}

public sealed class SsmUserStatsRecord
{
    public string GroupName { get; set; } = "";
    public int Position { get; set; }
    public string UserName { get; set; } = "";
    public ulong DownlinkPackets { get; set; }
    public ulong DownlinkBytes { get; set; }
    public ulong UplinkPackets { get; set; }
    public ulong UplinkBytes { get; set; }
    public ulong TcpSessions { get; set; }
    public ulong UdpSessions { get; set; }
}

public sealed class SettingsRecord
{
    public int Id { get; set; }
    public SortBy UserDataUsageDefaultSortBy { get; set; }
    public SortBy GroupDataUsageDefaultSortBy { get; set; }
    public bool OnlineConfigSortByName { get; set; }
    public bool OnlineConfigDeliverByGroup { get; set; }
    public bool OnlineConfigCleanOnUserRemoval { get; set; }
    public string OnlineConfigOutputDirectory { get; set; } = "";
    public string OnlineConfigDeliveryRootUri { get; set; } = "";
    public bool OutlineServerApplyDefaultUserOnAssociation { get; set; }
    public bool OutlineServerApplyDataLimitOnAssociation { get; set; }
    public string OutlineServerGlobalDefaultUser { get; set; } = "";
    public int ApiRequestConcurrency { get; set; }
    public string ApiServerBaseUrl { get; set; } = "";
    public string ApiServerSecretPath { get; set; } = "";
    public int ServiceRunIntervalSecs { get; set; }
    public bool ServicePullFromServers { get; set; }
    public bool ServiceDeployToServers { get; set; }
    public bool ServiceGenerateOnlineConfig { get; set; }
    public bool ServiceRegenerateOnlineConfig { get; set; }
}

public sealed class BotSettingsRecord
{
    public int Id { get; set; }
    public string BotToken { get; set; } = "";
    public string ServiceName { get; set; } = "";
    public bool UsersCanSeeAllUsers { get; set; }
    public bool UsersCanSeeAllGroups { get; set; }
    public bool UsersCanSeeGroupDataUsage { get; set; }
    public bool UsersCanSeeGroupDataLimit { get; set; }
    public bool AllowChatAssociation { get; set; }
}

public sealed class BotAssociationRecord
{
    public long TelegramUserId { get; set; }
    public int UserId { get; set; }
}
