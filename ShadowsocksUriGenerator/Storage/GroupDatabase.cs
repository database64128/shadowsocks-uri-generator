using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Summary view of a group for listing operations.</summary>
public sealed record GroupSummary(
    int Id,
    string Name,
    bool IsPublic,
    string Owner,
    int MemberCount,
    bool HasSsmv1,
    bool HasOutline);

/// <summary>Detailed configuration and integration metadata for a single group.</summary>
public sealed record GroupDetails(
    int Id,
    string Name,
    bool IsPublic,
    string Owner,
    ulong DataLimitInBytes,
    ulong PerUserDataLimitInBytes,
    string? SsmBaseUri,
    string? SsmServerMethod,
    string? SsmServerName,
    string? SsmApiVersion,
    string? OutlineApiUrl,
    bool HasOutlineServerInfo,
    string? OutlineName,
    string? OutlineHostname,
    int OutlinePort,
    bool OutlineMetricsEnabled,
    int OutlineMemberCount);

/// <summary>A user's membership, credential, and data usage within a group.</summary>
public sealed record GroupMember(
    string UserName,
    string Method,
    string Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);

/// <summary>Aggregated data usage for a group and its members.</summary>
public sealed record GroupDataUsage(
    string Name,
    ulong BytesUsed,
    ulong BytesRemaining,
    ulong DataLimitInBytes,
    IReadOnlyList<(string UserName, ulong BytesUsed, ulong BytesRemaining)> Members);

/// <summary>Outcome of attempting to add a single group.</summary>
public sealed record GroupAddResult(string Name, bool Added);

/// <summary>Outcome status of renaming a group.</summary>
public enum GroupRenameStatus
{
    /// <summary>The group was renamed.</summary>
    Success,
    /// <summary>The source group does not exist.</summary>
    GroupNotFound,
    /// <summary>A group with the new name already exists.</summary>
    NameConflict,
}

/// <summary>Outcome status of editing a group.</summary>
public enum GroupEditStatus
{
    /// <summary>The group was updated.</summary>
    Success,
    /// <summary>The specified owner user does not exist.</summary>
    OwnerNotFound,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
    /// <summary>An SSMv1 server method was supplied without an SSMv1 base URI.</summary>
    MissingSsmv1BaseUri,
}

/// <summary>Outcome of editing a single group.</summary>
public sealed record GroupEditResult(string Name, GroupEditStatus Status);

/// <summary>Outcome status of a batch group membership operation.</summary>
public enum GroupMembershipBatchStatus
{
    /// <summary>The batch operation completed.</summary>
    Success,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
    /// <summary>The operation is not allowed on a public group.</summary>
    PublicGroup,
}

/// <summary>Result of adding or removing members from a group in batch.</summary>
public sealed record GroupMembershipBatchResult(
    GroupMembershipBatchStatus Status,
    IReadOnlyList<string> MissingUsers,
    IReadOnlyList<string> NotMembers,
    int ChangedCount);

/// <summary>Overall outcome status of a batch group credential operation.</summary>
public enum GroupCredentialBatchStatus
{
    /// <summary>The batch operation completed.</summary>
    Success,
    /// <summary>The supplied method or password input was invalid.</summary>
    InvalidInput,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
}

/// <summary>Per-user outcome status of a batch group credential operation.</summary>
public enum GroupCredentialUserStatus
{
    /// <summary>The user's credential was updated or cleared.</summary>
    Applied,
    /// <summary>The user does not exist.</summary>
    UserNotFound,
    /// <summary>The user already had a credential and overwrite was not enabled.</summary>
    AlreadyExistsSkipped,
    /// <summary>The user is not a member of the group.</summary>
    NotMember,
    /// <summary>The user had no credential to remove.</summary>
    NoCredential,
}

/// <summary>Per-user result in a batch group credential operation.</summary>
public sealed record GroupCredentialUserResult(string UserName, GroupCredentialUserStatus Status);

/// <summary>Result of setting or removing credentials for users in a group.</summary>
public sealed record GroupCredentialBatchResult(
    GroupCredentialBatchStatus Status,
    IReadOnlyList<GroupCredentialUserResult> Users);

/// <summary>Outcome status of updating a data limit on a group or member.</summary>
public enum GroupDataLimitTargetStatus
{
    /// <summary>The data limit was updated.</summary>
    Success,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
    /// <summary>The target user does not exist.</summary>
    UserNotFound,
    /// <summary>The target user is not a member of the group.</summary>
    NotMember,
}

