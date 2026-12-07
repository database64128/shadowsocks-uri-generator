using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Storage;

public sealed record OwnedUser(int Id, string Name, string DeliverySecret);

public sealed record OwnedGroupInfo(string Name, bool IsPublic, int? OwnerUserId);

public sealed record OwnedMemberInfo(
    string UserName,
    bool HasCredential,
    string? Method,
    string? Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);

public sealed record OwnedGroupDetails(bool IsPublic, IReadOnlyList<OwnedMemberInfo> Members);

public sealed record OwnedNodeInfo(string Group, string Name, string Id, OwnedNodeDetails Details);

/// <summary>
/// Owner-scoped database operations. Each method reads or writes only the rows belonging
/// to the authenticated owner and the target resource; no global snapshot is constructed.
/// </summary>
public sealed class OwnedResourceDatabase(DbContextOptions<StorageContext> options)
{
    public async Task<OwnedUser?> ResolveTelegramAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is not { AllowChatAssociation: true })
            return null;
        return await (from association in db.BotAssociations.AsNoTracking()
                      join user in db.Users.AsNoTracking() on association.UserId equals user.Id
                      where association.TelegramUserId == telegramUserId
                      select new OwnedUser(user.Id, user.Name, user.DeliverySecret))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<OwnedUser?> ResolveBearerAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from token in db.ManagementTokens.AsNoTracking()
                      join user in db.Users.AsNoTracking() on token.UserId equals user.Id
                      where token.Hash == tokenHash
                      select new OwnedUser(user.Id, user.Name, user.DeliverySecret))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<TelegramAssociationResult> UnlinkAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.BotSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == 1, cancellationToken);
        if (settings is not { AllowChatAssociation: true })
            return TelegramAssociationResult.Disabled;
        int removed = await db.BotAssociations.Where(x => x.TelegramUserId == telegramUserId)
            .ExecuteDeleteAsync(cancellationToken);
        if (removed != 0)
            await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed != 0 ? TelegramAssociationResult.Success : TelegramAssociationResult.NotLinked;
    }

    public async Task<IReadOnlyList<string>> ListGroupsAsync(int userId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking()
            .Where(x => x.OwnerUserId == userId)
            .OrderBy(x => x.Name)
            .Select(x => x.Name)
            .ToArrayAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OwnedNodeInfo>> ListNodesAsync(int userId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var nodes = await db.Nodes.AsNoTracking()
            .Where(x => x.OwnerUserId == userId)
            .OrderBy(x => x.GroupName)
            .ThenBy(x => x.Name)
            .ToArrayAsync(cancellationToken);
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => nodes.Select(n => n.GroupName).Contains(x.GroupName))
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        return [.. nodes.Select(node => ToNodeInfo(node, values))];
    }

    public async Task<OwnedGroupInfo?> GetGroupAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return null;
        return group.OwnerUserId == userId
            ? new(group.Name, group.IsPublic, group.OwnerUserId)
            : throw new UnauthorizedAccessException("The group is owned by another user.");
    }

    public async Task<OwnedResourceResult> CreateGroupAsync(int userId, string groupName, bool isPublic, CancellationToken cancellationToken = default)
    {
        if (!ResourceNames.IsValidName(groupName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return OwnedResourceResult.UserNotFound;
        if (await GroupNameExistsAsync(db, groupName, cancellationToken))
            return OwnedResourceResult.Conflict;

        db.Groups.Add(new GroupRecord { Name = groupName, OwnerUserId = userId, IsPublic = isPublic });
        await db.SaveChangesAsync(cancellationToken);
        if (isPublic)
            await AddPublicMembershipsAsync(db, groupName, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> RenameGroupAsync(int userId, string groupName, string newName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || !ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (await GroupNameExistsAsync(db, newName, cancellationToken))
            return OwnedResourceResult.Conflict;
        if (await db.Nodes.AnyAsync(x => x.GroupName == groupName && x.OwnerUserId != userId, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.Groups.Where(x => x.Name == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await db.Memberships.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.Nodes.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.NodeValues.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.OutlineKeys.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.OutlineUsage.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.SsmStats.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await db.SsmUserStats.Where(x => x.GroupName == groupName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.GroupName, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> DeleteGroupAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (await db.Nodes.AnyAsync(x => x.GroupName == groupName && x.OwnerUserId != userId, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Memberships.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
        await db.Groups.Where(x => x.Name == groupName).ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedGroupDetails?> GetGroupMembersAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return null;
        if (group.OwnerUserId != userId)
            throw new UnauthorizedAccessException("The group is owned by another user.");

        var rows = group.IsPublic
            ? await (from user in db.Users.AsNoTracking()
                     join membership in db.Memberships.AsNoTracking()
                         on new { UserName = user.Name, GroupName = groupName }
                         equals new { membership.UserName, membership.GroupName } into memberships
                     from membership in memberships.DefaultIfEmpty()
                     orderby user.Name
                     select new MemberRow(user.Name, membership == null ? null : membership.Method,
                         membership == null ? null : membership.Password,
                         membership == null ? 0UL : membership.DataLimitInBytes,
                         membership == null ? 0UL : membership.BytesUsed,
                         membership == null ? 0UL : membership.BytesRemaining))
                .ToArrayAsync(cancellationToken)
            : await (from membership in db.Memberships.AsNoTracking()
                     join user in db.Users.AsNoTracking() on membership.UserName equals user.Name
                     where membership.GroupName == groupName
                     orderby user.Name
                     select new MemberRow(user.Name, membership.Method, membership.Password,
                         membership.DataLimitInBytes, membership.BytesUsed, membership.BytesRemaining))
                .ToArrayAsync(cancellationToken);

        return new(group.IsPublic, [.. rows.Select(x => new OwnedMemberInfo(
            x.UserName,
            !string.IsNullOrEmpty(x.Method) && !string.IsNullOrEmpty(x.Password),
            string.IsNullOrEmpty(x.Method) ? null : x.Method,
            string.IsNullOrEmpty(x.Password) ? null : x.Password,
            x.DataLimitInBytes,
            x.BytesUsed,
            x.BytesRemaining))]);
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
        if (string.IsNullOrEmpty(groupName) || !ShadowsocksMethods.TryNormalize(method, out var normalizedMethod))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;

        string[] targets;
        if (allUsers)
        {
            targets = await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken);
        }
        else
        {
            targets = (userNames ?? []).Distinct(StringComparer.Ordinal).ToArray();
            if (targets.Length == 0)
                return OwnedResourceResult.InvalidInput;
            int found = await db.Users.AsNoTracking().CountAsync(x => targets.Contains(x.Name), cancellationToken);
            if (found != targets.Length)
                return OwnedResourceResult.NotFound;
        }

        var memberships = allUsers
            ? await db.Memberships
                .Where(x => x.GroupName == groupName)
                .ToDictionaryAsync(x => x.UserName, cancellationToken)
            : await db.Memberships
                .Where(x => x.GroupName == groupName && targets.Contains(x.UserName))
                .ToDictionaryAsync(x => x.UserName, cancellationToken);
        foreach (var userName in targets)
        {
            if (!memberships.TryGetValue(userName, out var membership))
            {
                membership = new MembershipRecord { UserName = userName, GroupName = groupName };
                db.Memberships.Add(membership);
            }
            else if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password) && !overwriteExisting)
            {
                continue;
            }
            var generated = new MemberInfo(normalizedMethod);
            membership.Method = generated.Method;
            membership.Password = generated.Password;
        }
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<IReadOnlyDictionary<string, string>> ListUserPsksAsync(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return new Dictionary<string, string>();
        return await db.Memberships.AsNoTracking()
            .Where(x => x.GroupName == groupName && x.Method != "" && x.Password != "")
            .OrderBy(x => x.UserName)
            .ToDictionaryAsync(x => x.UserName, x => x.Password, cancellationToken);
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
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(userName) ||
            !ShadowsocksMethods.TryNormalize(method, out var normalizedMethod) ||
            !ShadowsocksMethods.IsValidPassword(password))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (!await db.Users.AnyAsync(x => x.Name == userName, cancellationToken))
            return OwnedResourceResult.NotFound;

        var membership = await db.Memberships.SingleOrDefaultAsync(
            x => x.UserName == userName && x.GroupName == groupName, cancellationToken);
        if (membership is null)
        {
            membership = new MembershipRecord { UserName = userName, GroupName = groupName };
            db.Memberships.Add(membership);
        }
        membership.Method = normalizedMethod;
        membership.Password = password;
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> RemoveMemberCredentialAsync(
        int userId,
        string groupName,
        string userName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(userName))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (!await db.Users.AnyAsync(x => x.Name == userName, cancellationToken))
            return OwnedResourceResult.NotFound;

        var membership = await db.Memberships.SingleOrDefaultAsync(
            x => x.UserName == userName && x.GroupName == groupName, cancellationToken);
        if (membership is null)
        {
            if (group.Group!.IsPublic)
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

    public async Task<OwnedResourceResult> AddMembersAsync(int userId, string groupName, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || userNames is null)
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (group.Group!.IsPublic)
            return OwnedResourceResult.Conflict;

        var distinct = userNames.Distinct(StringComparer.Ordinal).ToArray();
        var existing = await db.Users.AsNoTracking()
            .Where(x => distinct.Contains(x.Name))
            .Select(x => x.Name)
            .ToArrayAsync(cancellationToken);
        if (existing.Length != distinct.Length)
            return OwnedResourceResult.NotFound;

        var members = await db.Memberships
            .Where(x => x.GroupName == groupName && distinct.Contains(x.UserName))
            .Select(x => x.UserName)
            .ToArrayAsync(cancellationToken);
        foreach (var userName in distinct.Except(members, StringComparer.Ordinal))
            db.Memberships.Add(new MembershipRecord { UserName = userName, GroupName = groupName });
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> RemoveMembersAsync(int userId, string groupName, IReadOnlyList<string> userNames, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || userNames is null)
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (group.Group!.IsPublic)
            return OwnedResourceResult.Conflict;

        var distinct = userNames.Distinct(StringComparer.Ordinal).ToArray();
        int existing = await db.Users.AsNoTracking().CountAsync(x => distinct.Contains(x.Name), cancellationToken);
        if (existing != distinct.Length)
            return OwnedResourceResult.NotFound;
        await db.Memberships.Where(x => x.GroupName == groupName && distinct.Contains(x.UserName))
            .ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> SetVisibilityAsync(int userId, string groupName, bool isPublic, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        group.Group!.IsPublic = isPublic;
        await db.SaveChangesAsync(cancellationToken);
        if (isPublic)
            await AddPublicMembershipsAsync(db, groupName, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    private static async Task<(OwnedResourceResult Result, GroupRecord? Group)> GetOwnedGroupAsync(
        StorageContext db,
        int userId,
        string groupName,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return (OwnedResourceResult.NotFound, null);
        return group.OwnerUserId == userId
            ? (OwnedResourceResult.Success, group)
            : (OwnedResourceResult.Forbidden, null);
    }

    private static async Task<bool> GroupNameExistsAsync(StorageContext db, string name, CancellationToken cancellationToken) =>
        await db.Groups.AnyAsync(x => EF.Functions.Collate(x.Name, "NOCASE") == name, cancellationToken) ||
        await db.Memberships.AnyAsync(x => EF.Functions.Collate(x.GroupName, "NOCASE") == name, cancellationToken);

    private static async Task AddPublicMembershipsAsync(StorageContext db, string groupName, CancellationToken cancellationToken)
    {
        var missing = await (from user in db.Users
                             where !db.Memberships.Any(x => x.GroupName == groupName && x.UserName == user.Name)
                             select user.Name).ToArrayAsync(cancellationToken);
        foreach (var userName in missing)
            db.Memberships.Add(new MembershipRecord { UserName = userName, GroupName = groupName });
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<OwnedResourceResult> CreateNodeAsync(
        int userId,
        string groupName,
        string nodeName,
        OwnedNodeDetails details,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || !ResourceNames.IsValidName(nodeName) || !IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (await db.Nodes.AnyAsync(x => x.GroupName == groupName && x.Name == nodeName, cancellationToken))
            return OwnedResourceResult.Conflict;

        var node = new NodeRecord
        {
            GroupName = groupName,
            Name = nodeName,
            Uuid = Guid.NewGuid().ToString(),
            Host = details.Host,
            Port = details.Port,
            Plugin = details.Plugin,
            PluginVersion = details.PluginVersion,
            PluginOpts = details.PluginOptions,
            PluginArguments = details.PluginArguments,
            Deactivated = details.Deactivated,
            OwnerUserId = userId,
        };
        db.Nodes.Add(node);
        AddNodeValues(db, nodeName, groupName, details);
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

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
        var node = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (node.Result != OwnedResourceResult.Success)
            return node.Result;
        var entity = node.Node!;
        await ApplyNodeDetailsAsync(db, entity, groupName, nodeName, details, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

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
        var node = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (node.Result != OwnedResourceResult.Success)
            return node.Result;
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => x.GroupName == groupName && x.NodeName == nodeName)
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        var current = ToNodeInfo(node.Node!, values).Details;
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
        await ApplyNodeDetailsAsync(db, node.Node!, groupName, nodeName, details, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> RenameNodeAsync(int userId, string groupName, string nodeName, string newName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !ResourceNames.IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var node = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (node.Result != OwnedResourceResult.Success)
            return node.Result;
        if (await db.Nodes.AnyAsync(x => x.GroupName == groupName && x.Name == newName, cancellationToken))
            return OwnedResourceResult.Conflict;

        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", cancellationToken);
        await db.NodeValues.Where(x => x.GroupName == groupName && x.NodeName == nodeName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NodeName, newName), cancellationToken);
        await db.Nodes.Where(x => x.GroupName == groupName && x.Name == nodeName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> DeleteNodeAsync(int userId, string groupName, string nodeName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var node = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (node.Result != OwnedResourceResult.Success)
            return node.Result;
        await db.Nodes.Where(x => x.GroupName == groupName && x.Name == nodeName).ExecuteDeleteAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedNodeInfo?> GetNodeAsync(int userId, string groupName, string nodeName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var node = await GetOwnedNodeAsync(db, userId, groupName, nodeName, cancellationToken);
        if (node.Result != OwnedResourceResult.Success)
            return null;
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => x.GroupName == groupName && x.NodeName == nodeName)
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        return ToNodeInfo(node.Node!, values);
    }

    public async Task<Ssmv1ServerDetails?> GetSsmv1Async(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return null;
        if (group.OwnerUserId != userId)
            throw new UnauthorizedAccessException("The group is owned by another user.");
        if (group.SsmBaseUri is null || group.SsmServerMethod is null)
            return null;
        return new(group.SsmBaseUri, group.SsmServerMethod, group.SsmServerName, group.SsmApiVersion);
    }

    public async Task<OwnedResourceResult> SetSsmv1Async(
        int userId,
        string groupName,
        string? baseUri,
        string? serverMethod,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName) || (baseUri is null && serverMethod is null))
            return OwnedResourceResult.InvalidInput;
        Uri? uri = null;
        if (baseUri is not null && !TryParseSsmv1BaseUri(baseUri, out uri))
            return OwnedResourceResult.InvalidInput;
        if (serverMethod is not null && !IsValidServerMethod(serverMethod))
            return OwnedResourceResult.InvalidInput;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        if (baseUri is not null)
            group.Group!.SsmBaseUri = uri!.ToString();
        else if (group.Group!.SsmBaseUri is null)
            return OwnedResourceResult.InvalidInput;
        if (serverMethod is not null)
            group.Group.SsmServerMethod = serverMethod;
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<OwnedResourceResult> RemoveSsmv1Async(int userId, string groupName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await GetOwnedGroupAsync(db, userId, groupName, cancellationToken);
        if (group.Result != OwnedResourceResult.Success)
            return group.Result;
        group.Group!.SsmBaseUri = null;
        group.Group.SsmServerMethod = null;
        group.Group.SsmServerName = null;
        group.Group.SsmApiVersion = null;
        await db.SsmUserStats.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
        await db.SsmStats.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return OwnedResourceResult.Success;
    }

    public async Task<(OwnedResourceResult Result, IReadOnlyList<string> Groups)> ResolveOwnedGroupsAsync(
        int userId,
        IReadOnlyList<string>? requestedGroups,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, []);
        if (requestedGroups is null || requestedGroups.Count == 0)
            return (OwnedResourceResult.Success, await db.Groups.AsNoTracking()
                .Where(x => x.OwnerUserId == userId)
                .OrderBy(x => x.Name)
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken));

        var names = requestedGroups.Distinct(StringComparer.Ordinal).ToArray();
        var rows = await db.Groups.AsNoTracking()
            .Where(x => names.Contains(x.Name))
            .Select(x => new { x.Name, x.OwnerUserId })
            .ToArrayAsync(cancellationToken);
        if (rows.Length != names.Length)
            return (OwnedResourceResult.NotFound, []);
        if (rows.Any(x => x.OwnerUserId != userId))
            return (OwnedResourceResult.Forbidden, []);
        return (OwnedResourceResult.Success, names);
    }

    private static async Task<(OwnedResourceResult Result, NodeRecord? Node)> GetOwnedNodeAsync(
        StorageContext db,
        int userId,
        string groupName,
        string nodeName,
        CancellationToken cancellationToken)
    {
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, null);
        var node = await db.Nodes.SingleOrDefaultAsync(
            x => x.GroupName == groupName && x.Name == nodeName, cancellationToken);
        if (node is null)
            return (OwnedResourceResult.NotFound, null);
        return node.OwnerUserId == userId
            ? (OwnedResourceResult.Success, node)
            : (OwnedResourceResult.Forbidden, null);
    }

    private static async Task ApplyNodeDetailsAsync(
        StorageContext db,
        NodeRecord entity,
        string groupName,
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
        await db.NodeValues.Where(x => x.GroupName == groupName && x.NodeName == nodeName)
            .ExecuteDeleteAsync(cancellationToken);
        AddNodeValues(db, nodeName, groupName, details);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static void AddNodeValues(StorageContext db, string nodeName, string groupName, OwnedNodeDetails details)
    {
        for (int i = 0; i < details.Tags.Count; i++)
            db.NodeValues.Add(new NodeValueRecord { GroupName = groupName, NodeName = nodeName, Position = i, Value = details.Tags[i] });
        for (int i = 0; i < details.IdentityPsks.Count; i++)
            db.NodeValues.Add(new NodeValueRecord { GroupName = groupName, NodeName = nodeName, IsIdentityPsk = true, Position = i, Value = details.IdentityPsks[i] });
    }

    private static bool IsValidDetails(OwnedNodeDetails? details) => details is not null &&
        !string.IsNullOrWhiteSpace(details.Host) && details.Host.Length <= 512 && Uri.CheckHostName(details.Host) != UriHostNameType.Unknown &&
        details.Port is > 0 and <= 65535 &&
        (details.Plugin?.Length ?? 0) <= 512 && (details.PluginVersion?.Length ?? 0) <= 512 &&
        (details.PluginOptions?.Length ?? 0) <= 65536 && (details.PluginArguments?.Length ?? 0) <= 65536 &&
        IsValidValues(details.Tags) && IsValidValues(details.IdentityPsks);

    private static bool IsValidValues(IReadOnlyList<string>? values) =>
        values is not null && values.Count <= 64 && values.All(value => value is not null && value.Length <= 512);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static bool TryParseSsmv1BaseUri(string value, out Uri? uri)
    {
        uri = null;
        return value.Length <= 2048 &&
            Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    private static bool IsValidServerMethod(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static async Task BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);

    private sealed record MemberRow(
        string UserName,
        string? Method,
        string? Password,
        ulong DataLimitInBytes,
        ulong BytesUsed,
        ulong BytesRemaining);

    private static OwnedNodeInfo ToNodeInfo(NodeRecord node, NodeValueRecord[] values)
    {
        var nodeValues = values.Where(x => x.GroupName == node.GroupName && x.NodeName == node.Name).ToArray();
        return new(node.GroupName, node.Name, node.Uuid, new OwnedNodeDetails(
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
