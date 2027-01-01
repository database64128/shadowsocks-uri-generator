using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Administrative view of a user with usage and membership count.</summary>
public sealed record AdminUser(
    int Id,
    string Name,
    string DeliverySecret,
    long DataLimitInBytes,
    long PerGroupDataLimitInBytes,
    long BytesUsed,
    int MembershipCount);

/// <summary>Administrative view of a user's membership, credential, and usage in a group.</summary>
public sealed record AdminMembership(
    string UserName,
    string GroupName,
    string Method,
    string Password,
    long DataLimitInBytes,
    long BytesUsed,
    long BytesRemaining);

/// <summary>Outcome of adding, renaming, or removing a single user.</summary>
public sealed record AdminUserMutation(string Name, bool Changed, string? Error = null)
{
    /// <summary>Gets the references that prevented deletion of this user's probes.</summary>
    public IReadOnlyList<TagRuleReference> BlockingRules { get; init; } = [];
}

/// <summary>Outcome of mutating a single user-group membership or credential.</summary>
public sealed record AdminMembershipMutation(string UserName, string GroupName, AdminMutationStatus Status, bool Changed);

/// <summary>Outcome status of an administrative membership or credential mutation.</summary>
public enum AdminMutationStatus
{
    /// <summary>The mutation succeeded.</summary>
    Success,
    /// <summary>The requested entity was not found.</summary>
    NotFound,
    /// <summary>The specified user does not exist.</summary>
    UserNotFound,
    /// <summary>The specified group does not exist.</summary>
    GroupNotFound,
    /// <summary>The operation conflicted with existing state.</summary>
    Conflict,
    /// <summary>The user is not a member of the group.</summary>
    NotMember,
    /// <summary>The user has no credential in the group.</summary>
    NoCredential,
    /// <summary>The operation is not allowed on a public group.</summary>
    PublicGroup,
    /// <summary>One or more input arguments were invalid.</summary>
    InvalidInput,
}

/// <summary>Summary of data used and remaining for a named entity.</summary>
public sealed record AdminDataUsage(string Name, long BytesUsed, long BytesRemaining);

/// <summary>Result of updating a user's global or per-group data limits.</summary>
public sealed record UserDataLimitResult(
    AdminUser? User,
    IReadOnlyList<string> MissingGroups,
    IReadOnlyList<string> NotMemberGroups);

/// <summary>Outcome status of assigning or revoking resource ownership.</summary>
public enum OwnershipMutationStatus
{
    /// <summary>Ownership was updated.</summary>
    Success,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
    /// <summary>The resource is already owned and force was not specified.</summary>
    AlreadyOwned,
    /// <summary>The resource is not owned by the specified user.</summary>
    NotOwnedByUser,
}

/// <summary>Outcome of updating ownership for a single group.</summary>
public sealed record GroupOwnershipMutation(string GroupName, OwnershipMutationStatus Status);

/// <summary>Result of updating ownership for one or more groups.</summary>
public sealed record GroupOwnershipBatchResult(bool UserExists, IReadOnlyList<GroupOwnershipMutation> Items);

/// <summary>Outcome of updating ownership for a single node.</summary>
public sealed record NodeOwnershipMutation(string GroupName, string NodeName, OwnershipMutationStatus Status);

/// <summary>Result of updating ownership for one or more nodes.</summary>
public sealed record NodeOwnershipBatchResult(
    bool UserExists,
    IReadOnlyList<string> MissingGroups,
    IReadOnlyList<NodeOwnershipMutation> Items);

/// <summary>
/// Admin-wide SQLite operations used by the management CLI. Every method owns its
/// DbContext and transaction; no user, group, or node dictionaries are materialized.
/// </summary>
public sealed class AdminDatabase(DbContextOptions<StorageContext> options)
{
    private static string NewDeliverySecret() => DeliverySecretGenerator.Generate();

