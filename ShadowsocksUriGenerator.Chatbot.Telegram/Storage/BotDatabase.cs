using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Storage;

/// <summary>A user row needed by bot commands.</summary>
public sealed record BotUser(
    int Id,
    string Name,
    string DeliverySecret,
    ulong DataLimitInBytes,
    ulong PerGroupDataLimitInBytes,
    ulong BytesUsed)
{
    public ulong BytesRemaining => DataLimitInBytes > BytesUsed ? DataLimitInBytes - BytesUsed : 0UL;
}

/// <summary>A group visible to a bot user.</summary>
public sealed record BotGroup(string Name, bool IsPublic, string? OwnerName);

/// <summary>A node with its values ready for formatting.</summary>
public sealed record BotNode(string Group, string Name, string? OwnerName, OwnedNodeDetails Details);

/// <summary>Per-group data usage for a user.</summary>
public sealed record BotUserUsage(string Group, ulong BytesUsed, ulong BytesRemaining);

/// <summary>Per-user data usage in a group.</summary>
public sealed record BotGroupMemberUsage(string UserName, ulong BytesUsed, ulong BytesRemaining);

/// <summary>Group usage totals and member records.</summary>
public sealed record BotGroupUsage(
    string Group,
    ulong DataLimitInBytes,
    ulong PerUserDataLimitInBytes,
    ulong BytesUsed,
    IReadOnlyList<BotGroupMemberUsage> Members)
{
    public ulong BytesRemaining => DataLimitInBytes > BytesUsed ? DataLimitInBytes - BytesUsed : 0UL;
}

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

public sealed record BotReportGroup(string Group, ulong BytesUsed, ulong DataLimitInBytes)
{
    public ulong BytesRemaining => DataLimitInBytes > BytesUsed ? DataLimitInBytes - BytesUsed : 0UL;
}

