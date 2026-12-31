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
}

/// <summary>Represents a user and the user's delivery and data-limit settings.</summary>
public sealed class UserRecord
{
    /// <summary>Gets or sets the numeric primary key used by memberships, ownership, and bot associations.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the unique user name used by commands and administrative operations.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the secret embedded in this user's delivery URLs.</summary>
    public string DeliverySecret { get; set; } = "";

    /// <summary>Gets or sets the global data limit of the user in bytes.</summary>
    public long DataLimitInBytes { get; set; }

    /// <summary>Gets or sets the default per-group data limit of the user in bytes.</summary>
    public long PerGroupDataLimitInBytes { get; set; }
}

/// <summary>Stores a user's credential and data limit in one group.</summary>
public sealed class MembershipRecord
{
    /// <summary>Gets or sets the numeric user ID. Part of the composite primary key.</summary>
    public int UserId { get; set; }

    /// <summary>Gets or sets the numeric group ID. Part of the composite primary key.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the immutable user identifier used on remote Outline and SSMv1 servers.</summary>
    public string RemoteUserName { get; set; } = "";

    /// <summary>Gets or sets the Shadowsocks encryption method. Empty when no credential is assigned.</summary>
    public string Method { get; set; } = "";

    /// <summary>Gets or sets the Shadowsocks password. Empty when no credential is assigned.</summary>
    public string Password { get; set; } = "";

    /// <summary>
    /// Gets or sets the data limit applied to this membership in bytes.
    /// Zero means no membership-specific limit is applied.
    /// </summary>
    public long DataLimitInBytes { get; set; }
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
    public long DataLimitInBytes { get; set; }

    /// <summary>Gets or sets the default per-user data limit of the group in bytes.</summary>
    public long PerUserDataLimitInBytes { get; set; }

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

    /// <summary>Gets or sets when the Outline server was created, in UTC.</summary>
    public DateTimeOffset? OutlineCreatedTimestamp { get; set; }

    /// <summary>Gets or sets the cached Outline server version.</summary>
    public string? OutlineVersion { get; set; }

    /// <summary>Gets or sets the server-wide per-access-key data limit reported by Outline, in bytes.</summary>
    public long? OutlineAccessKeyDataLimit { get; set; }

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
    /// <summary>Gets or sets the numeric primary key, stable across node and group renames.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the numeric group ID.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets the node name, unique within the group.</summary>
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

    /// <summary>Gets the version of the connection settings for this node UUID.</summary>
    public long EndpointVersion { get; private set; }

    /// <summary>Gets or sets whether the node supports TCP Fast Open.</summary>
    public bool TcpFastOpen { get; set; }

    /// <summary>Gets the tags and identity PSKs associated with this node.</summary>
    public List<NodeValueRecord> Values { get; } = [];

    /// <summary>Preserves the first valid occurrence of each legacy node UUID during migration or import.</summary>
    public static Guid AllocateUuid(string? value, ISet<Guid> used)
    {
        if (Guid.TryParse(value, out var uuid) && uuid != Guid.Empty && used.Add(uuid))
            return uuid;

        do
            uuid = Guid.CreateVersion7();
        while (!used.Add(uuid));
        return uuid;
    }

    // Compare the final settings once per edit, including the ordered identity PSK chain.
    internal void UpdateEndpoint(
        string host, int port, string? plugin, string? pluginVersion, string? pluginOpts,
        string? pluginArguments, bool deactivated, bool tcpFastOpen, IReadOnlyList<string>? identityPsks)
    {
        bool replacePsks = identityPsks is not null && !Values.Where(x => x.IsIdentityPsk)
            .OrderBy(x => x.Position).Select(x => x.Value).SequenceEqual(identityPsks);
        if (replacePsks || Host != host || Port != port || Deactivated != deactivated || TcpFastOpen != tcpFastOpen
            || (Plugin ?? "") != (plugin ?? "") || (PluginVersion ?? "") != (pluginVersion ?? "")
            || (PluginOpts ?? "") != (pluginOpts ?? "") || (PluginArguments ?? "") != (pluginArguments ?? ""))
            EndpointVersion = checked(EndpointVersion + 1);

        Host = host;
        Port = port;
        Plugin = plugin;
        PluginVersion = pluginVersion;
        PluginOpts = pluginOpts;
        PluginArguments = pluginArguments;
        Deactivated = deactivated;
        TcpFastOpen = tcpFastOpen;
        if (replacePsks)
        {
            Values.RemoveAll(x => x.IsIdentityPsk);
            for (int i = 0; i < identityPsks!.Count; i++)
                Values.Add(new NodeValueRecord { IsIdentityPsk = true, Position = i, Value = identityPsks[i] });
        }
    }
}