    /// <summary>Lists all group names in alphabetical order.</summary>
    public async Task<IReadOnlyList<string>> ListGroupNamesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking().OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync(cancellationToken);
    }

    /// <summary>Lists all users with their lifetime usage and membership counts.</summary>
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
                               MembershipCount = db.Memberships.Count(m => m.UserId == user.Id),
                           })
            .ToArrayAsync(cancellationToken);
        var usage = await UserUsageByIdAsync(cancellationToken);
        return [.. users.Select(user => new AdminUser(
            user.Id,
            user.Name,
            user.DeliverySecret,
            user.DataLimitInBytes,
            user.PerGroupDataLimitInBytes,
            usage.GetValueOrDefault(user.Id),
            user.MembershipCount))];
    }

    /// <summary>Gets a single user by name, or <see langword="null"/> if not found.</summary>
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
                              MembershipCount = db.Memberships.Count(m => m.UserId == candidate.Id),
                          })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return null;
        var usage = await UserUsageByIdAsync(cancellationToken);
        return new(
            user.Id,
            user.Name,
            user.DeliverySecret,
            user.DataLimitInBytes,
            user.PerGroupDataLimitInBytes,
            usage.GetValueOrDefault(user.Id),
            user.MembershipCount);
    }

    /// <summary>Lists memberships, optionally filtered by user name and group names.</summary>
    public async Task<IReadOnlyList<AdminMembership>> ListMembershipsAsync(string? userName, IReadOnlyCollection<string>? groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking();
        if (userName is not null)
        {
            int? userId = await db.Users.AsNoTracking()
                .Where(x => x.Name == userName)
                .Select(x => (int?)x.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (userId is null)
                return [];
            query = query.Where(x => x.UserId == userId.Value);
        }
        if (groups is { Count: > 0 })
        {
            int[] groupIds = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        var memberships = await (from membership in query
                                 join u in db.Users.AsNoTracking() on membership.UserId equals u.Id
                                 join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                                 orderby u.Name, g.Name
                                 select new
                                 {
                                     membership.UserId,
                                     UserName = u.Name,
                                     GroupName = g.Name,
                                     membership.Method,
                                     membership.Password,
                                     membership.DataLimitInBytes,
                                 })
            .ToArrayAsync(cancellationToken);
        var usage = await MembershipUsageAsync(cancellationToken);
        return [.. memberships.Select(x =>
        {
            var (bytesUsed, bytesRemaining) = usage.GetValueOrDefault((x.GroupName, x.UserId));
            return new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, bytesUsed, bytesRemaining);
        })];
    }

    /// <summary>Adds one or more users and enrolls them in all public groups.</summary>
    public async Task<IReadOnlyList<AdminUserMutation>> AddUsersAsync(IReadOnlyCollection<string> userNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<AdminUserMutation>(userNames.Count);
        var addedUsers = new List<UserRecord>();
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
            var user = new UserRecord { Name = name, DeliverySecret = NewDeliverySecret() };
            db.Users.Add(user);
            addedUsers.Add(user);
            results.Add(new(name, true));
        }
        if (addedUsers.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
            if (publicGroupIds.Length > 0)
            {
                var usedRemoteNamesByGroup = await MembershipRemoteNames.LoadGroupsAsync(db, publicGroupIds, cancellationToken);
                foreach (var user in addedUsers)
                    foreach (int groupId in publicGroupIds)
                        db.Memberships.Add(MembershipRemoteNames.Create(user.Id, groupId, user.Name, usedRemoteNamesByGroup[groupId]));
                await db.SaveChangesAsync(cancellationToken);
            }
            await BumpRevisionAsync(db, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    /// <summary>Renames a user.</summary>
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

        await db.Users.Where(x => x.Id == user.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(newName, true);
    }

    /// <summary>Removes one or more users and disowns any groups or nodes they owned.</summary>
    public async Task<IReadOnlyList<AdminUserMutation>> RemoveUsersAsync(IReadOnlyCollection<string> userNames, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Check the entire batch before disowning any group or node. Deleting a user cascades to its probes.
        var owners = db.Users.Where(x => userNames.Contains(x.Name)).Select(x => x.Id);
        var references = await TagRuleReference.FindAsync(db, db.Probes.Where(x => owners.Contains(x.OwnerUserId)), cancellationToken);
        if (references.Length != 0)
        {
            var byOwner = references.ToLookup(x => x.Owner, StringComparer.Ordinal);
            return [.. userNames.Select(name => new AdminUserMutation(name, false, "user removal blocked by tag rules")
            {
                BlockingRules = [.. byOwner[name]],
            })];
        }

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

    /// <summary>Adds a user to a group.</summary>
    public async Task<AdminMembershipMutation> JoinGroupAsync(string userName, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return new(userName, groupName, AdminMutationStatus.UserNotFound, false);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return new(userName, groupName, AdminMutationStatus.GroupNotFound, false);
        if (await db.Memberships.AnyAsync(x => x.UserId == userId.Value && x.GroupId == groupId, cancellationToken))
            return new(userName, groupName, AdminMutationStatus.Conflict, false);
        var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId.Value, cancellationToken);
        db.Memberships.Add(MembershipRemoteNames.Create(userId.Value, groupId.Value, userName, usedRemoteNames));
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(userName, groupName, AdminMutationStatus.Success, true);
    }

    /// <summary>Removes a user from selected non-public groups or all non-public groups.</summary>
    public async Task<IReadOnlyList<AdminMembershipMutation>> LeaveGroupsAsync(string userName, IReadOnlyCollection<string> groups, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return [new(userName, "*", AdminMutationStatus.UserNotFound, false)];

        var query = db.Memberships.Where(x => x.UserId == userId.Value);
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
        await db.SaveChangesAsync(cancellationToken);
        await TagRuleSynchronizer.FinishWriteAsync(db, db.Nodes.Where(x => removedIds.Contains(x.GroupId)), cancellationToken);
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

    /// <summary>Sets a user's Shadowsocks credential in a group, creating membership if needed.</summary>
    public async Task<AdminMembershipMutation> SetCredentialAsync(string userName, string groupName, string method, string password, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(password))
            return new(userName, groupName, AdminMutationStatus.InvalidInput, false);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return new(userName, groupName, AdminMutationStatus.UserNotFound, false);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return new(userName, groupName, AdminMutationStatus.GroupNotFound, false);
        var membership = await db.Memberships.SingleOrDefaultAsync(x => x.UserId == userId.Value && x.GroupId == groupId, cancellationToken);
        if (membership is null)
        {
            var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId.Value, cancellationToken);
            membership = MembershipRemoteNames.Create(userId.Value, groupId.Value, userName, usedRemoteNames, method, password);
            db.Memberships.Add(membership);
        }
        else if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password))
            return new(userName, groupName, AdminMutationStatus.Conflict, false);
        else
        {
            membership.Method = method;
            membership.Password = password;
        }
        await db.SaveChangesAsync(cancellationToken);
        await TagRuleSynchronizer.FinishGroupWriteAsync(db, groupId.Value, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(userName, groupName, AdminMutationStatus.Success, true);
    }

    /// <summary>Clears a user's Shadowsocks credentials in selected groups or all groups.</summary>
    public async Task<IReadOnlyList<AdminMembershipMutation>> RemoveCredentialsAsync(string userName, IReadOnlyCollection<string> groups, bool allGroups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return [new(userName, "*", AdminMutationStatus.UserNotFound, false)];
        var results = new List<AdminMembershipMutation>();
        var changedGroups = new List<int>();
        if (allGroups)
        {
            var memberships = await db.Memberships.Where(x => x.UserId == userId.Value).ToArrayAsync(cancellationToken);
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
                changedGroups.Add(membership.GroupId);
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
                    .Where(x => x.UserId == userId.Value && foundIds.Contains(x.GroupId))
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
                changedGroups.Add(membership.GroupId);
                results.Add(new(userName, groupName, AdminMutationStatus.Success, true));
            }
        }
        if (results.Any(x => x.Changed))
        {
            await db.SaveChangesAsync(cancellationToken);
            await TagRuleSynchronizer.FinishWriteAsync(db, db.Nodes.Where(x => changedGroups.Contains(x.GroupId)), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    /// <summary>Lists memberships that have a credential configured, optionally filtered by users and groups.</summary>
    public async Task<IReadOnlyList<AdminMembership>> ListCredentialsAsync(IReadOnlyCollection<string> userNames, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Memberships.AsNoTracking()
            .Where(x => x.Method != "" || x.Password != "");
        if (userNames.Count > 0)
        {
            int[] userIds = await db.Users.AsNoTracking()
                .Where(x => userNames.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => userIds.Contains(x.UserId));
        }
        if (groups.Count > 0)
        {
            int[] groupIds = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        var memberships = await (from membership in query
                                 join u in db.Users.AsNoTracking() on membership.UserId equals u.Id
                                 join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                                 orderby u.Name, g.Name
                                 select new
                                 {
                                     membership.UserId,
                                     UserName = u.Name,
                                     GroupName = g.Name,
                                     membership.Method,
                                     membership.Password,
                                     membership.DataLimitInBytes,
                                 })
            .ToArrayAsync(cancellationToken);
        var usage = await MembershipUsageAsync(cancellationToken);
        return [.. memberships.Select(x =>
        {
            var (bytesUsed, bytesRemaining) = usage.GetValueOrDefault((x.GroupName, x.UserId));
            return new AdminMembership(x.UserName, x.GroupName, x.Method, x.Password, x.DataLimitInBytes, bytesUsed, bytesRemaining);
        })];
    }

    /// <summary>Gets lifetime data usage and remaining quota per group for a user.</summary>
    public async Task<IReadOnlyList<(string Group, long BytesUsed, long BytesRemaining)>> GetUserDataUsageAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var userId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (userId is null)
            return [];
        var usage = await new TrafficDatabase(options).GetUserUsageAsync(userId.Value, TrafficRange.All, cancellationToken);
        return [.. usage.Select(x => (x.Group, x.LifetimeBytesUsed, x.BytesRemaining))];
    }

    /// <summary>Sets global, default per-group, or group-specific data limits for a user.</summary>
    public async Task<UserDataLimitResult> SetUserDataLimitAsync(
        string userName,
        long? global,
        long? perGroup,
        IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default)
    {
        if (global is < 0)
            throw new ArgumentOutOfRangeException(nameof(global), "Data limit must be non-negative.");
        if (perGroup is < 0)
            throw new ArgumentOutOfRangeException(nameof(perGroup), "Data limit must be non-negative.");
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return new(null, [], []);
        bool changed = false;
        if (global is long g)
        {
            user.DataLimitInBytes = g;
            changed = true;
        }
        var missingGroups = new List<string>();
        var notMemberGroups = new List<string>();
        if (perGroup is long p)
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
                        .Where(x => x.UserId == user.Id && x.GroupId == groupId)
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
        long bytesUsed = await new TrafficDatabase(options).GetLifetimeUserBytesAsync(user.Id, cancellationToken);
        int membershipCount = await db.Memberships.AsNoTracking().CountAsync(x => x.UserId == user.Id, cancellationToken);
        return new(
            new AdminUser(user.Id, user.Name, user.DeliverySecret, user.DataLimitInBytes, user.PerGroupDataLimitInBytes, bytesUsed, membershipCount),
            missingGroups,
            notMemberGroups);
    }

    /// <summary>Assigns or revokes ownership of selected groups or all groups for a user.</summary>
    public async Task<GroupOwnershipBatchResult> SetGroupOwnershipAsync(
        string userName,
        bool own,
        IReadOnlyCollection<string> groups,
        bool allGroups,
        bool force,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return new(false, []);
        var targetNames = allGroups
            ? await db.Groups.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. groups];
        var items = new List<GroupOwnershipMutation>(targetNames.Length);
        bool changed = false;
        foreach (string groupName in targetNames)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
            if (g is null)
            {
                items.Add(new(groupName, OwnershipMutationStatus.GroupNotFound));
                continue;
            }
            if (own && g.OwnerUserId is not null && !force)
            {
                items.Add(new(groupName, OwnershipMutationStatus.AlreadyOwned));
                continue;
            }
            if (!own && g.OwnerUserId != user.Id)
            {
                items.Add(new(groupName, OwnershipMutationStatus.NotOwnedByUser));
                continue;
            }
            g.OwnerUserId = own ? user.Id : null;
            changed = true;
            items.Add(new(groupName, OwnershipMutationStatus.Success));
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(true, items);
    }

    /// <summary>Assigns or revokes ownership of matching nodes for a user.</summary>
    public async Task<NodeOwnershipBatchResult> SetNodeOwnershipAsync(
        string userName,
        bool own,
        IReadOnlyCollection<string> groups,
        bool allGroups,
        IReadOnlyCollection<string> nodeNames,
        bool allNodes,
        bool force,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return new(false, [], []);
        var missingGroups = new List<string>();
        var query = db.Nodes.AsQueryable();
        if (!allGroups)
        {
            string[] distinctGroups = [.. groups.Distinct(StringComparer.Ordinal)];
            var foundGroups = await db.Groups.AsNoTracking()
                .Where(x => distinctGroups.Contains(x.Name))
                .Select(x => new { x.Id, x.Name })
                .ToArrayAsync(cancellationToken);
            var foundNames = foundGroups.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            missingGroups.AddRange(distinctGroups.Where(x => !foundNames.Contains(x)));
            int[] groupIds = [.. foundGroups.Select(x => x.Id)];
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        if (!allNodes)
            query = query.Where(x => nodeNames.Contains(x.Name));
        var nodes = await query.ToArrayAsync(cancellationToken);
        int[] affectedGroupIds = [.. nodes.Select(x => x.GroupId).Distinct()];
        var groupNamesById = affectedGroupIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Groups.AsNoTracking()
                .Where(x => affectedGroupIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
        var items = new List<NodeOwnershipMutation>(nodes.Length);
        bool changed = false;
        foreach (var node in nodes)
        {
            string groupName = groupNamesById.GetValueOrDefault(node.GroupId) ?? "";
            if (own && node.OwnerUserId is not null && !force)
            {
                items.Add(new(groupName, node.Name, OwnershipMutationStatus.AlreadyOwned));
                continue;
            }
            if (!own && node.OwnerUserId != user.Id)
            {
                items.Add(new(groupName, node.Name, OwnershipMutationStatus.NotOwnedByUser));
                continue;
            }
            node.OwnerUserId = own ? user.Id : null;
            changed = true;
            items.Add(new(groupName, node.Name, OwnershipMutationStatus.Success));
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(true, missingGroups, items);
    }

    /// <summary>Lists the names of all groups owned by a user.</summary>
    public async Task<IReadOnlyList<string>> GetOwnedGroupsAsync(string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from g in db.Groups.AsNoTracking()
                      join user in db.Users.AsNoTracking() on g.OwnerUserId equals user.Id
                      where user.Name == userName
                      orderby g.Name
                      select g.Name).ToArrayAsync(cancellationToken);
    }

    /// <summary>Lists all nodes owned by a user, optionally filtered by group names.</summary>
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

    /// <summary>Gets active Shadowsocks server configurations accessible to a user, optionally filtered by groups.</summary>
    public async Task<IReadOnlyList<ShadowsocksServerConfig>> GetUserServersAsync(string userName, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == userName, cancellationToken);
        if (user is null)
            return [];
        var rows = await (from membership in db.Memberships.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                          join node in db.Nodes.AsNoTracking() on membership.GroupId equals node.GroupId
                          where membership.UserId == user.Id
                                && membership.Method != "" && membership.Password != ""
                                && (groups.Count == 0 || groups.Contains(g.Name))
                          select new
                          {
                              Values = node.Values.OrderBy(x => x.Position).ToArray(),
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
                              node.TcpFastOpen,
                          }).ToArrayAsync(cancellationToken);
        var ownerNames = await GetUserNamesAsync(db, rows.Select(x => x.OwnerUserId), cancellationToken);
        var result = new List<ShadowsocksServerConfig>();
        foreach (var row in rows)
        {
            if (row.Deactivated)
                continue;
            result.Add(new ShadowsocksServerConfig
            {
                Id = row.Uuid,
                Name = row.Name,
                Host = row.Host,
                Port = row.Port,
                Method = row.Method,
                UserPSK = row.Password,
                IdentityPSKs = [.. row.Values.Where(x => x.IsIdentityPsk).Select(x => x.Value)],
                PluginName = row.Plugin,
                PluginVersion = row.PluginVersion,
                PluginOptions = row.PluginOpts,
                PluginArguments = row.PluginArguments,
                Group = row.GroupName,
                Owner = row.OwnerUserId is int ownerId && ownerNames.TryGetValue(ownerId, out string? owner) ? owner : null,
                Tags = [.. row.Values.Where(x => !x.IsIdentityPsk).Select(x => x.Value)],
                TcpFastOpen = row.TcpFastOpen,
            });
        }
        return result;
    }

    private async Task<Dictionary<int, long>> UserUsageByIdAsync(CancellationToken cancellationToken)
    {
        var groups = await new TrafficDatabase(options).ListGroupUsageAsync(TrafficRange.All, cancellationToken);
        var result = new Dictionary<int, long>();
        foreach (var member in groups.SelectMany(x => x.Members))
        {
            if (member.UserId is int userId)
                result[userId] = result.GetValueOrDefault(userId) + member.LifetimeBytesUsed;
        }
        return result;
    }

    private async Task<Dictionary<(string Group, int UserId), (long Used, long Remaining)>> MembershipUsageAsync(CancellationToken cancellationToken)
    {
        var groups = await new TrafficDatabase(options).ListGroupUsageAsync(TrafficRange.All, cancellationToken);
        var result = new Dictionary<(string, int), (long, long)>();
        foreach (var group in groups)
            foreach (var member in group.Members)
                if (member.UserId is int userId)
                    result[(group.Group, userId)] = (member.LifetimeBytesUsed, member.BytesRemaining);
        return result;
    }

    private static async Task<Dictionary<int, string>> GetUserNamesAsync(StorageContext db, IEnumerable<int?> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Where(x => x is not null).Select(x => x!.Value).Distinct().ToArray();
        return wanted.Length == 0
            ? []
            : await db.Users.AsNoTracking().Where(x => wanted.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
    }

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
