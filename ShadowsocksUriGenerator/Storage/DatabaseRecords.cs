using System.ComponentModel.DataAnnotations.Schema;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Stores the schema version and the global change revision.</summary>
public sealed class RevisionRecord
{
    /// <summary>Gets or sets the singleton row ID, which is always 1.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the SQLite schema version.</summary>
    public int SchemaVersion { get; set; }

    /// <summary>Gets or sets the monotonic revision incremented by every data-changing operation.</summary>
    public long Revision { get; set; }

    /// <summary>Gets or sets the next numeric user ID to allocate.</summary>
    public int NextUserId { get; set; } = 1;

    /// <summary>Gets or sets the next numeric group ID to allocate.</summary>
    public int NextGroupId { get; set; } = 1;
}

/// <summary>Represents a user and the user's delivery and data-limit settings.</summary>
public sealed class UserRecord
{
    /// <summary>Gets or sets the unique user name used by commands, memberships, and delivery URLs.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the stable numeric identity used by ownership and bot associations.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the secret embedded in this user's delivery URLs.</summary>
    public string DeliverySecret { get; set; } = "";

    /// <summary>Gets or sets the global data limit of the user in bytes.</summary>
    public ulong DataLimitInBytes { get; set; }

    /// <summary>Gets or sets the default per-group data limit of the user in bytes.</summary>
    public ulong PerGroupDataLimitInBytes { get; set; }
}

/// <summary>Stores a user's credential and data limit in one group.</summary>
public sealed class MembershipRecord
{
    /// <summary>Gets or sets the user name. Part of the composite primary key.</summary>
    public string UserName { get; set; } = "";

    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the Shadowsocks encryption method. Empty when no credential is assigned.</summary>
    public string Method { get; set; } = "";

    /// <summary>Gets or sets the Shadowsocks password. Empty when no credential is assigned.</summary>
    public string Password { get; set; } = "";

    /// <summary>
    /// Gets or sets the data limit applied to this membership in bytes.
    /// Zero means no membership-specific limit is applied.
    /// </summary>
    public ulong DataLimitInBytes { get; set; }
}

/// <summary>
/// Represents a group of nodes that share a credential for each user.
/// A group may be public, in which case memberships are materialized for every user.
/// </summary>
public sealed class GroupRecord
{
    /// <summary>Gets or sets the stable numeric identity used by memberships and resources.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the unique group name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the numeric ID of the group owner.</summary>
    public int? OwnerUserId { get; set; }

    /// <summary>
    /// Gets or sets whether every user is a member of this group.
    /// Public memberships are materialized so credential and visibility checks stay uniform.
    /// </summary>
    public bool IsPublic { get; set; }

    /// <summary>Gets or sets the global data limit of the group in bytes.</summary>
    public ulong DataLimitInBytes { get; set; }

    /// <summary>Gets or sets the default per-user data limit of the group in bytes.</summary>
    public ulong PerUserDataLimitInBytes { get; set; }

    /// <summary>Gets or sets the Outline Access Keys Management API URL.</summary>
    public string? OutlineApiUrl { get; set; }

    /// <summary>Gets or sets the pinned Outline server certificate SHA-256 fingerprint.</summary>
    public string? OutlineCertSha256 { get; set; }

    /// <summary>Gets or sets whether cached Outline server information is available.</summary>
    public bool HasOutlineServerInfo { get; set; }

    /// <summary>Gets or sets the cached Outline server name.</summary>
    public string? OutlineName { get; set; }

    /// <summary>Gets or sets the cached Outline server ID.</summary>
    public Guid? OutlineServerId { get; set; }

    /// <summary>Gets or sets whether Outline metrics collection is enabled.</summary>
    public bool OutlineMetricsEnabled { get; set; }

    /// <summary>Gets or sets when the Outline server was created.</summary>
    public DateTimeOffset OutlineCreatedTimestamp { get; set; }

    /// <summary>Gets or sets the cached Outline server version.</summary>
    public string? OutlineVersion { get; set; }

    /// <summary>Gets or sets the server-wide per-access-key data limit reported by Outline, in bytes.</summary>
    public ulong? OutlineAccessKeyDataLimit { get; set; }

    /// <summary>Gets or sets the port used for new Outline access keys.</summary>
    public int OutlinePortForNewAccessKeys { get; set; }

    /// <summary>Gets or sets the hostname used for Outline access keys.</summary>
    public string? OutlineHostnameForAccessKeys { get; set; }

    /// <summary>Gets or sets whether Outline access keys have been pulled.</summary>
    public bool HasOutlineAccessKeys { get; set; }

    /// <summary>Gets or sets whether Outline data usage has been pulled.</summary>
    public bool HasOutlineDataUsage { get; set; }

    /// <summary>Gets or sets the Shadowsocks Server Management API v1 (SSMv1) base URI.</summary>
    public string? SsmBaseUri { get; set; }

