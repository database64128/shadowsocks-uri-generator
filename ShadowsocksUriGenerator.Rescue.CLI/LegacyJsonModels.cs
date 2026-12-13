using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Rescue.CLI;

// Flat DTOs mirroring the on-disk JSON documents. They only exist to read legacy
// files during migration and deliberately carry no storage or runtime behavior.

internal sealed class LegacyUsersDocument
{
    public int Version { get; set; }
    public int NextUserId { get; set; } = 1;

    [JsonPropertyName("Users")]
    public Dictionary<string, LegacyUserDocument> Users { get; set; } = [];

    public void Update()
    {
        if (Version is < 0 or > 4)
            throw new InvalidDataException($"Unsupported users version {Version}; supported versions are 0 through 4.");
        if (Version <= 2)
        {
            foreach (var user in Users.Values)
            {
                if (user.Credentials is null)
                    continue;
                foreach (var (group, membership) in user.Credentials)
                    user.Memberships.TryAdd(group, membership ?? new());
                user.Credentials = null;
            }
        }
        foreach (var user in Users.Values)
        {
            if (string.IsNullOrEmpty(user.DeliverySecret))
            {
                byte[] bytes = new byte[32];
                RandomNumberGenerator.Fill(bytes);
                user.DeliverySecret = Base64Url.EncodeToString(bytes);
            }
        }
        EnsureIdentityIds();
    }

