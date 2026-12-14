using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes the outcome of an online configuration lookup.</summary>
public enum OnlineConfigLookupStatus
{
    /// <summary>The lookup succeeded.</summary>
    Success,

    /// <summary>No unique user matched the delivery secret.</summary>
    UserNotFound,

    /// <summary>One or more requested group filters do not exist.</summary>
    InvalidGroup,

    /// <summary>One or more requested group owner filters do not exist.</summary>
    InvalidGroupOwner,

    /// <summary>One or more requested node owner filters do not exist.</summary>
    InvalidNodeOwner,
}

/// <summary>Summarizes a user's identity and data usage for online configuration delivery.</summary>
public sealed record OnlineConfigUser(int Id, ulong BytesUsed, ulong BytesRemaining);

/// <summary>Represents the result of resolving online configuration for a delivery request.</summary>
public sealed record OnlineConfigLookupResult(
    OnlineConfigLookupStatus Status,
    string? UserName = null,
    OnlineConfigUser? User = null,
    IReadOnlyList<ShadowsocksServerConfig>? Servers = null);

/// <summary>
/// Resolves online configuration directly from the tables needed by one delivery request.
/// Unlike the legacy session loader, this never materializes unrelated users, groups, or nodes.
/// </summary>
public sealed class OnlineConfigDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Looks up a user and matching Shadowsocks servers by delivery secret and optional filters.</summary>
    public async Task<OnlineConfigLookupResult> LookupAsync(
        string deliverySecret,
        IReadOnlyList<string> groups,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> groupOwners,
        IReadOnlyList<string> nodeOwners,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");

        var users = await db.Users.AsNoTracking()
            .Where(x => x.DeliverySecret == deliverySecret)
            .Take(2)
            .Select(x => new UserRecordView(x.Name, x.Id, x.DataLimitInBytes, x.PerGroupDataLimitInBytes))
            .ToArrayAsync(cancellationToken);
        if (users.Length != 1)
            return new(OnlineConfigLookupStatus.UserNotFound);
        var userRow = users[0];
        ulong bytesUsed = await TrafficDatabase.GetLifetimeUserBytesAsync(db, userRow.Id, userRow.Name, cancellationToken);
        var onlineConfigUser = new OnlineConfigUser(
            userRow.Id,
            bytesUsed,
            userRow.DataLimitInBytes > bytesUsed ? userRow.DataLimitInBytes - bytesUsed : 0UL);

        var requestedGroups = groups.Distinct(StringComparer.Ordinal).ToArray();
        if (requestedGroups.Length > 0)
        {
            int found = await db.Groups.AsNoTracking().CountAsync(x => requestedGroups.Contains(x.Name), cancellationToken);
            if (found != requestedGroups.Length)
                return new(OnlineConfigLookupStatus.InvalidGroup, userRow.Name, onlineConfigUser);
        }

        int[] groupOwnerIds = [];
        if (groupOwners.Count > 0)
        {
            var resolved = await ResolveUserIdsAsync(db, groupOwners, cancellationToken);
            if (resolved is null)
                return new(OnlineConfigLookupStatus.InvalidGroupOwner, userRow.Name, onlineConfigUser);
            groupOwnerIds = resolved;
        }

        int[] nodeOwnerIds = [];
        if (nodeOwners.Count > 0)
        {
            var resolved = await ResolveUserIdsAsync(db, nodeOwners, cancellationToken);
            if (resolved is null)
                return new(OnlineConfigLookupStatus.InvalidNodeOwner, userRow.Name, onlineConfigUser);
            nodeOwnerIds = resolved;
        }

        var membershipsQuery = db.Memberships.AsNoTracking()
            .Where(x => x.UserName == userRow.Name && x.Method != "" && x.Password != "");
        int[] requestedGroupIds = [];
        if (requestedGroups.Length > 0)
        {
            requestedGroupIds = await db.Groups.AsNoTracking()
                .Where(x => requestedGroups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            membershipsQuery = membershipsQuery.Where(x => requestedGroupIds.Contains(x.GroupId));
        }

        var membershipRows = await membershipsQuery
            .Join(db.Groups.AsNoTracking(), m => m.GroupId, g => g.Id, (m, g) => new { Membership = m, Group = g })
            .Where(x => groupOwnerIds.Length == 0 || x.Group.OwnerUserId != null && groupOwnerIds.Contains(x.Group.OwnerUserId.Value))
            .OrderBy(x => x.Group.Name)
            .Select(x => new { x.Membership.GroupId, GroupName = x.Group.Name, x.Membership.Method, x.Membership.Password, x.Group.OwnerUserId })
            .ToArrayAsync(cancellationToken);
        if (membershipRows.Length == 0)
            return new(OnlineConfigLookupStatus.Success, userRow.Name, onlineConfigUser, []);

        int[] groupIds = [.. membershipRows.Select(x => x.GroupId).Distinct()];
        var nodesQuery = db.Nodes.AsNoTracking().Where(x => groupIds.Contains(x.GroupId) && !x.Deactivated);
        if (nodeOwnerIds.Length > 0)
            nodesQuery = nodesQuery.Where(x => x.OwnerUserId != null && nodeOwnerIds.Contains(x.OwnerUserId.Value));

        var nodeRows = await (from node in nodesQuery
                              join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                              orderby g.Name, node.Name
                              select new NodeRow(node.GroupId, g.Name, node.Name, node.Uuid, node.Host, node.Port,
                                  node.Plugin, node.PluginVersion, node.PluginOpts, node.PluginArguments, node.OwnerUserId))
            .ToArrayAsync(cancellationToken);

        var nodeValues = await db.NodeValues.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .OrderBy(x => x.Position)
            .Select(x => new { x.GroupId, x.NodeName, x.IsIdentityPsk, x.Value })
            .ToArrayAsync(cancellationToken);

        var ownerIds = nodeRows.Where(x => x.OwnerUserId.HasValue)
            .Select(x => x.OwnerUserId!.Value)
            .Distinct()
            .ToArray();
        var ownerNames = await db.Users.AsNoTracking()
            .Where(x => x.Id == userRow.Id || ownerIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);

        var valuesByNode = nodeValues
            .GroupBy(x => (x.GroupId, x.NodeName))
            .ToDictionary(x => x.Key, x => x.ToArray());
        var membershipByGroup = membershipRows.ToDictionary(x => x.GroupId);
        var servers = new List<ShadowsocksServerConfig>(nodeRows.Length);
        foreach (var node in nodeRows)
        {
            valuesByNode.TryGetValue((node.GroupId, node.Name), out var values);
            var identityPsks = values?.Where(x => x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            var nodeTags = values?.Where(x => !x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            if (tags.Count > 0 && tags.Any(tag => !nodeTags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
                continue;

            if (!membershipByGroup.TryGetValue(node.GroupId, out var membership))
                continue;
            var ownerName = node.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out var name) ? name : null;
            servers.Add(new ShadowsocksServerConfig
            {
                Id = node.Uuid,
                Name = node.Name,
                Host = node.Host,
                Port = node.Port,
                Method = membership.Method,
                UserPSK = membership.Password,
                IdentityPSKs = identityPsks,
                PluginName = node.Plugin,
                PluginVersion = node.PluginVersion,
                PluginOptions = node.PluginOpts,
                PluginArguments = node.PluginArguments,
                Group = node.GroupName,
                Owner = ownerName,
                Tags = nodeTags,
            });
        }

        await transaction.CommitAsync(cancellationToken);
        return new(OnlineConfigLookupStatus.Success, userRow.Name, onlineConfigUser, servers);
    }

    private static async Task<int[]?> ResolveUserIdsAsync(StorageContext db, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        var distinct = names.Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.Users.AsNoTracking()
            .Where(x => distinct.Contains(x.Name))
            .Select(x => new { x.Name, x.Id })
            .ToArrayAsync(cancellationToken);
        return rows.Length == distinct.Length ? [.. rows.Select(x => x.Id)] : null;
    }

    private sealed record UserRecordView(string Name, int Id, ulong DataLimitInBytes, ulong PerGroupDataLimitInBytes);

    private sealed record NodeRow(
        int GroupId,
        string GroupName,
        string Name,
        Guid Uuid,
        string Host,
        int Port,
        string? Plugin,
        string? PluginVersion,
        string? PluginOpts,
        string? PluginArguments,
        int? OwnerUserId);
}