    /// <summary>
    /// Gets or sets whether <see cref="SsmBaseUri"/> is exempt from the owner endpoint policy.
    /// Base URIs set by the administrator through the CLI, and those configured before the policy existed,
    /// may use plain HTTP, loopback, or private networks. Base URIs set through the owner API or the
    /// Telegram bot are not exempt and must be public HTTPS endpoints.
    /// </summary>
    public bool SsmEndpointExempt { get; set; }

    /// <summary>Gets or sets the encryption method used for SSMv1-managed credentials.</summary>
    public string? SsmServerMethod { get; set; }

    /// <summary>Gets or sets the cached SSMv1 server name.</summary>
    public string? SsmServerName { get; set; }

    /// <summary>Gets or sets the cached SSMv1 API version.</summary>
    public string? SsmApiVersion { get; set; }
}

/// <summary>Stores a node's address, plugin settings, and ownership.</summary>
public sealed class NodeRecord
{
    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the node name. Part of the composite primary key.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the node UUID exposed in generated server configurations.</summary>
    public Guid Uuid { get; set; }

    /// <summary>Gets or sets the node hostname or IP address.</summary>
    public string Host { get; set; } = "";

    /// <summary>Gets or sets the node port.</summary>
    public int Port { get; set; }

    /// <summary>Gets or sets the optional SIP003 plugin binary name.</summary>
    public string? Plugin { get; set; }

    /// <summary>Gets or sets the optional required plugin version.</summary>
    public string? PluginVersion { get; set; }

    /// <summary>Gets or sets the optional plugin options.</summary>
    public string? PluginOpts { get; set; }

    /// <summary>Gets or sets the optional plugin startup arguments.</summary>
    public string? PluginArguments { get; set; }

    /// <summary>Gets or sets whether the node is excluded from delivery.</summary>
    public bool Deactivated { get; set; }

    /// <summary>Gets or sets the numeric ID of the node owner.</summary>
    public int? OwnerUserId { get; set; }
}

/// <summary>Stores an ordered node tag or identity PSK.</summary>
public sealed class NodeValueRecord
{
    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the node name. Part of the composite primary key.</summary>
    public string NodeName { get; set; } = "";

    /// <summary>Gets or sets whether the value is an identity PSK instead of a tag.</summary>
    public bool IsIdentityPsk { get; set; }

    /// <summary>Gets or sets the zero-based position within the tag or identity PSK list.</summary>
    public int Position { get; set; }

    /// <summary>Gets or sets the tag or identity PSK value.</summary>
    public string Value { get; set; } = "";
}

/// <summary>Stores an Outline access key pulled from a group's Outline server.</summary>
public sealed class OutlineKeyRecord
{
    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the local ordering position within the group.</summary>
    public int Position { get; set; }

    /// <summary>Gets or sets the Outline access key ID.</summary>
    public string Id { get; set; } = "";

    /// <summary>Gets or sets the access key name, which normally matches a user name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the generated Shadowsocks password.</summary>
    public string Password { get; set; } = "";

    /// <summary>Gets or sets the access key port.</summary>
    public int Port { get; set; }

    /// <summary>Gets or sets the Shadowsocks encryption method.</summary>
    public string Method { get; set; } = "";

    /// <summary>Gets or sets the access-key-specific data limit in bytes, if one is set.</summary>
    public ulong? DataLimit { get; set; }

    /// <summary>Gets or sets the access URL reported by Outline.</summary>
    public string AccessUrl { get; set; } = "";
}

/// <summary>Stores Outline data usage for one access key.</summary>
public sealed class OutlineUsageRecord
{
    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the numeric Outline access key ID. Part of the composite primary key.</summary>
    public int KeyId { get; set; }

    /// <summary>Gets or sets the transferred bytes reported by Outline.</summary>
    public ulong Bytes { get; set; }
}

/// <summary>Stores one SSMv1 traffic statistics sample for a group.</summary>
public sealed class SsmTrafficSampleRecord
{
    /// <summary>Gets or sets the sample ID.</summary>
    public long Id { get; set; }

    /// <summary>Gets or sets the numeric group ID.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the sample collection time as Unix milliseconds. Stored as an integer so SQLite can filter it.</summary>
    public long CollectedAtUnixTimeMilliseconds { get; set; }

    /// <summary>Gets or sets when the sample was collected, in UTC.</summary>
    [NotMapped]
    public DateTimeOffset CollectedAt
    {
        get => DateTimeOffset.FromUnixTimeMilliseconds(CollectedAtUnixTimeMilliseconds);
        set => CollectedAtUnixTimeMilliseconds = value.ToUnixTimeMilliseconds();
    }

    /// <summary>Gets or sets the number of downlink packets.</summary>
    public ulong DownlinkPackets { get; set; }

    /// <summary>Gets or sets the number of downlink bytes.</summary>
    public ulong DownlinkBytes { get; set; }

    /// <summary>Gets or sets the number of uplink packets.</summary>
    public ulong UplinkPackets { get; set; }

    /// <summary>Gets or sets the number of uplink bytes.</summary>
    public ulong UplinkBytes { get; set; }

    /// <summary>Gets or sets the number of TCP sessions.</summary>
    public ulong TcpSessions { get; set; }

    /// <summary>Gets or sets the number of UDP sessions.</summary>
    public ulong UdpSessions { get; set; }