    public void EnsureIdentityIds()
    {
        if (NextUserId <= 0)
            throw new InvalidDataException("The next user ID must be positive.");
        var ids = new HashSet<int>();
        foreach (var user in Users.Values)
            if (user.Id < 0 || user.Id > 0 && !ids.Add(user.Id))
                throw new InvalidDataException("User IDs must be positive and unique.");
        foreach (var user in Users.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value))
            if (user.Id == 0)
            {
                while (!ids.Add(NextUserId))
                    NextUserId++;
                user.Id = NextUserId++;
            }
        int maxId = ids.Count == 0 ? 0 : ids.Max();
        if (NextUserId <= maxId)
            NextUserId = maxId + 1;
    }

    public void ValidateDeliverySecrets()
    {
        if (Users.Values.GroupBy(x => x.DeliverySecret, StringComparer.Ordinal).Any(x => x.Count() > 1))
            throw new InvalidDataException("Multiple users have the same legacy delivery secret.");
    }

    public int ResolveUserId(string secret, string reference)
    {
        var matches = Users.Values.Where(x => string.Equals(x.DeliverySecret, secret, StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length switch
        {
            0 => throw new InvalidDataException($"{reference}: no matching user in Users.json."),
            > 1 => throw new InvalidDataException($"{reference}: matches multiple users in Users.json."),
            _ => matches[0].Id,
        };
    }

    public bool TryResolveUserId(string secret, string reference, out int userId)
    {
        var matches = Users.Values.Where(x => string.Equals(x.DeliverySecret, secret, StringComparison.Ordinal)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidDataException($"{reference}: matches multiple users in Users.json.");
        userId = matches.Length == 1 ? matches[0].Id : 0;
        return matches.Length == 1;
    }

    public void ResolveOwnerReferences(LegacyNodesDocument nodes)
    {
        foreach (var (groupName, group) in nodes.Groups)
        {
            if (group.OwnerUuid is { } groupSecret)
            {
                group.OwnerId = ResolveUserId(groupSecret, $"Nodes.json group \"{groupName}\" owner reference");
                group.OwnerUuid = null;
            }
            foreach (var (nodeName, node) in group.Nodes)
                if (node.OwnerUuid is { } nodeSecret)
                {
                    node.OwnerId = ResolveUserId(nodeSecret, $"Nodes.json group \"{groupName}\" node \"{nodeName}\" owner reference");
                    node.OwnerUuid = null;
                }
        }
    }

    public void InferGroupVisibility(LegacyNodesDocument nodes)
    {
        foreach (var (name, group) in nodes.Groups)
            group.IsPublic = Users.Count > 0 && Users.Values.All(x => x.Memberships.ContainsKey(name));
    }
}

internal sealed class LegacyUserDocument
{
    public int Id { get; set; }

    [JsonPropertyName("Uuid")]
    public string DeliverySecret { get; set; } = "";

    public ulong DataLimitInBytes { get; set; }
    public ulong PerGroupDataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
    public Dictionary<string, LegacyMemberDocument> Memberships { get; set; } = [];
    public Dictionary<string, LegacyMemberDocument?>? Credentials { get; set; }
}

internal sealed class LegacyMemberDocument
{
    public string Method { get; set; } = "";
    public string Password { get; set; } = "";
    public ulong DataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
    public ulong BytesRemaining { get; set; }
}

internal sealed class LegacyNodesDocument
{
    public int Version { get; set; }
    public Dictionary<string, LegacyGroupDocument> Groups { get; set; } = [];

    public void Update()
    {
        if (Version is < 0 or > 2)
            throw new InvalidDataException($"Unsupported nodes version {Version}; supported versions are 0 through 2.");
        if (Version <= 1)
        {
            foreach (var node in Groups.Values.SelectMany(x => x.Nodes.Values))
            {
                if (string.IsNullOrEmpty(node.Uuid))
                    node.Uuid = Guid.CreateVersion7().ToString();
                if (string.IsNullOrEmpty(node.Plugin))
                    node.Plugin = null;
                if (string.IsNullOrEmpty(node.PluginOpts))
                    node.PluginOpts = null;
            }
        }
    }
}

internal sealed class LegacyGroupDocument
{
    public OutlineApiKey? OutlineApiKey { get; set; }
    public OutlineServerInfo? OutlineServerInfo { get; set; }
    public List<OutlineAccessKey>? OutlineAccessKeys { get; set; }
    public OutlineDataUsage? OutlineDataUsage { get; set; }
    public ulong DataLimitInBytes { get; set; }
    public ulong PerUserDataLimitInBytes { get; set; }
    public ulong BytesUsed { get; set; }
    public int? OwnerId { get; set; }
    public bool IsPublic { get; set; }
    public string? OwnerUuid { get; set; }
    public LegacySsmServer? SSMv1Server { get; set; }

    [JsonPropertyName("Nodes")]
    public Dictionary<string, LegacyNodeDocument> Nodes { get; set; } = [];
}

internal sealed class LegacyNodeDocument
{
    public string Uuid { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string? Plugin { get; set; }
    public string? PluginVersion { get; set; }
    public string? PluginOpts { get; set; }
    public string? PluginArguments { get; set; }
    public bool Deactivated { get; set; }
    public int? OwnerId { get; set; }
    public string? OwnerUuid { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> IdentityPSKs { get; set; } = [];
}

internal sealed class LegacySsmServer
{
    public Uri BaseUri { get; set; } = null!;
    public string ServerMethod { get; set; } = "";
    public SSMv1ServerInfo? ServerInfo { get; set; }
    public Queue<LegacySsmStats> HistoricalStats { get; set; } = [];
    public LegacySsmStats CurrentStats { get; set; } = new();
}

internal sealed class LegacySsmStats
{
    public DateOnly Date { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public LegacySsmStatsBase GroupStats { get; set; } = new();
    public Dictionary<string, LegacySsmStatsBase> UserStats { get; set; } = [];
}

internal sealed class LegacySsmStatsBase
{
    public ulong DownlinkPackets { get; set; }
    public ulong DownlinkBytes { get; set; }
    public ulong UplinkPackets { get; set; }
    public ulong UplinkBytes { get; set; }
    public ulong TcpSessions { get; set; }
    public ulong UdpSessions { get; set; }
}

internal sealed class LegacyBotConfigDocument
{
    public const int DefaultVersion = 1;

    public int Version { get; set; } = DefaultVersion;
    public Dictionary<long, string> ChatAssociations { get; set; } = [];

    public void Update()
    {
        if (Version < 0 || Version > DefaultVersion)
            throw new InvalidDataException($"Unsupported TelegramBotConfig.json version {Version}.");
    }
}
