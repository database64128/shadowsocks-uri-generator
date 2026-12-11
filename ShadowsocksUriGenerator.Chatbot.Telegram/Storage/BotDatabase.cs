using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Storage;

/// <summary>A user row needed by bot commands.</summary>
public sealed record BotUser(
    int Id,
    string Name,
    string DeliverySecret,
    ulong DataLimitInBytes,
    ulong PerGroupDataLimitInBytes);

/// <summary>A group visible to a bot user.</summary>
public sealed record BotGroup(string Name, bool IsPublic, string? OwnerName);

/// <summary>A node with its values ready for formatting.</summary>
public sealed record BotNode(string Group, string Name, string? OwnerName, OwnedNodeDetails Details);

/// <summary>A user name in a group.</summary>
public sealed record BotGroupMemberUsage(string UserName);

/// <summary>A custom data limit attached to a group key or member.</summary>
public sealed record BotCustomLimit(string Name, ulong DataLimitInBytes);

/// <summary>A group limit view.</summary>
public sealed record BotGroupLimits(
    string Group,
    ulong DataLimitInBytes,
    ulong PerUserDataLimitInBytes,
    IReadOnlyList<BotCustomLimit> CustomLimits);

/// <summary>A credential belonging to a user.</summary>
public sealed record BotCredential(string Group, string Method, string Password);

/// <summary>API settings needed when printing online config links.</summary>
public sealed record BotApiSettings(string ApiServerBaseUrl, string ApiServerSecretPath);

