using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.SSMv1;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Represents an authenticated owner user.</summary>
public sealed record OwnedUser(int Id, string Name, string DeliverySecret);

/// <summary>Summarizes a group owned by a user.</summary>
public sealed record OwnedGroupInfo(int Id, string Name, bool IsPublic, int? OwnerUserId);

/// <summary>Describes a member of an owned group, including credential and usage details.</summary>
public sealed record OwnedMemberInfo(
    string UserName,
    bool HasCredential,
    string? Method,
    string? Password,
    long DataLimitInBytes,
    long BytesUsed,
    long BytesRemaining);

/// <summary>Contains visibility and member details for an owned group.</summary>
public sealed record OwnedGroupDetails(string Group, bool IsPublic, IReadOnlyList<OwnedMemberInfo> Members);

/// <summary>Describes an owned node along with its group name and unique identifier.</summary>
public sealed record OwnedNodeInfo(string Group, string Name, Guid Id, OwnedNodeDetails Details);

/// <summary>
/// Owner-scoped database operations. Each method reads or writes only the rows belonging
/// to the authenticated owner and the target resource; no global session is constructed.
/// </summary>
public sealed class OwnedResourceDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Resolves the owner user linked to a Telegram user ID.</summary>
    public async Task<OwnedUser?> ResolveTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from association in db.BotAssociations.AsNoTracking()
                      join user in db.Users.AsNoTracking() on association.UserId equals user.Id
                      where association.TelegramUserId == telegramUserId
                      select new OwnedUser(user.Id, user.Name, user.DeliverySecret))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Resolves the owner user associated with a management token hash.</summary>
    public async Task<OwnedUser?> ResolveBearerAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from token in db.ManagementTokens.AsNoTracking()
                      join user in db.Users.AsNoTracking() on token.UserId equals user.Id
                      where token.Hash == tokenHash
                      select new OwnedUser(user.Id, user.Name, user.DeliverySecret))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Removes the Telegram association for a Telegram user ID.</summary>
    public async Task<TelegramAssociationResult> UnlinkAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int removed = await db.BotAssociations.Where(x => x.TelegramUserId == telegramUserId)
            .ExecuteDeleteAsync(cancellationToken);
        if (removed != 0)
            await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed != 0 ? TelegramAssociationResult.Success : TelegramAssociationResult.NotLinked;
    }

    /// <summary>Renames the specified user and updates cached Outline keys.</summary>
    public async Task<OwnedResourceResult> RenameUserAsync(int userId, string newName, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, cancellationToken);
        if (user is null)
            return OwnedResourceResult.UserNotFound;
        if (await db.Users.AnyAsync(x => x.Name == newName, cancellationToken)
            || await db.OutlineKeys.AnyAsync(x => x.Name == newName, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Users.Where(x => x.Id == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        var allowedGroupIds = db.Memberships.Where(x => x.UserId == userId).Select(x => x.GroupId)
            .Concat(db.Groups.Where(x => x.OwnerUserId == userId).Select(x => x.Id));
        await db.OutlineKeys.Where(x => x.Name == user.Name && allowedGroupIds.Contains(x.GroupId))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Lists all groups owned by the specified user.</summary>
    public async Task<IReadOnlyList<OwnedGroupInfo>> ListGroupsAsync(int userId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking()
            .Where(x => x.OwnerUserId == userId)
            .OrderBy(x => x.Name)
            .Select(x => new OwnedGroupInfo(x.Id, x.Name, x.IsPublic, x.OwnerUserId))
            .ToArrayAsync(cancellationToken);
    }

    /// <summary>Lists all nodes owned by the specified user.</summary>
    public async Task<IReadOnlyList<OwnedNodeInfo>> ListNodesAsync(int userId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var rows = await (from node in db.Nodes.AsNoTracking()
                          join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                          where node.OwnerUserId == userId
                          orderby g.Name, node.Name
                          select new { Node = node, GroupName = g.Name })
            .ToArrayAsync(cancellationToken);
        int[] groupIds = [.. rows.Select(row => row.Node.GroupId).Distinct()];
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        return [.. rows.Select(row => ToNodeInfo(row.Node, row.GroupName, values))];
    }

    /// <summary>Gets an owned group by name.</summary>
    public async Task<OwnedGroupInfo?> GetGroupAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null ? null : await GetGroupAsync(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Gets an owned group by numeric group ID.</summary>
    public async Task<OwnedGroupInfo?> GetGroupAsync(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == groupId, cancellationToken);
        if (group is null)
            return null;
        return group.OwnerUserId == userId
            ? new(group.Id, group.Name, group.IsPublic, group.OwnerUserId)
            : throw new UnauthorizedAccessException("The group is owned by another user.");
    }

    /// <summary>Creates a new group owned by the specified user.</summary>
    public async Task<OwnedResourceResult> CreateGroupAsync(int userId, string groupName, bool isPublic, CancellationToken cancellationToken = default) =>
        (await CreateGroupWithIdAsync(userId, groupName, isPublic, cancellationToken)).Result;

    /// <summary>Creates a new group owned by the specified user and returns its allocated group ID.</summary>
    public async Task<(OwnedResourceResult Result, int? GroupId)> CreateGroupWithIdAsync(
        int userId,
        string groupName,
        bool isPublic,
        CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(groupName))
            return (OwnedResourceResult.InvalidInput, null);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        if (await GroupNameExistsAsync(db, groupName, cancellationToken))
            return (OwnedResourceResult.Conflict, null);

        var group = new GroupRecord { Name = groupName, OwnerUserId = userId, IsPublic = isPublic };
        db.Groups.Add(group);
        await db.SaveChangesAsync(cancellationToken);
        if (isPublic)
            await AddPublicMembershipsAsync(db, group.Id, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (OwnedResourceResult.Success, group.Id);
    }

    /// <summary>Renames an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> RenameGroupAsync(int userId, string groupName, string newName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await RenameGroupAsync(userId, groupId.Value, newName, cancellationToken);
    }

    /// <summary>Renames an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> RenameGroupAsync(int userId, int groupId, string newName, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        if (await GroupNameExistsAsync(db, newName, cancellationToken))
            return OwnedResourceResult.Conflict;
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.OwnerUserId != userId, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Groups.Where(x => x.Id == groupId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Deletes an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> DeleteGroupAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await DeleteGroupAsync(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Deletes an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> DeleteGroupAsync(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.OwnerUserId != userId, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Memberships.Where(x => x.GroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await db.Groups.Where(x => x.Id == groupId).ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Gets membership and usage details for an owned group identified by name.</summary>
    public async Task<OwnedGroupDetails?> GetGroupMembersAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null ? null : await GetGroupMembersAsync(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Gets membership and usage details for an owned group identified by numeric group ID.</summary>
    public async Task<OwnedGroupDetails?> GetGroupMembersAsync(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Id == groupId, cancellationToken);
        if (group is null)
            return null;
        if (group.OwnerUserId != userId)
            throw new UnauthorizedAccessException("The group is owned by another user.");

        var rows = group.IsPublic
            ? await (from user in db.Users.AsNoTracking()
                     join membership in db.Memberships.AsNoTracking()
                         on new { UserId = user.Id, GroupId = groupId }
                         equals new { membership.UserId, membership.GroupId } into memberships
                     from membership in memberships.DefaultIfEmpty()
                     orderby user.Name
                     select new MemberRow(user.Name, membership == null ? null : membership.Method,
                         membership == null ? null : membership.Password,
                         membership == null ? 0L : membership.DataLimitInBytes))
                .ToArrayAsync(cancellationToken)
            : await (from membership in db.Memberships.AsNoTracking()
                     join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
                     where membership.GroupId == groupId
                     orderby user.Name
                     select new MemberRow(user.Name, membership.Method, membership.Password, membership.DataLimitInBytes))
                .ToArrayAsync(cancellationToken);

        var groupUsage = await TrafficDatabase.GetGroupUsageAsync(db, groupId, TrafficRange.All, cancellationToken);
        var usageByName = groupUsage?.Members.ToDictionary(x => x.UserName, StringComparer.Ordinal)
            ?? [with(StringComparer.Ordinal)];
        var result = new OwnedGroupDetails(group.Name, group.IsPublic, [.. rows.Select(x =>
        {
            var usage = usageByName.GetValueOrDefault(x.UserName);
            return new OwnedMemberInfo(
                x.UserName,
                !string.IsNullOrEmpty(x.Method) && !string.IsNullOrEmpty(x.Password),
                string.IsNullOrEmpty(x.Method) ? null : x.Method,
                string.IsNullOrEmpty(x.Password) ? null : x.Password,
                x.DataLimitInBytes,
                usage?.LifetimeBytesUsed ?? 0L,
                usage?.BytesRemaining ?? 0L);
        })]);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// Generates credentials for the selected users. A private-group owner may target users
    /// who are not yet members; the membership is created, matching the CLI behavior.
    /// </summary>
    public async Task<OwnedResourceResult> GenerateCredentialsAsync(
        int userId,
        string groupName,
        string method,
        IReadOnlyList<string>? userNames,
        bool allUsers,
        bool overwriteExisting,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await GenerateCredentialsAsync(userId, groupId.Value, method, userNames, allUsers, overwriteExisting, cancellationToken);
    }

    /// <summary>Generates credentials for the selected users in an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> GenerateCredentialsAsync(
        int userId,
        int groupId,
        string method,
        IReadOnlyList<string>? userNames,
        bool allUsers,
        bool overwriteExisting,
        CancellationToken cancellationToken = default)
    {
        if (!ShadowsocksMethods.TryNormalize(method, out var normalizedMethod))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;

        var userQuery = db.Users.AsNoTracking();
        var membershipQuery = db.Memberships.Where(x => x.GroupId == groupId);
        string[] targetNames = [.. (userNames ?? []).Distinct(StringComparer.Ordinal)];
        if (!allUsers)
        {
            if (targetNames.Length == 0)
                return OwnedResourceResult.InvalidInput;
            userQuery = userQuery.Where(x => targetNames.Contains(x.Name));
            membershipQuery = membershipQuery.Where(x => userQuery.Any(user => user.Id == x.UserId));
        }

        var targetUsers = await userQuery.OrderBy(x => x.Id).Select(x => new { x.Id, x.Name }).ToArrayAsync(cancellationToken);
        if (!allUsers && targetUsers.Length != targetNames.Length)
            return OwnedResourceResult.NotFound;
        var memberships = await membershipQuery.ToDictionaryAsync(x => x.UserId, cancellationToken);
        HashSet<string>? usedRemoteNames = null;
        foreach (var target in targetUsers)
        {
            if (!memberships.TryGetValue(target.Id, out var membership))
            {
                usedRemoteNames ??= await MembershipRemoteNames.LoadGroupAsync(db, groupId, cancellationToken);
                membership = MembershipRemoteNames.Create(target.Id, groupId, target.Name, usedRemoteNames);
                db.Memberships.Add(membership);
            }
            else if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password) && !overwriteExisting)
            {
                continue;
            }
            membership.Method = normalizedMethod;
            membership.Password = CredentialGenerator.GeneratePassword(normalizedMethod);
        }
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Lists user passwords for members with credentials in an owned group identified by name.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ListUserPsksAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? new Dictionary<string, string>()
            : await ListUserPsksAsync(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Lists user passwords for members with credentials in an owned group identified by numeric group ID.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ListUserPsksAsync(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return new Dictionary<string, string>();
        return await (from membership in db.Memberships.AsNoTracking()
                      join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
                      where membership.GroupId == groupId && membership.Method != "" && membership.Password != ""
                      orderby user.Name
                      select new { user.Name, membership.Password })
            .ToDictionaryAsync(x => x.Name, x => x.Password, cancellationToken);
    }

    /// <summary>
    /// Sets a credential. Unlike the previous owner API, a private-group owner may add a
    /// user who is not yet a member; this matches the CLI's add-credential behavior.
    /// </summary>
    public async Task<OwnedResourceResult> SetMemberCredentialAsync(
        int userId,
        string groupName,
        string userName,
        string? method,
        string? password,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await SetMemberCredentialAsync(userId, groupId.Value, userName, method, password, cancellationToken);
    }

    /// <summary>Sets a member's credential in an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> SetMemberCredentialAsync(
        int userId,
        int groupId,
        string userName,
        string? method,
        string? password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(userName) ||
            !ShadowsocksMethods.TryNormalize(method, out var normalizedMethod) ||
            !ShadowsocksMethods.IsValidPassword(password))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        int? targetUserId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (targetUserId is null)
            return OwnedResourceResult.NotFound;

        var membership = await db.Memberships.SingleOrDefaultAsync(
            x => x.UserId == targetUserId.Value && x.GroupId == groupId, cancellationToken);
        if (membership is null)
        {
            var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId, cancellationToken);
            membership = MembershipRemoteNames.Create(targetUserId.Value, groupId, userName, usedRemoteNames);
            db.Memberships.Add(membership);
        }
        membership.Method = normalizedMethod;
        membership.Password = password;
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Clears a member's credential in an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> RemoveMemberCredentialAsync(
        int userId,
        string groupName,
        string userName,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await RemoveMemberCredentialAsync(userId, groupId.Value, userName, cancellationToken);
    }

    /// <summary>Clears a member's credential in an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> RemoveMemberCredentialAsync(
        int userId,
        int groupId,
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(userName))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        int? targetUserId = await db.Users.AsNoTracking()
            .Where(x => x.Name == userName)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (targetUserId is null)
            return OwnedResourceResult.NotFound;

        var membership = await db.Memberships.SingleOrDefaultAsync(
            x => x.UserId == targetUserId.Value && x.GroupId == groupId, cancellationToken);
        if (membership is null)
        {
            if (group!.IsPublic)
                return OwnedResourceResult.Success;
            return OwnedResourceResult.NotFound;
        }
        membership.Method = "";
        membership.Password = "";
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Adds members to a private owned group identified by name.</summary>
    public async Task<OwnedResourceResult> AddMembersAsync(int userId, string groupName, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await AddMembersAsync(userId, groupId.Value, userNames, cancellationToken);
    }

    /// <summary>Adds members to a private owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> AddMembersAsync(int userId, int groupId, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        if (userNames is null)
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.IsPublic)
            return OwnedResourceResult.Conflict;

        var distinct = userNames.Distinct(StringComparer.Ordinal).ToArray();
        var existingUsers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string[] chunk in distinct.Chunk(500))
        {
            var found = await db.Users.AsNoTracking()
                .Where(x => chunk.Contains(x.Name))
                .Select(x => new { x.Name, x.Id })
                .ToArrayAsync(cancellationToken);
            foreach (var item in found)
                existingUsers[item.Name] = item.Id;
        }
        if (distinct.Any(x => !existingUsers.ContainsKey(x)))
            return OwnedResourceResult.NotFound;

        int[] targetIds = [.. distinct.Select(x => existingUsers[x])];
        var existingMemberIds = new HashSet<int>();
        foreach (int[] chunk in targetIds.Chunk(500))
        {
            existingMemberIds.UnionWith(await db.Memberships.AsNoTracking()
                .Where(x => x.GroupId == groupId && chunk.Contains(x.UserId))
                .Select(x => x.UserId)
                .ToArrayAsync(cancellationToken));
        }
        var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId, cancellationToken);
        foreach (string targetUserName in distinct)
        {
            int targetUserId = existingUsers[targetUserName];
            if (!existingMemberIds.Contains(targetUserId))
                db.Memberships.Add(MembershipRemoteNames.Create(targetUserId, groupId, targetUserName, usedRemoteNames));
        }
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Removes members from a private owned group identified by name.</summary>
    public async Task<OwnedResourceResult> RemoveMembersAsync(int userId, string groupName, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await RemoveMembersAsync(userId, groupId.Value, userNames, cancellationToken);
    }

    /// <summary>Removes members from a private owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> RemoveMembersAsync(int userId, int groupId, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        if (userNames is null)
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.IsPublic)
            return OwnedResourceResult.Conflict;

        var distinct = userNames.Distinct(StringComparer.Ordinal).ToArray();
        var targetIds = new List<int>(distinct.Length);
        foreach (string[] chunk in distinct.Chunk(500))
            targetIds.AddRange(await db.Users.AsNoTracking().Where(x => chunk.Contains(x.Name)).Select(x => x.Id).ToArrayAsync(cancellationToken));
        if (targetIds.Count != distinct.Length)
            return OwnedResourceResult.NotFound;
        foreach (int[] chunk in targetIds.Chunk(500))
        {
            await db.Memberships.Where(x => x.GroupId == groupId && chunk.Contains(x.UserId))
                .ExecuteDeleteAsync(cancellationToken);
        }
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Sets whether an owned group identified by name is public.</summary>
    public async Task<OwnedResourceResult> SetVisibilityAsync(int userId, string groupName, bool isPublic, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await SetVisibilityAsync(userId, groupId.Value, isPublic, cancellationToken);
    }

    /// <summary>Sets whether an owned group identified by numeric group ID is public.</summary>
    public async Task<OwnedResourceResult> SetVisibilityAsync(int userId, int groupId, bool isPublic, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        group!.IsPublic = isPublic;
        await db.SaveChangesAsync(cancellationToken);
        if (isPublic)
            await AddPublicMembershipsAsync(db, groupId, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    private async Task<int?> ResolveGroupIdAsync(string groupName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(groupName))
            return null;
        await using var db = new StorageContext(options);
        return await GroupIds.ResolveAsync(db, groupName, cancellationToken);
    }

    private static async Task<(OwnedResourceResult result, GroupRecord? group)> GetOwnedGroupAsync(
        StorageContext db,
        int userId,
        int groupId,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Id == groupId, cancellationToken);
        if (group is null)
            return (OwnedResourceResult.NotFound, null);
        return group.OwnerUserId == userId
            ? (OwnedResourceResult.Success, group)
            : (OwnedResourceResult.Forbidden, null);
    }

    private static async Task<bool> GroupNameExistsAsync(StorageContext db, string name, CancellationToken cancellationToken) =>
        await db.Groups.AnyAsync(x => x.Name == name, cancellationToken);

    private static async Task AddPublicMembershipsAsync(StorageContext db, int groupId, CancellationToken cancellationToken)
    {
        var missing = await (from user in db.Users.AsNoTracking()
                             where !db.Memberships.Any(x => x.GroupId == groupId && x.UserId == user.Id)
                             orderby user.Id
                             select new { user.Id, user.Name }).ToArrayAsync(cancellationToken);
        if (missing.Length == 0)
            return;
        var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId, cancellationToken);
        foreach (var missingUser in missing)
            db.Memberships.Add(MembershipRemoteNames.Create(missingUser.Id, groupId, missingUser.Name, usedRemoteNames));
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>Creates a node in an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> CreateNodeAsync(
        int userId,
        string groupName,
        string nodeName,
        OwnedNodeDetails details,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : (await CreateNodeAsync(userId, groupId.Value, nodeName, details, cancellationToken)).Result;
    }

    /// <summary>Creates a node in an owned group identified by numeric group ID and returns its allocated UUID.</summary>
    public async Task<(OwnedResourceResult Result, Guid? NodeId)> CreateNodeAsync(
        int userId,
        int groupId,
        string nodeName,
        OwnedNodeDetails details,
        CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(nodeName) || !IsValidDetails(details))
            return (OwnedResourceResult.InvalidInput, null);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return (result, null);
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == nodeName, cancellationToken))
            return (OwnedResourceResult.Conflict, null);

        Guid nodeId = Guid.CreateVersion7();
        db.Nodes.Add(new NodeRecord
        {
            GroupId = groupId,
            Name = nodeName,
            Uuid = nodeId,
            Host = details.Host,
            Port = details.Port,
            Plugin = details.Plugin,
            PluginVersion = details.PluginVersion,
            PluginOpts = details.PluginOptions,
            PluginArguments = details.PluginArguments,
            Deactivated = details.Deactivated,
            OwnerUserId = userId,
        });
        AddNodeValues(db, nodeName, groupId, details);
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (OwnedResourceResult.Success, nodeId);
    }

    /// <summary>Replaces all details of an owned node identified by group and node name.</summary>
    public async Task<OwnedResourceResult> UpdateNodeAsync(
        int userId,
        string groupName,
        string nodeName,
        OwnedNodeDetails details,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        var entity = node!;
        await ApplyNodeDetailsAsync(db, entity, nodeName, details, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Applies a partial update to an owned node identified by group and node name.</summary>
    public async Task<OwnedResourceResult> UpdateNodeAsync(
        int userId,
        string groupName,
        string nodeName,
        OwnedNodePatch patch,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => x.GroupId == node!.GroupId && x.NodeName == nodeName)
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        var current = ToNodeInfo(node!, groupName, values).Details;
        var details = new OwnedNodeDetails(
            patch.Host ?? current.Host,
            patch.Port ?? current.Port,
            patch.Plugin is null ? current.Plugin : EmptyToNull(patch.Plugin),
            patch.PluginVersion is null ? current.PluginVersion : EmptyToNull(patch.PluginVersion),
            patch.PluginOptions is null ? current.PluginOptions : EmptyToNull(patch.PluginOptions),
            patch.PluginArguments is null ? current.PluginArguments : EmptyToNull(patch.PluginArguments),
            patch.Deactivated ?? current.Deactivated,
            patch.Tags ?? current.Tags,
            patch.IdentityPsks ?? current.IdentityPsks);
        if (!IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        await ApplyNodeDetailsAsync(db, node!, nodeName, details, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Renames an owned node identified by group and node name.</summary>
    public async Task<OwnedResourceResult> RenameNodeAsync(int userId, string groupName, string nodeName, string newName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        int groupId = node!.GroupId;
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == newName, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.NodeValues.Where(x => x.GroupId == groupId && x.NodeName == nodeName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NodeName, newName), cancellationToken);
        await db.Nodes.Where(x => x.GroupId == groupId && x.Name == nodeName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Deletes an owned node identified by group and node name.</summary>
    public async Task<OwnedResourceResult> DeleteNodeAsync(int userId, string groupName, string nodeName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        await db.Nodes.Where(x => x.GroupId == node!.GroupId && x.Name == nodeName).ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Gets an owned node identified by group and node name.</summary>
    public async Task<OwnedNodeInfo?> GetNodeAsync(int userId, string groupName, string nodeName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var (result, node) = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return null;
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => x.GroupId == node!.GroupId && x.NodeName == nodeName)
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        return ToNodeInfo(node!, groupName, values);
    }

    /// <summary>Gets the SSMv1 server settings for an owned group identified by name.</summary>
    public async Task<Ssmv1ServerDetails?> GetSsmv1Async(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null ? null : await GetSsmv1Async(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Gets the SSMv1 server settings for an owned group identified by numeric group ID.</summary>
    public async Task<Ssmv1ServerDetails?> GetSsmv1Async(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Id == groupId, cancellationToken);
        if (group is null)
            return null;
        if (group.OwnerUserId != userId)
            throw new UnauthorizedAccessException("The group is owned by another user.");
        if (group.SsmBaseUri is null || group.SsmServerMethod is null)
            return null;
        return new(group.SsmBaseUri, group.SsmServerMethod, group.SsmServerName, group.SsmApiVersion);
    }

    /// <summary>Configures or updates the SSMv1 server settings for an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> SetSsmv1Async(
        int userId,
        string groupName,
        string? baseUri,
        string? serverMethod,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await SetSsmv1Async(userId, groupId.Value, baseUri, serverMethod, cancellationToken);
    }

    /// <summary>Configures or updates the SSMv1 server settings for an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> SetSsmv1Async(
        int userId,
        int groupId,
        string? baseUri,
        string? serverMethod,
        CancellationToken cancellationToken = default)
    {
        if (baseUri is null && serverMethod is null)
            return OwnedResourceResult.InvalidInput;
        Uri? uri = null;
        if (baseUri is not null && !TryParseSsmv1BaseUri(baseUri, out uri))
            return OwnedResourceResult.InvalidInput;
        if (serverMethod is not null && !IsValidServerMethod(serverMethod))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        var ownedGroup = group!;
        if (baseUri is null && ownedGroup.SsmBaseUri is null)
            return OwnedResourceResult.InvalidInput;
        if (serverMethod is null && ownedGroup.SsmServerMethod is null)
            return OwnedResourceResult.InvalidInput;
        // A base URI chosen by the owner is never exempt. Changing only the server method keeps
        // the existing base URI and its exemption, which may have been granted by the administrator.
        if (baseUri is not null)
        {
            ownedGroup.SsmBaseUri = uri!.AbsoluteUri;
            ownedGroup.SsmEndpointExempt = false;
        }
        if (serverMethod is not null)
            ownedGroup.SsmServerMethod = serverMethod;
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Removes the SSMv1 server configuration and its traffic samples from an owned group identified by name.</summary>
    public async Task<OwnedResourceResult> RemoveSsmv1Async(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? OwnedResourceResult.NotFound
            : await RemoveSsmv1Async(userId, groupId.Value, cancellationToken);
    }

    /// <summary>Removes the SSMv1 server configuration and its traffic samples from an owned group identified by numeric group ID.</summary>
    public async Task<OwnedResourceResult> RemoveSsmv1Async(int userId, int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, group) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        group!.SsmBaseUri = null;
        group.SsmEndpointExempt = false;
        group.SsmServerMethod = null;
        group.SsmServerName = null;
        group.SsmApiVersion = null;
        await db.SsmTrafficSamples.Where(x => x.GroupId == groupId).ExecuteDeleteAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Deletes SSMv1 traffic samples in the given range for an owned group identified by name.</summary>
    public async Task<(OwnedResourceResult Result, int RemovedSamples)> DeleteGroupTrafficAsync(
        int userId,
        string groupName,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        int? groupId = await ResolveGroupIdAsync(groupName, cancellationToken);
        return groupId is null
            ? (OwnedResourceResult.NotFound, 0)
            : await DeleteGroupTrafficAsync(userId, groupId.Value, range, cancellationToken);
    }

    /// <summary>Deletes SSMv1 traffic samples in the given range for an owned group identified by numeric group ID.</summary>
    public async Task<(OwnedResourceResult Result, int RemovedSamples)> DeleteGroupTrafficAsync(
        int userId,
        int groupId,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, _) = await GetOwnedGroupAsync(db, userId, groupId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return (result, 0);
        int removed = await TrafficDatabase.DeleteSsmGroupRangeAsync(db, groupId, range, cancellationToken);
        if (removed > 0)
            await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (OwnedResourceResult.Success, removed);
    }

    /// <summary>Replaces all details of an owned node identified by UUID.</summary>
    public async Task<OwnedResourceResult> UpdateNodeAsync(
        int userId,
        Guid nodeId,
        OwnedNodeDetails details,
        CancellationToken cancellationToken = default)
    {
        if (!IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, nodeId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        await ApplyNodeDetailsAsync(db, node!, node!.Name, details, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Renames an owned node identified by UUID.</summary>
    public async Task<OwnedResourceResult> RenameNodeAsync(int userId, Guid nodeId, string newName, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, nodeId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        int groupId = node!.GroupId;
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == newName, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.NodeValues.Where(x => x.GroupId == groupId && x.NodeName == node.Name)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NodeName, newName), cancellationToken);
        await db.Nodes.Where(x => x.GroupId == groupId && x.Uuid == nodeId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    /// <summary>Deletes an owned node identified by UUID.</summary>
    public async Task<OwnedResourceResult> DeleteNodeAsync(int userId, Guid nodeId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var (result, node) = await GetOwnedNodeAsync(db, userId, nodeId, cancellationToken);
        if (result != OwnedResourceResult.Success)
            return result;
        await db.Nodes.Where(x => x.GroupId == node!.GroupId && x.Uuid == nodeId).ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    private static async Task<(OwnedResourceResult result, NodeRecord? node)> GetOwnedNodeAsync(
        StorageContext db,
        int userId,
        Guid nodeId,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        var node = await db.Nodes.SingleOrDefaultAsync(x => x.Uuid == nodeId, cancellationToken);
        if (node is null)
            return (OwnedResourceResult.NotFound, null);
        return node.OwnerUserId == userId
            ? (OwnedResourceResult.Success, node)
            : (OwnedResourceResult.Forbidden, null);
    }

    private static async Task<(OwnedResourceResult result, NodeRecord? node)> GetOwnedNodeAsync(
        StorageContext db,
        int userId,
        string groupName,
        string nodeName,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        int? groupId = await GroupIds.ResolveAsync(db, groupName, cancellationToken);
        if (groupId is null)
            return (OwnedResourceResult.NotFound, null);
        var node = await db.Nodes.SingleOrDefaultAsync(
            x => x.GroupId == groupId && x.Name == nodeName, cancellationToken);
        if (node is null)
            return (OwnedResourceResult.NotFound, null);
        return node.OwnerUserId == userId
            ? (OwnedResourceResult.Success, node)
            : (OwnedResourceResult.Forbidden, null);
    }

    private static async Task ApplyNodeDetailsAsync(
        StorageContext db,
        NodeRecord entity,
        string nodeName,
        OwnedNodeDetails details,
        CancellationToken cancellationToken)
    {
        entity.Host = details.Host;
        entity.Port = details.Port;
        entity.Plugin = details.Plugin;
        entity.PluginVersion = details.PluginVersion;
        entity.PluginOpts = details.PluginOptions;
        entity.PluginArguments = details.PluginArguments;
        entity.Deactivated = details.Deactivated;
        await db.NodeValues.Where(x => x.GroupId == entity.GroupId && x.NodeName == nodeName)
            .ExecuteDeleteAsync(cancellationToken);
        AddNodeValues(db, nodeName, entity.GroupId, details);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void AddNodeValues(StorageContext db, string nodeName, int groupId, OwnedNodeDetails details)
    {
        for (int i = 0; i < details.Tags.Count; i++)
            db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = nodeName, Position = i, Value = details.Tags[i] });
        for (int i = 0; i < details.IdentityPsks.Count; i++)
            db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = nodeName, IsIdentityPsk = true, Position = i, Value = details.IdentityPsks[i] });
    }

    private static bool IsValidDetails(OwnedNodeDetails? details) => details is not null &&
        !string.IsNullOrWhiteSpace(details.Host) && details.Host.Length <= 512
        && !details.Host.Contains('[') && !details.Host.Contains(']')
        && Uri.CheckHostName(details.Host) != UriHostNameType.Unknown &&
        details.Port is > 0 and <= 65535 &&
        (details.Plugin?.Length ?? 0) <= 512 && (details.PluginVersion?.Length ?? 0) <= 512 &&
        (details.PluginOptions?.Length ?? 0) <= 65536 && (details.PluginArguments?.Length ?? 0) <= 65536 &&
        IsValidValues(details.Tags) && IsValidValues(details.IdentityPsks);

    private static bool IsValidValues(IReadOnlyList<string>? values) =>
        values is not null && values.Count <= 64 && values.All(value => value is not null && value.Length <= 512);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    // Base URIs set through the owner API or the Telegram bot must be public HTTPS endpoints.
    // Plain HTTP, loopback, and private networks remain available through the CLI, which marks the base URI exempt.
    private static bool TryParseSsmv1BaseUri(string value, out Uri? uri)
    {
        uri = null;
        return value.Length <= 2048 &&
            Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            SSMv1EndpointPolicy.IsAllowedOwnedBaseUri(uri);
    }

    private static bool IsValidServerMethod(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);

    private sealed record MemberRow(
        string UserName,
        string? Method,
        string? Password,
        long DataLimitInBytes);

    private static OwnedNodeInfo ToNodeInfo(NodeRecord node, string groupName, NodeValueRecord[] values)
    {
        var nodeValues = values.Where(x => x.GroupId == node.GroupId && x.NodeName == node.Name).ToArray();
        return new(groupName, node.Name, node.Uuid, new OwnedNodeDetails(
            node.Host,
            node.Port,
            node.Plugin,
            node.PluginVersion,
            node.PluginOpts,
            node.PluginArguments,
            node.Deactivated,
            [.. nodeValues.Where(x => !x.IsIdentityPsk).Select(x => x.Value)],
            [.. nodeValues.Where(x => x.IsIdentityPsk).Select(x => x.Value)],
            node.Uuid,
            node.OwnerUserId));
    }
}
