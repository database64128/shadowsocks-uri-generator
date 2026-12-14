using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;

namespace ShadowsocksUriGenerator.Storage;

public sealed record GroupSummary(
    int Id,
    string Name,
    bool IsPublic,
    string Owner,
    int MemberCount,
    bool HasSsmv1,
    bool HasOutline);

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

public sealed record GroupMember(
    string UserName,
    string Method,
    string Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);

public sealed record GroupDataUsage(
    string Name,
    ulong BytesUsed,
    ulong BytesRemaining,
    ulong DataLimitInBytes,
    IReadOnlyList<(string UserName, ulong BytesUsed, ulong BytesRemaining)> Members);

public sealed class GroupDatabase(DbContextOptions<StorageContext> options)
{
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

    public async Task<IReadOnlyList<(string Name, int Result)>> AddAsync(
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
        var results = new List<(string, int)>(groups.Count);
        var batchNames = new HashSet<string>(StringComparer.Ordinal);
        bool changed = false;
        foreach (string name in groups)
        {
            if (!batchNames.Add(name) || await db.Groups.AnyAsync(x => x.Name == name, cancellationToken))
            {
                results.Add((name, 1));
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
            results.Add((name, 0));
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

    public async Task<int> EditAsync(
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
                return -1;
            ownerId = user.Id;
        }
        int result = 0;
        bool changed = false;
        foreach (string name in groups)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (g is null)
            {
                result -= 2;
                continue;
            }
            if (ssmv1ServerMethod is not null && ssmv1BaseUri is null && (unsetSsmv1BaseUri || g.SsmBaseUri is null))
            {
                result--;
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
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public Task<int> RenameAsync(string oldName, string newName, CancellationToken cancellationToken = default) =>
        ExecuteGroupMutationAsync(async db =>
        {
            if (!await db.Groups.AnyAsync(x => x.Name == oldName, cancellationToken))
                return -1;
            if (await db.Groups.AnyAsync(x => x.Name == newName, cancellationToken))
                return -2;
            await db.Groups.Where(x => x.Name == oldName).ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
            return 0;
        }, cancellationToken);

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
        var userPerGroupLimits = userNames.Length == 0
            ? new Dictionary<string, ulong>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(x => userNames.Contains(x.Name) && x.PerGroupDataLimitInBytes != 0UL)
                .ToDictionaryAsync(x => x.Name, x => x.PerGroupDataLimitInBytes, StringComparer.Ordinal, cancellationToken);
        return [.. memberships.Select(membership =>
        {
            ulong ssmBytes = ssm?.Users
                .Where(x => string.Equals(x.UserName, membership.UserName, StringComparison.Ordinal))
                .Aggregate(0UL, (sum, x) => sum + x.Counters.TotalBytes) ?? 0UL;
            ulong outlineBytes = outlineByName.GetValueOrDefault(membership.UserName);
            ulong used = ssmBytes + outlineBytes;
            ulong userPerGroupLimit = userPerGroupLimits.GetValueOrDefault(membership.UserName);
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

    public async Task<int> AddMembersAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return -2;
        if (g.IsPublic)
            return 0;
        var names = allUsers
            ? await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. users.Distinct(StringComparer.Ordinal)];
        int result = 0;
        bool changed = false;
        foreach (string user in names)
        {
            if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == user, cancellationToken))
            {
                result--;
                continue;
            }
            if (await db.Memberships.AnyAsync(x => x.UserName == user && x.GroupId == g.Id, cancellationToken))
                continue;
            db.Memberships.Add(new MembershipRecord { UserName = user, GroupId = g.Id });
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> RemoveMembersAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return -2;
        if (g.IsPublic)
            return -1;
        var query = db.Memberships.Where(x => x.GroupId == g.Id);
        if (!allUsers)
            query = query.Where(x => users.Contains(x.UserName));
        var memberships = await query.ToArrayAsync(cancellationToken);
        db.Memberships.RemoveRange(memberships);
        if (memberships.Length != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return 0;
    }

    public async Task<int> SetCredentialAsync(string group, string method, string password, IReadOnlyCollection<string> users, bool allUsers, bool generate, bool overwrite, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(method) || (!generate && string.IsNullOrEmpty(password)))
            return -2;
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return -2;
        var names = allUsers
            ? await db.Users.AsNoTracking().Select(x => x.Name).ToArrayAsync(cancellationToken)
            : [.. users.Distinct(StringComparer.Ordinal)];
        int result = 0;
        bool changed = false;
        foreach (string user in names)
        {
            var membership = await db.Memberships.SingleOrDefaultAsync(x => x.UserName == user && x.GroupId == g.Id, cancellationToken);
            if (membership is null)
            {
                if (!await db.Users.AsNoTracking().AnyAsync(x => x.Name == user, cancellationToken))
                {
                    result--;
                    continue;
                }
                membership = new MembershipRecord { UserName = user, GroupId = g.Id };
                db.Memberships.Add(membership);
            }
            if (!string.IsNullOrEmpty(membership.Method) && !string.IsNullOrEmpty(membership.Password) && !overwrite)
            {
                result += 2;
                continue;
            }
            membership.Method = method;
            membership.Password = generate ? CredentialGenerator.GeneratePassword(method) : password;
            changed = true;
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<int> RemoveCredentialsAsync(string group, IReadOnlyCollection<string> users, bool allUsers, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var g = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (g is null)
            return -2;
        var query = db.Memberships.Where(x => x.GroupId == g.Id);
        if (!allUsers)
            query = query.Where(x => users.Contains(x.UserName));
        var memberships = await query.ToArrayAsync(cancellationToken);
        foreach (var membership in memberships)
        {
            membership.Method = "";
            membership.Password = "";
        }
        if (memberships.Length != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return 0;
    }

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

    public async Task<int> SetDataLimitAsync(IReadOnlyCollection<string> groups, ulong? global, ulong? perUser, IReadOnlyCollection<string> users, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int result = 0;
        bool changed = false;
        foreach (string name in groups)
        {
            var g = await db.Groups.SingleOrDefaultAsync(x => x.Name == name, cancellationToken);
            if (g is null)
            {
                result -= 2;
                continue;
            }
            if (global is ulong value)
            {
                g.DataLimitInBytes = value;
                changed = true;
            }
            if (perUser is not ulong limit)
                continue;
            if (users.Count == 0)
            {
                g.PerUserDataLimitInBytes = limit;
                changed = true;
                continue;
            }
            foreach (string user in users)
            {
                int updated = await db.Memberships.Where(x => x.UserName == user && x.GroupId == g.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DataLimitInBytes, limit), cancellationToken);
                if (updated == 0)
                    result -= 2;
                else
                    changed = true;
            }
        }
        if (changed)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<int> ExecuteGroupMutationAsync(Func<StorageContext, Task<int>> action, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int result = await action(db);
        if (result == 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return result;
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
