using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using System.Security.Cryptography;
using System.Buffers.Text;

namespace ShadowsocksUriGenerator.Storage;

public sealed record AdminUser(
    int Id,
    string Name,
    string DeliverySecret,
    ulong DataLimitInBytes,
    ulong PerGroupDataLimitInBytes,
    ulong BytesUsed,
    int MembershipCount);

public sealed record AdminMembership(
    string UserName,
    string GroupName,
    string Method,
    string Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);

public sealed record AdminUserMutation(string Name, bool Changed, string? Error = null);

public sealed record AdminMembershipMutation(string UserName, string GroupName, AdminMutationStatus Status, bool Changed);

public enum AdminMutationStatus
{
    Success,
    NotFound,
    Conflict,
    NotMember,
    NoCredential,
    PublicGroup,
    InvalidInput,
}

public sealed record AdminDataUsage(string Name, ulong BytesUsed, ulong BytesRemaining);

/// <summary>
/// Admin-wide SQLite operations used by the management CLI. Every method owns its
/// DbContext and transaction; no user, group, or node dictionaries are materialized.
/// </summary>
public sealed class AdminDatabase(DbContextOptions<StorageContext> options)
{
    private static string NewDeliverySecret()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    public async Task<IReadOnlyList<string>> ListGroupNamesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking().OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync(cancellationToken);
    }

    public async Task<SettingsRecord> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
    }

    public async Task<IReadOnlyList<(string Name, ulong BytesUsed, ulong BytesRemaining)>> ListUserDataUsageAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Users.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new ValueTuple<string, ulong, ulong>(x.Name, x.BytesUsed, x.DataLimitInBytes > x.BytesUsed ? x.DataLimitInBytes - x.BytesUsed : 0UL))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AdminUser>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from user in db.Users.AsNoTracking()
                      orderby user.Name
                      select new AdminUser(
                          user.Id,
                          user.Name,
                          user.DeliverySecret,
                          user.DataLimitInBytes,
                          user.PerGroupDataLimitInBytes,
                          user.BytesUsed,
                          db.Memberships.Count(m => m.UserName == user.Name)))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<AdminUser?> GetUserAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from user in db.Users.AsNoTracking()
                      where user.Name == name
                      select new AdminUser(
                          user.Id,
                          user.Name,
                          user.DeliverySecret,
                          user.DataLimitInBytes,
                          user.PerGroupDataLimitInBytes,
                          user.BytesUsed,
                          db.Memberships.Count(m => m.UserName == user.Name)))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AdminMembership>> ListMembershipsAsync(string? userName, IReadOnlyCollection<string>? groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking();
        if (userName is not null)
            query = query.Where(x => x.UserName == userName);
        if (groups is { Count: > 0 })
            query = query.Where(x => groups.Contains(x.GroupName));
        return await query
            .OrderBy(x => x.UserName)
            .ThenBy(x => x.GroupName)
            .Select(x => new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, x.BytesUsed, x.BytesRemaining))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AdminUserMutation>> AddUsersAsync(IReadOnlyCollection<string> userNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<AdminUserMutation>(userNames.Count);
        foreach (string name in userNames)
        {
            if (!ResourceNames.IsValidName(name))
            {
                results.Add(new(name, false, "invalid name"));
                continue;
            }
            if (await db.Users.AnyAsync(x => x.Name == name, cancellationToken))
            {
                results.Add(new(name, false, "already exists"));
                continue;
            }
            int id = await AllocateUserIdAsync(db, cancellationToken);
            db.Users.Add(new UserRecord { Name = name, Id = id, DeliverySecret = NewDeliverySecret() });
            results.Add(new(name, true));
        }
        if (results.Any(x => x.Changed))
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    public async Task<AdminUserMutation> RenameUserAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(newName))
            return new(oldName, false, "invalid name");
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AnyAsync(x => x.Name == oldName, cancellationToken))
            return new(oldName, false, "user not found");
        if (await db.Users.AnyAsync(x => x.Name == newName, cancellationToken))
            return new(oldName, false, "name already exists");

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.Users.Where(x => x.Name == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await db.Memberships.Where(x => x.UserName == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserName, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(newName, true);
    }

    public async Task<IReadOnlyList<AdminUserMutation>> RemoveUsersAsync(IReadOnlyCollection<string> userNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<AdminUserMutation>(userNames.Count);
        foreach (string name in userNames)
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (user is null)
            {
                results.Add(new(name, false, "user not found"));
                continue;
            }
            int disownedGroups = await db.Groups.Where(x => x.OwnerUserId == user.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OwnerUserId, (int?)null), cancellationToken);
            int disownedNodes = await db.Nodes.Where(x => x.OwnerUserId == user.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OwnerUserId, (int?)null), cancellationToken);
            await db.Users.Where(x => x.Id == user.Id).ExecuteDeleteAsync(cancellationToken);
            results.Add(new(name, true, disownedGroups + disownedNodes > 0 ? $"{disownedGroups} groups, {disownedNodes} nodes disowned" : null));
        }
        if (results.Any(x => x.Changed))
        {
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    public async Task<AdminMembershipMutation> JoinGroupAsync(string userName, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == userName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        if (!await db.Groups.AsNoTracking().AnyAsync(x => x.Name == groupName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        if (await db.Memberships.AnyAsync(x => x.UserName == userName && x.GroupName == groupName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.Conflict, false);
        db.Memberships.Add(new MembershipRecord { UserName = userName, GroupName = groupName });
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(userName, groupName, AdminMutationStatus.Success, true);
    }

    public async Task<IReadOnlyList<AdminMembershipMutation>> LeaveGroupsAsync(string userName, IReadOnlyCollection<string> groups, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == userName, cancellationToken))
            return [new(userName, "*", AdminMutationStatus.NotFound, false)];

        var query = db.Memberships.Where(x => x.UserName == userName);
        if (!allGroups)
            query = query.Where(x => groups.Contains(x.GroupName));
        var memberships = await query.ToArrayAsync(cancellationToken);
        if (allGroups)
        {
            var publicGroups = await db.Groups.AsNoTracking().Where(x => x.IsPublic).Select(x => x.Name).ToArrayAsync(cancellationToken);
            memberships = [.. memberships.Where(x => !publicGroups.Contains(x.GroupName, StringComparer.Ordinal))];
        }
        else
        {
            var publicGroups = await db.Groups.AsNoTracking()
                .Where(x => x.IsPublic && groups.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken);
            if (publicGroups.Length != 0)
                return [.. groups.Select(g => new AdminMembershipMutation(userName, g, publicGroups.Contains(g) ? AdminMutationStatus.PublicGroup : AdminMutationStatus.Success, false))];
        }
        if (memberships.Length == 0)
            return allGroups ? [] : [new(userName, "*", AdminMutationStatus.NotMember, false)];
        var user = await db.Users.SingleAsync(x => x.Name == userName, cancellationToken);
        user.BytesUsed -= memberships.Aggregate(0UL, (sum, x) => sum + x.BytesUsed);
        db.Memberships.RemoveRange(memberships);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return [.. memberships.Select(x => new AdminMembershipMutation(userName, x.GroupName, AdminMutationStatus.Success, true))];
    }

    public async Task<AdminMembershipMutation> SetCredentialAsync(string userName, string groupName, string method, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(password))
            return new(userName, groupName, AdminMutationStatus.InvalidInput, false);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == userName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        if (!await db.Groups.AsNoTracking().AnyAsync(x => x.Name == groupName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        var membership = await db.Memberships.SingleOrDefaultAsync(x => x.UserName == userName && x.GroupName == groupName, cancellationToken);
        if (membership is null)
        {
            membership = new MembershipRecord { UserName = userName, GroupName = groupName, Method = method, Password = password };
            db.Memberships.Add(membership);
        }
        else if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password))
            return new(userName, groupName, AdminMutationStatus.Conflict, false);
        else
        {
            membership.Method = method;
            membership.Password = password;
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(userName, groupName, AdminMutationStatus.Success, true);
    }

    public async Task<IReadOnlyList<AdminMembershipMutation>> RemoveCredentialsAsync(string userName, IReadOnlyCollection<string> groups, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var query = db.Memberships.Where(x => x.UserName == userName);
        if (!allGroups)
            query = query.Where(x => groups.Contains(x.GroupName));
        var memberships = await query.ToArrayAsync(cancellationToken);
        var results = new List<AdminMembershipMutation>();
        foreach (var membership in memberships)
        {
            if (string.IsNullOrEmpty(membership.Method) && string.IsNullOrEmpty(membership.Password))
            {
                results.Add(new(userName, membership.GroupName, AdminMutationStatus.NoCredential, false));
                continue;
            }
            membership.Method = "";
            membership.Password = "";
            results.Add(new(userName, membership.GroupName, AdminMutationStatus.Success, true));
        }
        if (allGroups)
            results.AddRange(groups.Select(g => new AdminMembershipMutation(userName, g, AdminMutationStatus.Success, false)));
        if (results.Any(x => x.Changed))
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    public async Task<IReadOnlyList<AdminMembership>> ListCredentialsAsync(IReadOnlyCollection<string> userNames, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking()
            .Where(x => x.Method != "" || x.Password != "");
        if (userNames.Count > 0)
            query = query.Where(x => userNames.Contains(x.UserName));
        if (groups.Count > 0)
            query = query.Where(x => groups.Contains(x.GroupName));
        return await query.OrderBy(x => x.UserName).ThenBy(x => x.GroupName)
            .Select(x => new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, x.BytesUsed, x.BytesRemaining))
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<(string Group, ulong BytesUsed, ulong BytesRemaining)>> GetUserDataUsageAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var rows = await (from membership in db.Memberships.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on membership.GroupName equals g.Name
                          where membership.UserName == userName
                          select new { membership.GroupName, membership.BytesUsed, membership.BytesRemaining, g.HasOutlineDataUsage, g.PerUserDataLimitInBytes }).ToArrayAsync(cancellationToken);
        if (rows.Length == 0)
            return [];
        var outlineKeys = await db.OutlineKeys.AsNoTracking()
            .Where(x => rows.Select(r => r.GroupName).Contains(x.GroupName))
            .ToArrayAsync(cancellationToken);
        var outlineUsage = await db.OutlineUsage.AsNoTracking()
            .Where(x => rows.Select(r => r.GroupName).Contains(x.GroupName))
            .ToArrayAsync(cancellationToken);
        var result = new List<(string, ulong, ulong)>();
        foreach (var row in rows)
        {
            if (!row.HasOutlineDataUsage)
            {
                result.Add((row.GroupName, row.BytesUsed, row.BytesRemaining));
                continue;
            }
            var key = outlineKeys.FirstOrDefault(x => x.GroupName == row.GroupName && x.Name == userName);
            if (key is null || !int.TryParse(key.Id, out int keyId))
                continue;
            ulong used = outlineUsage.FirstOrDefault(x => x.GroupName == row.GroupName && x.KeyId == keyId)?.Bytes ?? 0UL;
            ulong limit = key.DataLimit ?? row.PerUserDataLimitInBytes;
            result.Add((row.GroupName, used, limit > used ? limit - used : 0UL));
        }
        return result;
    }

    public async Task<AdminUser?> SetUserDataLimitAsync(string userName, ulong? global, ulong? perGroup, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return null;
        if (global is ulong g)
            user.DataLimitInBytes = g;
        if (perGroup is ulong p)
        {
            if (groups.Count == 0)
                user.PerGroupDataLimitInBytes = p;
            else
                await db.Memberships.Where(x => x.UserName == userName && groups.Contains(x.GroupName))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DataLimitInBytes, p), cancellationToken);
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(user.Id, user.Name, user.DeliverySecret, user.DataLimitInBytes, user.PerGroupDataLimitInBytes, user.BytesUsed, 0);
    }

    public async Task<IReadOnlyList<string>> SetGroupOwnershipAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, bool force, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        var messages = new List<string>();
        if (user is null)
        {
            messages.Add($"Error: user {userName} doesn't exist.");
            return messages;
        }
        var targetNames = allGroups
            ? await db.Groups.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. groups];
        foreach (string groupName in targetNames)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
            if (g is null)
            {
                messages.Add($"Error: group {groupName} doesn't exist.");
                continue;
            }
            if (own && g.OwnerUserId is not null && !force)
            {
                messages.Add($"Error: group {groupName} already has an owner. Use --force to transfer ownership.");
                continue;
            }
            if (!own && g.OwnerUserId != user.Id)
            {
                messages.Add($"Warning: group {groupName} is not owned by user {userName}. Skipping.");
                continue;
            }
            g.OwnerUserId = own ? user.Id : null;
            messages.Add(own ? $"Owned group {groupName}." : $"Disowned group {groupName}.");
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return messages;
    }

    public async Task<IReadOnlyList<string>> SetNodeOwnershipAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, IReadOnlyCollection<string> nodeNames, bool allNodes, bool force, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        var messages = new List<string>();
        if (user is null)
        {
            messages.Add($"Error: user {userName} doesn't exist.");
            return messages;
        }
        var query = db.Nodes.AsQueryable();
        if (!allGroups)
            query = query.Where(x => groups.Contains(x.GroupName));
        if (!allNodes)
            query = query.Where(x => nodeNames.Contains(x.Name));
        var nodes = await query.ToArrayAsync(cancellationToken);
        foreach (var node in nodes)
        {
            if (own && node.OwnerUserId is not null && !force)
            {
                messages.Add($"Error: node {node.Name} already has an owner. Use --force to transfer ownership.");
                continue;
            }
            if (!own && node.OwnerUserId != user.Id)
            {
                messages.Add($"Warning: node {node.Name} is not owned by user {userName}. Skipping.");
                continue;
            }
            node.OwnerUserId = own ? user.Id : null;
            messages.Add(own ? $"Owned node {node.Name}." : $"Disowned node {node.Name}.");
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return messages;
    }

    public async Task<IReadOnlyList<string>> GetOwnedGroupsAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from g in db.Groups.AsNoTracking()
                      join user in db.Users.AsNoTracking() on g.OwnerUserId equals user.Id
                      where user.Name == userName
                      orderby g.Name
                      select g.Name).ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<(string Group, string Node)>> GetOwnedNodesAsync(string userName, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = from node in db.Nodes.AsNoTracking()
                    join user in db.Users.AsNoTracking() on node.OwnerUserId equals user.Id
                    where user.Name == userName
                    select new { node.GroupName, node.Name };
        var rows = await query.OrderBy(x => x.GroupName).ThenBy(x => x.Name).ToArrayAsync(cancellationToken);
        return [.. rows.Where(x => groups.Count == 0 || groups.Contains(x.GroupName)).Select(x => (x.GroupName, x.Name))];
    }

    public async Task<IReadOnlyList<ShadowsocksServerConfig>> GetUserServersAsync(string userName, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return [];
        var rows = await (from membership in db.Memberships.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on membership.GroupName equals g.Name
                          join node in db.Nodes.AsNoTracking() on membership.GroupName equals node.GroupName
                          where membership.UserName == userName
                                && membership.Method != "" && membership.Password != ""
                                && (groups.Count == 0 || groups.Contains(node.GroupName))
                          select new
                          {
                              membership.GroupName,
                              membership.Method,
                              membership.Password,
                              node.Name,
                              node.Uuid,
                              node.Host,
                              node.Port,
                              node.Plugin,
                              node.PluginVersion,
                              node.PluginOpts,
                              node.PluginArguments,
                              node.OwnerUserId,
                              node.Deactivated,
                          }).ToArrayAsync(cancellationToken);
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => rows.Select(r => r.GroupName).Contains(x.GroupName))
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, rows.Select(x => x.OwnerUserId), cancellationToken);
        var result = new List<ShadowsocksServerConfig>();
        foreach (var row in rows)
        {
            if (row.Deactivated)
                continue;
            var valuesForNode = values.Where(x => x.GroupName == row.GroupName && x.NodeName == row.Name).ToArray();
            result.Add(new ShadowsocksServerConfig
            {
                Id = row.Uuid,
                Name = row.Name,
                Host = row.Host,
                Port = row.Port,
                Method = row.Method,
                UserPSK = row.Password,
                IdentityPSKs = [.. valuesForNode.Where(x => x.IsIdentityPsk).Select(x => x.Value)],
                PluginName = row.Plugin,
                PluginVersion = row.PluginVersion,
                PluginOptions = row.PluginOpts,
                PluginArguments = row.PluginArguments,
                Group = row.GroupName,
                Owner = row.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out string? owner) ? owner : null,
                Tags = [.. valuesForNode.Where(x => !x.IsIdentityPsk).Select(x => x.Value)],
            });
        }
        return result;
    }

    private static async Task<Dictionary<int, string>> GetUserNamesAsync(StorageContext db, IEnumerable<int?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        return wanted.Length == 0
            ? []
            : await db.Users.AsNoTracking().Where(x => wanted.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
    }

    private static async Task<int> AllocateUserIdAsync(StorageContext db, CancellationToken cancellationToken)
    {
        var revision = await db.Revisions.SingleAsync(x => x.Id == 1, cancellationToken);
        int id = revision.NextUserId;
        revision.NextUserId = checked(revision.NextUserId + 1);
        return id;
    }

    private static Task BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