public sealed record BotReportUser(string User, ulong BytesUsed, ulong DataLimitInBytes)
{
    public ulong BytesRemaining => DataLimitInBytes > BytesUsed ? DataLimitInBytes - BytesUsed : 0UL;
}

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
                u.Id, u.Name, u.DeliverySecret, u.DataLimitInBytes, u.PerGroupDataLimitInBytes, u.BytesUsed))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<BotUser?> GetUserAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => new BotUser(x.Id, x.Name, x.DeliverySecret, x.DataLimitInBytes, x.PerGroupDataLimitInBytes, x.BytesUsed))
            .SingleOrDefaultAsync(cancellationToken);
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
                || db.Memberships.Any(m => m.GroupName == group.Name && m.UserName == user.Name));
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

        var nodeRows = await db.Nodes.AsNoTracking()
            .Where(x => groupNames.Contains(x.GroupName))
            .OrderBy(x => x.GroupName)
            .ThenBy(x => x.Name)
            .ToArrayAsync(cancellationToken);
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => groupNames.Contains(x.GroupName))
            .OrderBy(x => x.Position)
            .Select(x => new { x.GroupName, x.NodeName, x.IsIdentityPsk, x.Value })
            .ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, nodeRows.Select(x => x.OwnerUserId), cancellationToken);
        var valueMap = values
            .GroupBy(x => (x.GroupName, x.NodeName))
            .ToDictionary(x => x.Key, x => x.ToArray());

        return [.. nodeRows.Select(node =>
        {
            valueMap.TryGetValue((node.GroupName, node.Name), out var nodeValues);
            var tags = nodeValues?.Where(x => !x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            var identityPsks = nodeValues?.Where(x => x.IsIdentityPsk).Select(x => x.Value).ToArray() ?? [];
            var ownerName = node.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out var name) ? name : null;
            return new BotNode(node.GroupName, node.Name, ownerName, new OwnedNodeDetails(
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
        return await db.Memberships.AsNoTracking()
            .Where(x => x.GroupName == groupName)
            .OrderBy(x => x.UserName)
            .Select(x => new BotGroupMemberUsage(x.UserName, x.BytesUsed, x.BytesRemaining))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotUserUsage[]> GetUserUsageAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Memberships.AsNoTracking()
            .Where(x => x.UserName == userName)
            .OrderBy(x => x.GroupName)
            .Select(x => new BotUserUsage(x.GroupName, x.BytesUsed, x.BytesRemaining))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotCredential[]> ListCredentialsAsync(string userName, string? group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking().Where(x => x.UserName == userName);
        if (!string.IsNullOrEmpty(group))
            query = query.Where(x => x.GroupName == group);
        return await query
            .OrderBy(x => x.GroupName)
            .Select(x => new BotCredential(x.GroupName, x.Method, x.Password))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotCustomLimit[]> GetUserCustomLimitsAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Memberships.AsNoTracking()
            .Where(x => x.UserName == userName && x.DataLimitInBytes > 0)
            .OrderBy(x => x.GroupName)
            .Select(x => new BotCustomLimit(x.GroupName, x.DataLimitInBytes))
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
                || db.Memberships.Any(m => m.GroupName == group.Name && m.UserName == user.Name)),
            cancellationToken);
    }

    public async Task<BotGroupUsage?> GetGroupUsageAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking()
            .Where(x => x.Name == groupName)
            .Select(x => new { x.Name, x.DataLimitInBytes, x.PerUserDataLimitInBytes, x.BytesUsed, x.HasOutlineDataUsage })
            .SingleOrDefaultAsync(cancellationToken);
        if (group is null)
            return null;

        var outlineKeys = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupName == groupName)
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        IReadOnlyList<BotGroupMemberUsage> members;
        if (group.HasOutlineDataUsage && outlineKeys.Length > 0)
        {
            var keyIds = outlineKeys
                .Select(x => int.TryParse(x.Id, out int id) ? id : (int?)null)
                .Where(x => x.HasValue)
                .Select(x => x!.Value)
                .ToArray();
            var usage = await db.OutlineUsage.AsNoTracking()
                .Where(x => x.GroupName == groupName && keyIds.Contains(x.KeyId))
                .ToDictionaryAsync(x => x.KeyId, x => x.Bytes, cancellationToken);
            var memberUsage = new List<BotGroupMemberUsage>(outlineKeys.Length);
            foreach (var key in outlineKeys)
            {
                if (!int.TryParse(key.Id, out int keyId) || !usage.TryGetValue(keyId, out ulong bytesUsed))
                    continue;
                ulong limit = key.DataLimit ?? group.PerUserDataLimitInBytes;
                memberUsage.Add(new(key.Name, bytesUsed, limit > bytesUsed ? limit - bytesUsed : 0UL));
            }
            members = memberUsage;
        }
        else
        {
            members = await db.Memberships.AsNoTracking()
                .Where(x => x.GroupName == groupName)
                .OrderBy(x => x.UserName)
                .Select(x => new BotGroupMemberUsage(x.UserName, x.BytesUsed, x.BytesRemaining))
                .ToArrayAsync(cancellationToken);
        }

        return new(group.Name, group.DataLimitInBytes, group.PerUserDataLimitInBytes, group.BytesUsed, members);
    }

    public async Task<BotGroupLimits?> GetGroupLimitsAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking()
            .Where(x => x.Name == groupName)
            .Select(x => new { x.Name, x.DataLimitInBytes, x.PerUserDataLimitInBytes })
            .SingleOrDefaultAsync(cancellationToken);
        if (group is null)
            return null;

        var customLimits = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupName == groupName && x.DataLimit != null)
            .OrderBy(x => x.Position)
            .Select(x => new BotCustomLimit(x.Name, x.DataLimit!.Value))
            .ToArrayAsync(cancellationToken);
        return new(group.Name, group.DataLimitInBytes, group.PerUserDataLimitInBytes, customLimits);
    }

    public async Task<BotReportGroup[]> GetGroupReportAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new BotReportGroup(x.Name, x.BytesUsed, x.DataLimitInBytes))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<BotReportUser[]> GetUserReportAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new BotReportUser(x.Name, x.BytesUsed, x.DataLimitInBytes))
            .ToArrayAsync(cancellationToken);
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