/// <summary>
/// Queries exactly the rows a bot command needs. This deliberately replaces the old
/// full-database loading path, which made every command read every table.
/// </summary>
public sealed class BotDatabase(DbContextOptions<StorageContext> options)
{
    public async Task<BotConfig> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var record = await db.BotSettings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == 1, cancellationToken);
        return BotConfig.FromRecord(record);
    }

    public async Task SetConfigAsync(Action<BotSettingsRecord> update, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var record = await db.BotSettings.SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (record is null)
        {
            record = new BotSettingsRecord { Id = 1 };
            db.BotSettings.Add(record);
        }
        update(record);
        await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<BotApiSettings?> GetApiSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var record = await db.Settings.AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => new { x.ApiServerBaseUrl, x.ApiServerSecretPath })
            .FirstOrDefaultAsync(cancellationToken);
        return record is null ? null : new(record.ApiServerBaseUrl, record.ApiServerSecretPath);
    }

    public async Task<BotUser?> ResolveTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.BotAssociations.AsNoTracking()
            .Where(x => x.TelegramUserId == telegramUserId)
            .Join(db.Users.AsNoTracking(), a => a.UserId, u => u.Id, (_, u) => new BotUser(
                u.Id, u.Name, u.DeliverySecret, u.DataLimitInBytes, u.PerGroupDataLimitInBytes))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<BotUser?> GetUserAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => new BotUser(x.Id, x.Name, x.DeliverySecret, x.DataLimitInBytes, x.PerGroupDataLimitInBytes))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<BotUser[]> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new BotUser(x.Id, x.Name, x.DeliverySecret, x.DataLimitInBytes, x.PerGroupDataLimitInBytes))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<string[]> ListUserNamesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => x.Name)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotGroup[]> ListVisibleGroupsAsync(BotUser user, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Groups.AsNoTracking();
        if (!allGroups)
        {
            query = query.Where(group => group.IsPublic
                || group.OwnerUserId == user.Id
                || db.Memberships.Any(m => m.GroupId == group.Id && m.UserName == user.Name));
        }

        var rows = await query
            .OrderBy(x => x.Name)
            .Select(x => new { x.Name, x.IsPublic, x.OwnerUserId })
            .ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, rows.Select(x => x.OwnerUserId), cancellationToken);
        return [.. rows.Select(x => new BotGroup(
            x.Name,
            x.IsPublic,
            x.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out var ownerName) ? ownerName : null))];
    }

    public async Task<BotNode[]> ListVisibleNodesAsync(
        BotUser user,
        string? group,
        bool allGroups,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var visibleGroups = await ListVisibleGroupsAsync(user, allGroups, cancellationToken);
        var groupNames = visibleGroups
            .Where(x => group is null || string.Equals(x.Name, group, StringComparison.Ordinal))
            .Select(x => x.Name)
            .ToArray();
        if (groupNames.Length == 0)
            return [];

        var groupIds = await db.Groups.AsNoTracking()
            .Where(x => groupNames.Contains(x.Name))
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);
        if (groupIds.Length == 0)
            return [];

        var nodeRows = await (from node in db.Nodes.AsNoTracking()
                              join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                              where groupIds.Contains(node.GroupId)
                              orderby g.Name, node.Name
                              select new { Node = node, GroupName = g.Name })
            .ToArrayAsync(cancellationToken);
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .OrderBy(x => x.Position)
            .Select(x => new { x.GroupId, x.NodeName, x.IsIdentityPsk, x.Value })
            .ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, nodeRows.Select(x => x.Node.OwnerUserId), cancellationToken);
        var valueMap = values
            .GroupBy(x => (x.GroupId, x.NodeName))
            .ToDictionary(x => x.Key, x => x.ToArray());

        return [.. nodeRows.Select(row =>
        {
            var node = row.Node;
            valueMap.TryGetValue((node.GroupId, node.Name), out var nodeValues);
            var tags = nodeValues?.Where(x => !x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            var identityPsks = nodeValues?.Where(x => x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            var ownerName = node.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out var name) ? name : null;
            return new BotNode(row.GroupName, node.Name, ownerName, new OwnedNodeDetails(
                node.Host,
                node.Port,
                node.Plugin,
                node.PluginVersion,
                node.PluginOpts,
                node.PluginArguments,
                node.Deactivated,
                tags,
                identityPsks,
                node.Uuid,
                node.OwnerUserId));
        })];
    }

    public async Task<BotGroup?> GetGroupAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var record = await db.Groups.AsNoTracking()
            .Where(x => x.Name == groupName)
            .Select(x => new { x.Name, x.IsPublic, x.OwnerUserId })
            .SingleOrDefaultAsync(cancellationToken);
        if (record is null)
            return null;
        var ownerName = record.OwnerUserId is int ownerId
            ? await db.Users.AsNoTracking().Where(x => x.Id == ownerId).Select(x => x.Name).FirstOrDefaultAsync(cancellationToken)
            : null;
        return new(record.Name, record.IsPublic, ownerName);
    }

    public async Task<BotGroupMemberUsage[]> ListGroupMembersAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return [];
        return await db.Memberships.AsNoTracking()
            .Where(x => x.GroupId == groupId)
            .OrderBy(x => x.UserName)
            .Select(x => new BotGroupMemberUsage(x.UserName))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotCredential[]> ListCredentialsAsync(string userName, string? group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking().Where(x => x.UserName == userName);
        if (!string.IsNullOrEmpty(group))
        {
            int? groupId = await GroupIds.ResolveAsync(db, group, cancellationToken);
            if (groupId is null)
                return [];
            query = query.Where(x => x.GroupId == groupId);
        }
        return await (from membership in query
                      join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                      orderby g.Name
                      select new BotCredential(g.Name, membership.Method, membership.Password))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotCustomLimit[]> GetUserCustomLimitsAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from membership in db.Memberships.AsNoTracking()
                      join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                      where membership.UserName == userName && membership.DataLimitInBytes > 0
                      orderby g.Name
                      select new BotCustomLimit(g.Name, membership.DataLimitInBytes))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<bool> CanSeeGroupAsync(BotUser user, string groupName, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking().AnyAsync(group =>
            group.Name == groupName
            && (allGroups
                || group.IsPublic
                || group.OwnerUserId == user.Id
                || db.Memberships.Any(m => m.GroupId == group.Id && m.UserName == user.Name)),
            cancellationToken);
    }

    public async Task<BotGroupLimits?> GetGroupLimitsAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking()
            .Where(x => x.Name == groupName)
            .Select(x => new { x.Id, x.Name, x.DataLimitInBytes, x.PerUserDataLimitInBytes })
            .SingleOrDefaultAsync(cancellationToken);
        if (group is null)
            return null;

        var customLimits = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupId == group.Id && x.DataLimit != null)
            .OrderBy(x => x.Position)
            .Select(x => new BotCustomLimit(x.Name, x.DataLimit!.Value))
            .ToArrayAsync(cancellationToken);
        return new(group.Name, group.DataLimitInBytes, group.PerUserDataLimitInBytes, customLimits);
    }

    private static async Task<Dictionary<int, string>> GetUserNamesAsync(
        StorageContext db,
        IEnumerable<int?> userIds,
        CancellationToken cancellationToken)
    {
        var ids = userIds.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToArray();
        return ids.Length == 0
            ? []
            : await db.Users.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
    }
}