    /// <summary>Gets or sets the per-user portions of this sample.</summary>
    public List<SsmUserTrafficSampleRecord> Users { get; set; } = [];
}

/// <summary>Stores one user's portion of an SSMv1 traffic statistics sample.</summary>
public sealed class SsmUserTrafficSampleRecord
{
    /// <summary>Gets or sets the user sample ID.</summary>
    public long Id { get; set; }

    /// <summary>Gets or sets the parent sample ID.</summary>
    public long SampleId { get; set; }

    /// <summary>Gets or sets the parent sample.</summary>
    public SsmTrafficSampleRecord Sample { get; set; } = null!;

    /// <summary>Gets or sets the user name reported by SSMv1 at collection time.</summary>
    public string UserName { get; set; } = "";

    /// <summary>Gets or sets the local user ID, if the reported user was known when the sample was collected.</summary>
    public int? UserId { get; set; }

    /// <summary>Gets or sets the number of downlink packets.</summary>
    public ulong DownlinkPackets { get; set; }

    /// <summary>Gets or sets the number of downlink bytes.</summary>
    public ulong DownlinkBytes { get; set; }

    /// <summary>Gets or sets the number of uplink packets.</summary>
    public ulong UplinkPackets { get; set; }

    /// <summary>Gets or sets the number of uplink bytes.</summary>
    public ulong UplinkBytes { get; set; }

    /// <summary>Gets or sets the number of TCP sessions.</summary>
    public ulong TcpSessions { get; set; }

    /// <summary>Gets or sets the number of UDP sessions.</summary>
    public ulong UdpSessions { get; set; }
}

/// <summary>Stores application-wide settings.</summary>
public sealed class SettingsRecord
{
    /// <summary>Gets or sets the singleton row ID, which is always 1.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the default sort order for user data usage listings.</summary>
    public SortBy UserDataUsageDefaultSortBy { get; set; } = SortBy.DefaultAscending;

    /// <summary>Gets or sets the default sort order for group data usage listings.</summary>
    public SortBy GroupDataUsageDefaultSortBy { get; set; } = SortBy.DataUsedDescending;

    /// <summary>Gets or sets whether to apply the default user when associating an Outline server.</summary>
    public bool OutlineServerApplyDefaultUserOnAssociation { get; set; } = true;

    /// <summary>Gets or sets whether to apply the per-user data limit when associating an Outline server.</summary>
    public bool OutlineServerApplyDataLimitOnAssociation { get; set; } = true;

    /// <summary>Gets or sets the default user name for Outline access key 0.</summary>
    public string OutlineServerGlobalDefaultUser { get; set; } = "";

    /// <summary>Gets or sets the maximum number of concurrent API requests per group sync.</summary>
    public int ApiRequestConcurrency { get; set; } = 32;

    /// <summary>
    /// Gets or sets how many days SSMv1 traffic samples are retained.
    /// Zero or a negative value keeps samples forever.
    /// </summary>
    public int SsmTrafficRetentionDays { get; set; }

    /// <summary>Gets or sets the public base URL of the API server.</summary>
    public string ApiServerBaseUrl { get; set; } = "";

    /// <summary>Gets or sets the secret path prefix hiding API delivery endpoints.</summary>
    public string ApiServerSecretPath { get; set; } = "";

    /// <summary>Gets or sets the scheduled pull-and-deploy interval in seconds.</summary>
    public int ServiceRunIntervalSecs { get; set; } = 900;

    /// <summary>Gets or sets whether the scheduler pulls from group servers.</summary>
    public bool ServicePullFromServers { get; set; } = true;

    /// <summary>Gets or sets whether the scheduler deploys to group servers.</summary>
    public bool ServiceDeployToServers { get; set; }
}

/// <summary>Stores Telegram bot settings.</summary>
public sealed class BotSettingsRecord
{
    /// <summary>Gets or sets the singleton row ID, which is always 1.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the Telegram bot token.</summary>
    public string BotToken { get; set; } = "";

    /// <summary>Gets or sets the service name displayed in the welcome message.</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>Gets or sets whether any user may list all users.</summary>
    public bool UsersCanSeeAllUsers { get; set; }

    /// <summary>Gets or sets whether any user may list all groups.</summary>
    public bool UsersCanSeeAllGroups { get; set; }

    /// <summary>Gets or sets whether users may query group data usage.</summary>
    public bool UsersCanSeeGroupDataUsage { get; set; }

    /// <summary>Gets or sets whether users may query group data limits.</summary>
    public bool UsersCanSeeGroupDataLimit { get; set; }

    /// <summary>Gets or sets whether chats may associate themselves with a user.</summary>
    public bool AllowChatAssociation { get; set; } = true;
}

/// <summary>Associates a Telegram user with a local user.</summary>
public sealed class BotAssociationRecord
{
    /// <summary>Gets or sets the Telegram user ID. This is the primary key.</summary>
    public long TelegramUserId { get; set; }

    /// <summary>Gets or sets the associated local numeric user ID.</summary>
    public int UserId { get; set; }
}