/// <summary>Stores an ordered node tag or identity PSK.</summary>
public sealed class NodeValueRecord
{
    /// <summary>Gets or sets the numeric node ID. Part of the composite primary key.</summary>
    public int NodeId { get; set; }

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
    public long? DataLimit { get; set; }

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
    public long Bytes { get; set; }
}

/// <summary>Stores one SSMv1 traffic statistics sample for a group.</summary>
public sealed class SsmTrafficSampleRecord
{
    /// <summary>Gets or sets the sample ID.</summary>
    public long Id { get; set; }

    /// <summary>Gets or sets the numeric group ID.</summary>
    public int GroupId { get; set; }

    /// <summary>Gets or sets when the sample was collected, in UTC (stored as Unix epoch seconds).</summary>
    public DateTimeOffset CollectedAt { get; set; }

    /// <summary>Gets or sets the number of downlink packets.</summary>
    public long DownlinkPackets { get; set; }

    /// <summary>Gets or sets the number of downlink bytes.</summary>
    public long DownlinkBytes { get; set; }

    /// <summary>Gets or sets the number of uplink packets.</summary>
    public long UplinkPackets { get; set; }

    /// <summary>Gets or sets the number of uplink bytes.</summary>
    public long UplinkBytes { get; set; }

    /// <summary>Gets or sets the number of TCP sessions.</summary>
    public long TcpSessions { get; set; }

    /// <summary>Gets or sets the number of UDP sessions.</summary>
    public long UdpSessions { get; set; }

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

    /// <summary>Gets or sets the local user ID, if the reported user was known when the sample was collected.</summary>
    public int? UserId { get; set; }

    /// <summary>
    /// Gets or sets the user name reported by SSMv1 when the user is unlinked or has been deleted.
    /// Null when <see cref="UserId"/> identifies an existing local user.
    /// </summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the number of downlink packets.</summary>
    public long DownlinkPackets { get; set; }

    /// <summary>Gets or sets the number of downlink bytes.</summary>
    public long DownlinkBytes { get; set; }

    /// <summary>Gets or sets the number of uplink packets.</summary>
    public long UplinkPackets { get; set; }

    /// <summary>Gets or sets the number of uplink bytes.</summary>
    public long UplinkBytes { get; set; }

    /// <summary>Gets or sets the number of TCP sessions.</summary>
    public long TcpSessions { get; set; }

    /// <summary>Gets or sets the number of UDP sessions.</summary>
    public long UdpSessions { get; set; }
}

/// <summary>Stores application-wide settings.</summary>
public sealed class SettingsRecord
{
    /// <summary>Gets or sets the singleton row ID, which is always 1.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the maximum number of concurrent API requests per group sync.</summary>
    public int ApiRequestConcurrency { get; set; } = 32;

    /// <summary>
    /// Gets or sets how many days SSMv1 traffic samples are retained.
    /// Zero or a negative value keeps samples forever.
    /// </summary>
    public int SsmTrafficRetentionDays { get; set; }

    /// <summary>Gets or sets the public base URL of the API server, including any reverse-proxy path prefix.</summary>
    public string ApiServerBaseUrl { get; set; } = "";
}

/// <summary>Associates a Telegram user with a local user.</summary>
public sealed class BotAssociationRecord
{
    /// <summary>Gets or sets the Telegram user ID. This is the primary key.</summary>
    public long TelegramUserId { get; set; }

    /// <summary>Gets or sets the associated local numeric user ID.</summary>
    public int UserId { get; set; }
}
