using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Utils;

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
    UserNotFound,
    GroupNotFound,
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
    private static string NewDeliverySecret() => DeliverySecretGenerator.Generate();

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

    public async Task<IReadOnlyList<AdminUser>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var users = await (from user in db.Users.AsNoTracking()
                           orderby user.Name
                           select new
                           {
                               user.Id,
                               user.Name,
                               user.DeliverySecret,
                               user.DataLimitInBytes,
                               user.PerGroupDataLimitInBytes,
                               MembershipCount = db.Memberships.Count(m => m.UserName == user.Name),
                           })
            .ToArrayAsync(cancellationToken);
        var usage = await UserUsageByNameAsync(cancellationToken);
        return [.. users.Select(user => new AdminUser(
            user.Id,
            user.Name,
            user.DeliverySecret,
            user.DataLimitInBytes,
            user.PerGroupDataLimitInBytes,
            usage.GetValueOrDefault(user.Name),
            user.MembershipCount))];
    }

    public async Task<AdminUser?> GetUserAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var user = await (from candidate in db.Users.AsNoTracking()
                          where candidate.Name == name
                          select new
                          {
                              candidate.Id,
                              candidate.Name,
                              candidate.DeliverySecret,
                              candidate.DataLimitInBytes,
                              candidate.PerGroupDataLimitInBytes,
                              MembershipCount = db.Memberships.Count(m => m.UserName == candidate.Name),
                          })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return null;
        var usage = await UserUsageByNameAsync(cancellationToken);
        return new(
            user.Id,
            user.Name,
            user.DeliverySecret,
            user.DataLimitInBytes,
            user.PerGroupDataLimitInBytes,
            usage.GetValueOrDefault(user.Name),
            user.MembershipCount);
    }

    public async Task<IReadOnlyList<AdminMembership>> ListMembershipsAsync(string? userName, IReadOnlyCollection<string>? groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking();
        if (userName is not null)
            query = query.Where(x => x.UserName == userName);
        if (groups is { Count: > 0 })
        {
            int[] groupIds = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        var memberships = await (from membership in query
                                 join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                                 orderby membership.UserName, g.Name
                                 select new
                                 {
                                     membership.UserName,
                                     GroupName = g.Name,
                                     membership.Method,
                                     membership.Password,
                                     membership.DataLimitInBytes,
                                 })
            .ToArrayAsync(cancellationToken);
        var usage = await MembershipUsageAsync(cancellationToken);
        return [.. memberships.Select(x =>
        {
            var (bytesUsed, bytesRemaining) = usage.GetValueOrDefault((x.GroupName, x.UserName));
            return new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, bytesUsed, bytesRemaining);
        })];
    }

    public async Task<IReadOnlyList<AdminUserMutation>> AddUsersAsync(IReadOnlyCollection<string> userNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<AdminUserMutation>(userNames.Count);
        var batchNames = new HashSet<string>(StringComparer.Ordinal);
        int[] publicGroupIds = await db.Groups
            .Where(x => x.IsPublic)
            .Select(x => x.Id)
            .ToArrayAsync(cancellationToken);
        foreach (string name in userNames)
        {
            if (!ResourceNames.IsValidName(name))
            {
                results.Add(new(name, false, "invalid name"));
                continue;
            }
            if (!batchNames.Add(name) || await db.Users.AnyAsync(x => x.Name == name, cancellationToken))
            {
                results.Add(new(name, false, "already exists"));
                continue;
            }
            int id = await AllocateUserIdAsync(db, cancellationToken);
            db.Users.Add(new UserRecord { Name = name, Id = id, DeliverySecret = NewDeliverySecret() });
            foreach (int groupId in publicGroupIds)
                db.Memberships.Add(new MembershipRecord { UserName = name, GroupId = groupId });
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
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == oldName, cancellationToken);
        if (user is null)
            return new(oldName, false, "user not found");
        if (await db.Users.AnyAsync(x => x.Name == newName, cancellationToken))
            return new(oldName, false, "name already exists");

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.Users.Where(x => x.Id == user.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await db.Memberships.Where(x => x.UserName == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserName, newName), cancellationToken);
        await db.SsmUserTrafficSamples.Where(x => x.UserId == user.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UserName, newName), cancellationToken);
        await db.OutlineKeys.Where(x => x.Name == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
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
            return new(userName, groupName, AdminMutationStatus.UserNotFound, false);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return new(userName, groupName, AdminMutationStatus.GroupNotFound, false);
        if (await db.Memberships.AnyAsync(x => x.UserName == userName && x.GroupId == groupId, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.Conflict, false);
        db.Memberships.Add(new MembershipRecord { UserName = userName, GroupId = groupId.Value });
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
            return [new(userName, "*", AdminMutationStatus.UserNotFound, false)];

        var query = db.Memberships.Where(x => x.UserName == userName);
        int[] requestedIds = [];
        var requestedGroups = Array.Empty<(string Name, int Id, bool IsPublic)>();
        if (!allGroups)
        {
            requestedGroups = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => new ValueTuple<string, int, bool>(x.Name, x.Id, x.IsPublic))
                .ToArrayAsync(cancellationToken);
            requestedIds = [.. requestedGroups.Select(x => x.Id)];
            query = query.Where(x => requestedIds.Contains(x.GroupId));
        }
        var memberships = await query.ToArrayAsync(cancellationToken);
        if (allGroups)
        {
            int[] publicGroupIds = await db.Groups.AsNoTracking()
                .Where(x => x.IsPublic)
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            memberships = [.. memberships.Where(x => !publicGroupIds.Contains(x.GroupId))];
        }
        else
        {
            memberships = [.. memberships.Where(x => !requestedGroups.Any(g => g.Id == x.GroupId && g.IsPublic))];
        }
        if (memberships.Length == 0)
        {
            if (allGroups)
                return [];
            return [.. groups.Distinct(StringComparer.Ordinal).Select(name =>
            {
                var (Name, Id, IsPublic) = requestedGroups.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
                return Name is null
                    ? new AdminMembershipMutation(userName, name, AdminMutationStatus.GroupNotFound, false)
                    : new AdminMembershipMutation(
                        userName,
                        name,
                        IsPublic ? AdminMutationStatus.PublicGroup : AdminMutationStatus.NotMember,
                        false);
            })];
        }
        int[] removedIds = [.. memberships.Select(x => x.GroupId).Distinct()];
        var namesById = await db.Groups.AsNoTracking()
            .Where(x => removedIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Name })
            .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        db.Memberships.RemoveRange(memberships);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (allGroups)
            return [.. memberships.Select(x => new AdminMembershipMutation(userName, namesById.GetValueOrDefault(x.GroupId) ?? "", AdminMutationStatus.Success, true))];
        return [.. groups.Distinct(StringComparer.Ordinal).Select(name =>
        {
            var (Name, Id, IsPublic) = requestedGroups.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
            if (Name is null)
                return new AdminMembershipMutation(userName, name, AdminMutationStatus.GroupNotFound, false);
            if (IsPublic)
                return new AdminMembershipMutation(userName, name, AdminMutationStatus.PublicGroup, false);
            bool removed = memberships.Any(x => x.GroupId == Id);
            return new AdminMembershipMutation(userName, name, removed ? AdminMutationStatus.Success : AdminMutationStatus.NotMember, removed);
        })];
    }

    public async Task<AdminMembershipMutation> SetCredentialAsync(string userName, string groupName, string method, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(password))
            return new(userName, groupName, AdminMutationStatus.InvalidInput, false);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == userName, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return new(userName, groupName, AdminMutationStatus.NotFound, false);
        var membership = await db.Memberships.SingleOrDefaultAsync(x => x.UserName == userName && x.GroupId == groupId, cancellationToken);
        if (membership is null)
        {
            membership = new MembershipRecord { UserName = userName, GroupId = groupId.Value, Method = method, Password = password };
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
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == userName, cancellationToken))
            return [new(userName, "*", AdminMutationStatus.UserNotFound, false)];
        var results = new List<AdminMembershipMutation>();
        if (allGroups)
        {
            var memberships = await db.Memberships.Where(x => x.UserName == userName).ToArrayAsync(cancellationToken);
            int[] membershipGroupIds = [.. memberships.Select(m => m.GroupId).Distinct()];
            var groupNamesById = membershipGroupIds.Length == 0
                ? new Dictionary<int, string>()
                : await db.Groups.AsNoTracking()
                    .Where(x => membershipGroupIds.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            foreach (var membership in memberships)
            {
                string name = groupNamesById.GetValueOrDefault(membership.GroupId) ?? "";
                if (string.IsNullOrEmpty(membership.Method) && string.IsNullOrEmpty(membership.Password))
                {
                    results.Add(new(userName, name, AdminMutationStatus.NoCredential, false));
                    continue;
                }
                membership.Method = "";
                membership.Password = "";
                results.Add(new(userName, name, AdminMutationStatus.Success, true));
            }
        }
        else
        {
            string[] distinctGroups = [.. groups.Distinct(StringComparer.Ordinal)];
            var groupIdsByName = await db.Groups.AsNoTracking()
                .Where(x => distinctGroups.Contains(x.Name))
                .ToDictionaryAsync(x => x.Name, x => x.Id, StringComparer.Ordinal, cancellationToken);
            int[] foundIds = [.. groupIdsByName.Values];
            var membershipsByGroupId = foundIds.Length == 0
                ? new Dictionary<int, MembershipRecord>()
                : await db.Memberships
                    .Where(x => x.UserName == userName && foundIds.Contains(x.GroupId))
                    .ToDictionaryAsync(x => x.GroupId, cancellationToken);
            foreach (string groupName in distinctGroups)
            {
                if (!groupIdsByName.TryGetValue(groupName, out int groupId))
                {
                    results.Add(new(userName, groupName, AdminMutationStatus.GroupNotFound, false));
                    continue;
                }
                if (!membershipsByGroupId.TryGetValue(groupId, out var membership))
                {
                    results.Add(new(userName, groupName, AdminMutationStatus.NotMember, false));
                    continue;
                }
                if (string.IsNullOrEmpty(membership.Method) && string.IsNullOrEmpty(membership.Password))
                {
                    results.Add(new(userName, groupName, AdminMutationStatus.NoCredential, false));
                    continue;
                }
                membership.Method = "";
                membership.Password = "";
                results.Add(new(userName, groupName, AdminMutationStatus.Success, true));
            }
        }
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
        {
            int[] groupIds = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        var memberships = await (from membership in query
                                 join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                                 orderby membership.UserName, g.Name
                                 select new
                                 {
                                     membership.UserName,
                                     GroupName = g.Name,
                                     membership.Method,
                                     membership.Password,
                                     membership.DataLimitInBytes,
                                 })
            .ToArrayAsync(cancellationToken);
        var usage = await MembershipUsageAsync(cancellationToken);
        return [.. memberships.Select(x =>
        {
            var (bytesUsed, bytesRemaining) = usage.GetValueOrDefault((x.GroupName, x.UserName));
            return new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, bytesUsed, bytesRemaining);
        })];
    }

    public async Task<IReadOnlyList<(string Group, ulong BytesUsed, ulong BytesRemaining)>> GetUserDataUsageAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return [];
        var usage = await new TrafficDatabase(options).GetUserUsageAsync(userId.Value, userName, TrafficRange.All, cancellationToken);
        return [.. usage.Select(x => (x.Group, x.LifetimeBytesUsed, x.BytesRemaining))];
    }

    public async Task<(AdminUser? User, IReadOnlyList<string> MissingGroups, IReadOnlyList<string> NotMemberGroups)> SetUserDataLimitDetailedAsync(
        string userName,
        ulong? global,
        ulong? perGroup,
        IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return (null, [], []);
        bool changed = false;
        if (global is ulong g)
        {
            user.DataLimitInBytes = g;
            changed = true;
        }
        var missingGroups = new List<string>();
        var notMemberGroups = new List<string>();
        if (perGroup is ulong p)
        {
            if (groups.Count == 0)
            {
                user.PerGroupDataLimitInBytes = p;
                changed = true;
            }
            else
            {
                string[] distinctGroups = [.. groups.Distinct(StringComparer.Ordinal)];
                var groupIdsByName = await db.Groups.AsNoTracking()
                    .Where(x => distinctGroups.Contains(x.Name))
                    .ToDictionaryAsync(x => x.Name, x => x.Id, StringComparer.Ordinal, cancellationToken);
                foreach (string groupName in distinctGroups)
                {
                    if (!groupIdsByName.TryGetValue(groupName, out int groupId))
                    {
                        missingGroups.Add(groupName);
                        continue;
                    }
                    int updated = await db.Memberships
                        .Where(x => x.UserName == userName && x.GroupId == groupId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DataLimitInBytes, p), cancellationToken);
                    if (updated == 0)
                        notMemberGroups.Add(groupName);
                    else
                        changed = true;
                }
            }
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        ulong bytesUsed = await new TrafficDatabase(options).GetLifetimeUserBytesAsync(user.Id, user.Name, cancellationToken);
        int membershipCount = await db.Memberships.AsNoTracking().CountAsync(x => x.UserName == user.Name, cancellationToken);
        return (new(user.Id, user.Name, user.DeliverySecret, user.DataLimitInBytes, user.PerGroupDataLimitInBytes, bytesUsed, membershipCount), missingGroups, notMemberGroups);
    }

    public async Task<AdminUser?> SetUserDataLimitAsync(string userName, ulong? global, ulong? perGroup, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        (await SetUserDataLimitDetailedAsync(userName, global, perGroup, groups, cancellationToken)).User;

    public async Task<(IReadOnlyList<string> Messages, int ExitCode)> SetGroupOwnershipDetailedAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, bool force, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        var messages = new List<string>();
        if (user is null)
        {
            messages.Add($"Error: user {userName} doesn't exist.");
            return (messages, -2);
        }
        var targetNames = allGroups
            ? await db.Groups.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. groups];
        int exitCode = 0;
        bool changed = false;
        foreach (string groupName in targetNames)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
            if (g is null)
            {
                messages.Add($"Error: group {groupName} doesn't exist.");
                exitCode = -2;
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
            changed = true;
            messages.Add(own ? $"Owned group {groupName}." : $"Disowned group {groupName}.");
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (messages, exitCode);
    }

    public async Task<IReadOnlyList<string>> SetGroupOwnershipAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, bool force, CancellationToken cancellationToken = default) =>
        (await SetGroupOwnershipDetailedAsync(userName, own, groups, allGroups, force, cancellationToken)).Messages;

    public async Task<(IReadOnlyList<string> Messages, int ExitCode)> SetNodeOwnershipDetailedAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, IReadOnlyCollection<string> nodeNames, bool allNodes, bool force, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        var messages = new List<string>();
        if (user is null)
        {
            messages.Add($"Error: user {userName} doesn't exist.");
            return (messages, -2);
        }
        int exitCode = 0;
        var query = db.Nodes.AsQueryable();
        if (!allGroups)
        {
            string[] distinctGroups = [.. groups.Distinct(StringComparer.Ordinal)];
            var foundGroups = await db.Groups.AsNoTracking()
                .Where(x => distinctGroups.Contains(x.Name))
                .Select(x => new { x.Id, x.Name })
                .ToArrayAsync(cancellationToken);
            var foundNames = foundGroups.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            foreach (string missing in distinctGroups.Where(x => !foundNames.Contains(x)))
            {
                messages.Add($"Error: group {missing} doesn't exist.");
                exitCode = -2;
            }
            int[] groupIds = [.. foundGroups.Select(x => x.Id)];
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        if (!allNodes)
            query = query.Where(x => nodeNames.Contains(x.Name));
        var nodes = await query.ToArrayAsync(cancellationToken);
        bool changed = false;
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
            changed = true;
            messages.Add(own ? $"Owned node {node.Name}." : $"Disowned node {node.Name}.");
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return (messages, exitCode);
    }

    public async Task<IReadOnlyList<string>> SetNodeOwnershipAsync(string userName, bool own, IReadOnlyCollection<string> groups, bool allGroups, IReadOnlyCollection<string> nodeNames, bool allNodes, bool force, CancellationToken cancellationToken = default) =>
        (await SetNodeOwnershipDetailedAsync(userName, own, groups, allGroups, nodeNames, allNodes, force, cancellationToken)).Messages;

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
                    join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                    join user in db.Users.AsNoTracking() on node.OwnerUserId equals user.Id
                    where user.Name == userName
                    select new { GroupName = g.Name, node.Name };
        var rows = await query.OrderBy(x => x.GroupName).ThenBy(x => x.Name).ToArrayAsync(cancellationToken);
        return [.. rows.Where(x => groups.Count == 0 || groups.Contains(x.GroupName, StringComparer.Ordinal)).Select(x => (x.GroupName, x.Name))];
    }

    public async Task<IReadOnlyList<ShadowsocksServerConfig>> GetUserServersAsync(string userName, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return [];
        var rows = await (from membership in db.Memberships.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                          join node in db.Nodes.AsNoTracking() on membership.GroupId equals node.GroupId
                          where membership.UserName == userName
                                && membership.Method != "" && membership.Password != ""
                                && (groups.Count == 0 || groups.Contains(g.Name))
                          select new
                          {
                              node.GroupId,
                              GroupName = g.Name,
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
        int[] groupIds = [.. rows.Select(r => r.GroupId).Distinct()];
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, rows.Select(x => x.OwnerUserId), cancellationToken);
        var result = new List<ShadowsocksServerConfig>();
        foreach (var row in rows)
        {
            if (row.Deactivated)
                continue;
            var valuesForNode = values.Where(x => x.GroupId == row.GroupId && x.NodeName == row.Name).ToArray();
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

    private async Task<Dictionary<string, ulong>> UserUsageByNameAsync(CancellationToken cancellationToken)
    {
        var groups = await new TrafficDatabase(options).ListGroupUsageAsync(TrafficRange.All, cancellationToken);
        var result = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var member in groups.SelectMany(x => x.Members))
            result[member.UserName] = result.GetValueOrDefault(member.UserName) + member.LifetimeBytesUsed;
        return result;
    }

    private async Task<Dictionary<(string Group, string User), (ulong Used, ulong Remaining)>> MembershipUsageAsync(CancellationToken cancellationToken)
    {
        var groups = await new TrafficDatabase(options).ListGroupUsageAsync(TrafficRange.All, cancellationToken);
        var result = new Dictionary<(string, string), (ulong, ulong)>();
        foreach (var group in groups)
            foreach (var member in group.Members)
                result[(group.Group, member.UserName)] = (member.LifetimeBytesUsed, member.BytesRemaining);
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

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