/// <summary>Result of updating a data limit for a group or a specific member.</summary>
public sealed record GroupDataLimitResult(string GroupName, string? UserName, GroupDataLimitTargetStatus Status);

/// <summary>SQLite operations for managing groups, memberships, credentials, and group data limits.</summary>
public sealed class GroupDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Lists group summaries, optionally filtered to the specified group names.</summary>
    public async Task<IReadOnlyList<GroupSummary>> ListAsync(IReadOnlyCollection<string>? groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = db.Groups.AsNoTracking();
        if (groups is { Count: > 0 })
            query = query.Where(x => groups.Contains(x.Name));
        var rows = await query.OrderBy(x => x.Name).ToArrayAsync(cancellationToken);
        int[] groupIds = [.. rows.Select(x => x.Id)];
        var owners = await GetOwnerNamesAsync(db, rows.Select(x => x.OwnerUserId), cancellationToken);
        var members = await db.Memberships.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .GroupBy(x => x.GroupId)
            .Select(x => new { GroupId = x.Key, Count = x.Count() })
            .ToDictionaryAsync(x => x.GroupId, x => x.Count, cancellationToken);
        return [.. rows.Select(x => new GroupSummary(
            x.Id,
            x.Name,
            x.IsPublic,
            x.OwnerUserId is int id && owners.TryGetValue(id, out string? owner) ? owner : "N/A",
            members.GetValueOrDefault(x.Id),
            x.SsmBaseUri is not null,
            x.OutlineApiUrl is not null))];
    }

    /// <summary>Gets detailed information for a single group by name, or <see langword="null"/> if not found.</summary>
    public async Task<GroupDetails?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
        if (g is null)
            return null;
        var owners = await GetOwnerNamesAsync(db, [g.OwnerUserId], cancellationToken);
        int members = await db.Memberships.CountAsync(x => x.GroupId == g.Id, cancellationToken);
        return new(
            g.Id,
            g.Name,
            g.IsPublic,
            g.OwnerUserId is int id && owners.TryGetValue(id, out string? owner) ? owner : "N/A",
            g.DataLimitInBytes,
            g.PerUserDataLimitInBytes,
            g.SsmBaseUri,
            g.SsmServerMethod,
            g.SsmServerName,
            g.SsmApiVersion,
            g.OutlineApiUrl,
            g.HasOutlineServerInfo,
            g.OutlineName,
            g.OutlineHostnameForAccessKeys,
            g.OutlinePortForNewAccessKeys,
            g.OutlineMetricsEnabled,
            members);
    }

    /// <summary>Creates one or more groups with optional owner, visibility, and SSMv1 settings.</summary>
    public async Task<IReadOnlyList<GroupAddResult>> AddAsync(
        IReadOnlyCollection<string> groups,
        string? owner,
        bool? isPublic,
        Uri? ssmv1BaseUri,
        string? ssmv1ServerMethod,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? ownerId = null;
        if (!string.IsNullOrEmpty(owner))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == owner, cancellationToken);
            if (user is not null)
                ownerId = user.Id;
        }
        var results = new List<GroupAddResult>(groups.Count);
        var batchNames = new HashSet<string>(StringComparer.Ordinal);
        bool changed = false;
        foreach (string name in groups)
        {
            if (!batchNames.Add(name) || await db.Groups.AnyAsync(x => x.Name == name, cancellationToken))
            {
                results.Add(new(name, false));
                continue;
            }
            int groupId = await GroupIds.AllocateAsync(db, cancellationToken);
            db.Groups.Add(new GroupRecord
            {
                Id = groupId,
                Name = name,
                OwnerUserId = ownerId,
                IsPublic = isPublic ?? false,
                SsmBaseUri = ssmv1BaseUri?.OriginalString,
                SsmEndpointExempt = ssmv1BaseUri is not null,
                SsmServerMethod = ssmv1BaseUri is null
                    ? null
                    : string.IsNullOrEmpty(ssmv1ServerMethod)
                        ? ShadowsocksMethods.DefaultSsmv1ServerMethod
                        : ssmv1ServerMethod,
            });
            if (isPublic is true)
            {
                var users = await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken);
                foreach (string user in users)
                    db.Memberships.Add(new MembershipRecord { UserName = user, GroupId = groupId });
            }
            results.Add(new(name, true));
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    /// <summary>Edits owner, visibility, and SSMv1 settings on one or more groups.</summary>
    public async Task<IReadOnlyList<GroupEditResult>> EditAsync(
        IReadOnlyCollection<string> groups,
        string? owner,
        bool? isPublic,
        Uri? ssmv1BaseUri,
        string? ssmv1ServerMethod,
        bool unsetOwner,
        bool unsetSsmv1BaseUri,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? ownerId = null;
        if (!string.IsNullOrEmpty(owner))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == owner, cancellationToken);
            if (user is null)
                return [new(owner, GroupEditStatus.OwnerNotFound)];
            ownerId = user.Id;
        }
        var results = new List<GroupEditResult>(groups.Count);
        bool changed = false;
        foreach (string name in groups)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (g is null)
            {
                results.Add(new(name, GroupEditStatus.GroupNotFound));
                continue;
            }
            if (ssmv1ServerMethod is not null && ssmv1BaseUri is null && (unsetSsmv1BaseUri || g.SsmBaseUri is null))
            {
                results.Add(new(name, GroupEditStatus.MissingSsmv1BaseUri));
                continue;
            }
            if (ownerId is not null)
                g.OwnerUserId = ownerId;
            if (isPublic is bool value)
            {
                bool wasPublic = g.IsPublic;
                g.IsPublic = value;
                if (value && !wasPublic)
                {
                    var users = await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken);
                    var existing = await db.Memberships.AsNoTracking()
                        .Where(x => x.GroupId == g.Id)
                        .Select(x => x.UserName)
                        .ToArrayAsync(cancellationToken);
                    foreach (string user in users.Except(existing, StringComparer.Ordinal))
                        db.Memberships.Add(new MembershipRecord { UserName = user, GroupId = g.Id });
                }
            }
            if (unsetOwner)
                g.OwnerUserId = null;
            // Base URIs set by the administrator are exempt from the owner endpoint policy, even on owned groups.
            // Changing only the server method keeps the exemption of the existing base URI.
            if (ssmv1BaseUri is not null)
            {
                g.SsmBaseUri = ssmv1BaseUri.OriginalString;
                g.SsmEndpointExempt = true;
                if (ssmv1ServerMethod is null && string.IsNullOrEmpty(g.SsmServerMethod))
                    g.SsmServerMethod = ShadowsocksMethods.DefaultSsmv1ServerMethod;
            }
            if (ssmv1ServerMethod is not null)
                g.SsmServerMethod = ssmv1ServerMethod;
            if (unsetSsmv1BaseUri)
            {
                g.SsmBaseUri = null;
                g.SsmEndpointExempt = false;
                g.SsmServerMethod = null;
                g.SsmServerName = null;
                g.SsmApiVersion = null;
                await db.SsmTrafficSamples.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            }
            results.Add(new(name, GroupEditStatus.Success));
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    /// <summary>Renames a group.</summary>
    public async Task<GroupRenameStatus> RenameAsync(string oldName, string newName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Groups.AnyAsync(x => x.Name == oldName, cancellationToken))
            return GroupRenameStatus.GroupNotFound;
        if (await db.Groups.AnyAsync(x => x.Name == newName, cancellationToken))
            return GroupRenameStatus.NameConflict;
        await db.Groups.Where(x => x.Name == oldName).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return GroupRenameStatus.Success;
    }

    /// <summary>Removes one or more groups and all associated memberships, nodes, and traffic data.</summary>
    public async Task<IReadOnlyList<(string Name, bool Changed)>> RemoveAsync(IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<(string, bool)>(groups.Count);
        foreach (string name in groups)
        {
            var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (g is null)
            {
                results.Add((name, false));
                continue;
            }
            await db.Memberships.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.NodeValues.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.Nodes.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.OutlineUsage.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.OutlineKeys.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.SsmTrafficSamples.Where(x => x.GroupId == g.Id).ExecuteDeleteAsync(cancellationToken);
            await db.Groups.Where(x => x.Id == g.Id).ExecuteDeleteAsync(cancellationToken);
            results.Add((name, true));
        }
        if (results.Any(x => x.Item2))
        {
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    /// <summary>Lists all members of a group along with their credentials and data usage.</summary>
    public async Task<IReadOnlyList<GroupMember>> ListMembersAsync(string group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return [];
        var memberships = await db.Memberships.AsNoTracking()
            .Where(x => x.GroupId == groupRecord.Id)
            .OrderBy(x => x.UserName)
            .ToArrayAsync(cancellationToken);
        var ssm = await new TrafficDatabase(options).GetSsmGroupAsync(group, TrafficRange.All, cancellationToken);
        var keys = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupId == groupRecord.Id)
            .Select(x => new { x.Id, x.Name })
            .ToArrayAsync(cancellationToken);
        var usage = await db.OutlineUsage.AsNoTracking()
            .Where(x => x.GroupId == groupRecord.Id)
            .ToDictionaryAsync(x => x.KeyId, x => x.Bytes, cancellationToken);
        var outlineByName = keys
            .Select(x => (x.Name, KeyId: TrafficDatabase.ParseKeyId(x.Id)))
            .Where(x => x.KeyId.HasValue)
            .GroupBy(x => x.Name, StringComparer.Ordinal)
            .ToDictionary(
                x => x.Key,
                x => x.Aggregate(0UL, (sum, key) => sum + usage.GetValueOrDefault(key.KeyId!.Value)),
                StringComparer.Ordinal);
        var userNames = memberships.Select(x => x.UserName).ToArray();
        var usersByName = userNames.Length == 0
            ? new Dictionary<string, (int Id, ulong PerGroupDataLimitInBytes)>(StringComparer.Ordinal)
            : (await db.Users.AsNoTracking()
                .Where(x => userNames.Contains(x.Name))
                .Select(x => new { x.Id, x.Name, x.PerGroupDataLimitInBytes })
                .ToArrayAsync(cancellationToken))
                .ToDictionary(x => x.Name, x => (x.Id, x.PerGroupDataLimitInBytes), StringComparer.Ordinal);
        return [.. memberships.Select(membership =>
        {
            bool hasUser = usersByName.TryGetValue(membership.UserName, out var userInfo);
            ulong ssmBytes = hasUser
                ? ssm?.Users
                    .Where(x => x.UserId == userInfo.Id)
                    .Aggregate(0UL, (sum, x) => sum + x.Counters.TotalBytes) ?? 0UL
                : 0UL;
            ulong outlineBytes = outlineByName.GetValueOrDefault(membership.UserName);
            ulong used = ssmBytes + outlineBytes;
            ulong userPerGroupLimit = hasUser ? userInfo.PerGroupDataLimitInBytes : 0UL;
            ulong limit = membership.DataLimitInBytes > 0
                ? membership.DataLimitInBytes
                : userPerGroupLimit > 0
                    ? userPerGroupLimit
                    : groupRecord.PerUserDataLimitInBytes;
            return new GroupMember(
                membership.UserName,
                membership.Method,
                membership.Password,
                membership.DataLimitInBytes,
                used,
                limit > used ? limit - used : 0UL);
        })];
    }

    /// <summary>Adds selected users or all users to a non-public group.</summary>
    public async Task<GroupMembershipBatchResult> AddMembersAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return new(GroupMembershipBatchStatus.GroupNotFound, [], [], 0);
        if (g.IsPublic)
            return new(GroupMembershipBatchStatus.PublicGroup, [], [], 0);
        var names = allUsers
            ? await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. users.Distinct(StringComparer.Ordinal)];
        var missingUsers = new List<string>();
        int changedCount = 0;
        foreach (string user in names)
        {
            if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == user, cancellationToken))
            {
                missingUsers.Add(user);
                continue;
            }
            if (await db.Memberships.AnyAsync(x => x.UserName == user && x.GroupId == g.Id, cancellationToken))
                continue;
            db.Memberships.Add(new MembershipRecord { UserName = user, GroupId = g.Id });
            changedCount++;
        }
        if (changedCount > 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(GroupMembershipBatchStatus.Success, missingUsers, [], changedCount);
    }

    /// <summary>Removes selected users or all users from a non-public group.</summary>
    public async Task<GroupMembershipBatchResult> RemoveMembersAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return new(GroupMembershipBatchStatus.GroupNotFound, [], [], 0);
        if (g.IsPublic)
            return new(GroupMembershipBatchStatus.PublicGroup, [], [], 0);
        var missingUsers = new List<string>();
        var notMembers = new List<string>();
        MembershipRecord[] memberships;
        if (allUsers)
        {
            memberships = await db.Memberships.Where(x => x.GroupId == g.Id).ToArrayAsync(cancellationToken);
        }
        else
        {
            string[] distinct = [.. users.Distinct(StringComparer.Ordinal)];
            var existingUsers = (await db.Users.AsNoTracking()
                .Where(x => distinct.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
            memberships = await db.Memberships
                .Where(x => x.GroupId == g.Id && distinct.Contains(x.UserName))
                .ToArrayAsync(cancellationToken);
            var memberSet = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);
            foreach (string user in distinct)
            {
                if (!existingUsers.Contains(user))
                    missingUsers.Add(user);
                else if (!memberSet.Contains(user))
                    notMembers.Add(user);
            }
        }
        db.Memberships.RemoveRange(memberships);
        if (memberships.Length != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(GroupMembershipBatchStatus.Success, missingUsers, notMembers, memberships.Length);
    }

    /// <summary>Sets or generates Shadowsocks credentials for selected users or all users in a group.</summary>
    public async Task<GroupCredentialBatchResult> SetCredentialAsync(
        string group,
        string method,
        string password,
        IReadOnlyCollection<string> users,
        bool allUsers,
        bool generate,
        bool overwrite,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(method) || (!generate && string.IsNullOrEmpty(password)))
            return new(GroupCredentialBatchStatus.InvalidInput, []);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return new(GroupCredentialBatchStatus.GroupNotFound, []);
        var names = allUsers
            ? await db.Users.AsNoTracking().OrderBy(x => x.Name).Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. users.Distinct(StringComparer.Ordinal)];
        var userResults = new List<GroupCredentialUserResult>(names.Length);
        bool changed = false;
        foreach (string user in names)
        {
            var membership = await db.Memberships.SingleOrDefaultAsync(x => x.UserName == user && x.GroupId == g.Id, cancellationToken);
            if (membership is null)
            {
                if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == user, cancellationToken))
                {
                    userResults.Add(new(user, GroupCredentialUserStatus.UserNotFound));
                    continue;
                }
                membership = new MembershipRecord { UserName = user, GroupId = g.Id };
                db.Memberships.Add(membership);
            }
            if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password) && !overwrite)
            {
                userResults.Add(new(user, GroupCredentialUserStatus.AlreadyExistsSkipped));
                continue;
            }
            membership.Method = method;
            membership.Password = generate ? CredentialGenerator.GeneratePassword(method) : password;
            userResults.Add(new(user, GroupCredentialUserStatus.Applied));
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(GroupCredentialBatchStatus.Success, userResults);
    }

    /// <summary>Clears Shadowsocks credentials for selected users or all users in a group.</summary>
    public async Task<GroupCredentialBatchResult> RemoveCredentialsAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return new(GroupCredentialBatchStatus.GroupNotFound, []);
        var userResults = new List<GroupCredentialUserResult>();
        bool changed = false;
        if (allUsers)
        {
            var memberships = await db.Memberships
                .Where(x => x.GroupId == g.Id)
                .OrderBy(x => x.UserName)
                .ToArrayAsync(cancellationToken);
            foreach (var membership in memberships)
            {
                if (string.IsNullOrEmpty(membership.Method) && string.IsNullOrEmpty(membership.Password))
                {
                    userResults.Add(new(membership.UserName, GroupCredentialUserStatus.NoCredential));
                    continue;
                }
                membership.Method = "";
                membership.Password = "";
                userResults.Add(new(membership.UserName, GroupCredentialUserStatus.Applied));
                changed = true;
            }
        }
        else
        {
            string[] distinct = [.. users.Distinct(StringComparer.Ordinal)];
            var existingUsers = (await db.Users.AsNoTracking()
                .Where(x => distinct.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
            var memberships = await db.Memberships
                .Where(x => x.GroupId == g.Id && distinct.Contains(x.UserName))
                .ToDictionaryAsync(x => x.UserName, StringComparer.Ordinal, cancellationToken);
            foreach (string user in distinct)
            {
                if (!existingUsers.Contains(user))
                {
                    userResults.Add(new(user, GroupCredentialUserStatus.UserNotFound));
                    continue;
                }
                if (!memberships.TryGetValue(user, out var membership))
                {
                    userResults.Add(new(user, GroupCredentialUserStatus.NotMember));
                    continue;
                }
                if (string.IsNullOrEmpty(membership.Method) && string.IsNullOrEmpty(membership.Password))
                {
                    userResults.Add(new(user, GroupCredentialUserStatus.NoCredential));
                    continue;
                }
                membership.Method = "";
                membership.Password = "";
                userResults.Add(new(user, GroupCredentialUserStatus.Applied));
                changed = true;
            }
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(GroupCredentialBatchStatus.Success, userResults);
    }

    /// <summary>Gets custom per-user data limits configured on memberships or Outline keys in a group.</summary>
    public async Task<IReadOnlyList<(string UserName, ulong DataLimitInBytes)>> GetCustomDataLimitsAsync(string group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        int? groupId = await GroupIds.ResolveAsync(db, group, cancellationToken);
        if (groupId is null)
            return [];
        var membershipLimits = await db.Memberships.AsNoTracking()
            .Where(x => x.GroupId == groupId && x.DataLimitInBytes != 0UL)
            .OrderBy(x => x.UserName)
            .Select(x => new { x.UserName, x.DataLimitInBytes })
            .ToArrayAsync(cancellationToken);
        var byUser = new SortedDictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var item in membershipLimits)
            byUser[item.UserName] = item.DataLimitInBytes;
        var outlineLimits = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupId == groupId && x.DataLimit != null && x.DataLimit != 0UL)
            .OrderBy(x => x.Position)
            .Select(x => new { x.Name, Limit = x.DataLimit!.Value })
            .ToArrayAsync(cancellationToken);
        foreach (var item in outlineLimits)
            byUser.TryAdd(item.Name, item.Limit);
        return [.. byUser.Select(x => (x.Key, x.Value))];
    }

    /// <summary>Gets aggregated data usage for a group and its members, or <see langword="null"/> if the group does not exist.</summary>
    public async Task<GroupDataUsage?> GetDataUsageAsync(string group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return null;
        var members = await ListMembersAsync(group, cancellationToken);
        var usage = (await new TrafficDatabase(options).ListGroupUsageAsync(TrafficRange.All, cancellationToken))
            .FirstOrDefault(x => string.Equals(x.Group, group, StringComparison.Ordinal));
        ulong bytesUsed = usage?.CombinedBytes ?? members.Aggregate(0UL, (sum, member) => sum + member.BytesUsed);
        ulong bytesRemaining = g.DataLimitInBytes > bytesUsed ? g.DataLimitInBytes - bytesUsed : 0UL;
        return new(
            group,
            bytesUsed,
            bytesRemaining,
            g.DataLimitInBytes,
            [.. members.Select(x => (x.UserName, x.BytesUsed, x.BytesRemaining))]);
    }

    /// <summary>Sets global, default per-user, or member-specific data limits on one or more groups.</summary>
    public async Task<IReadOnlyList<GroupDataLimitResult>> SetDataLimitAsync(
        IReadOnlyCollection<string> groups,
        ulong? global,
        ulong? perUser,
        IReadOnlyCollection<string> users,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var results = new List<GroupDataLimitResult>();
        bool changed = false;
        HashSet<string>? existingUsers = null;
        if (perUser is not null && users.Count > 0)
        {
            string[] distinctUsers = [.. users.Distinct(StringComparer.Ordinal)];
            existingUsers = (await db.Users.AsNoTracking()
                .Where(x => distinctUsers.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
        }
        foreach (string name in groups)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (g is null)
            {
                results.Add(new(name, null, GroupDataLimitTargetStatus.GroupNotFound));
                continue;
            }
            if (global is ulong value)
            {
                g.DataLimitInBytes = value;
                changed = true;
            }
            if (perUser is not ulong limit)
            {
                results.Add(new(name, null, GroupDataLimitTargetStatus.Success));
                continue;
            }
            if (users.Count == 0)
            {
                g.PerUserDataLimitInBytes = limit;
                changed = true;
                results.Add(new(name, null, GroupDataLimitTargetStatus.Success));
                continue;
            }
            foreach (string user in users.Distinct(StringComparer.Ordinal))
            {
                if (!existingUsers!.Contains(user))
                {
                    results.Add(new(name, user, GroupDataLimitTargetStatus.UserNotFound));
                    continue;
                }
                int updated = await db.Memberships.Where(x => x.UserName == user && x.GroupId == g.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DataLimitInBytes, limit), cancellationToken);
                if (updated == 0)
                    results.Add(new(name, user, GroupDataLimitTargetStatus.NotMember));
                else
                {
                    changed = true;
                    results.Add(new(name, user, GroupDataLimitTargetStatus.Success));
                }
            }
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return results;
    }

    private static async Task<Dictionary<int, string>> GetOwnerNamesAsync(StorageContext db, IEnumerable<int?> ids, CancellationToken cancellationToken)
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
