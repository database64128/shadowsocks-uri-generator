using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Represents a node and its resolved owner, tags, and identity PSKs.</summary>
public sealed record NodeInfo(
    string Group,
    string Name,
    Guid Uuid,
    string Host,
    int Port,
    string? Plugin,
    string? PluginVersion,
    string? PluginOptions,
    string? PluginArguments,
    bool Deactivated,
    int? OwnerUserId,
    string Owner,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> IdentityPsks);

/// <summary>Represents the outcome of a single node mutation.</summary>
public sealed record NodeMutation(string Group, string Name, NodeMutationStatus Status);

/// <summary>Represents the outcome of activating or deactivating nodes in a group.</summary>
public sealed record NodeActivationResult(bool GroupExists, IReadOnlyList<string> MissingNodes);

/// <summary>Outcome status of a node mutation.</summary>
public enum NodeMutationStatus
{
    /// <summary>The mutation succeeded.</summary>
    Success,
    /// <summary>The target group does not exist.</summary>
    GroupNotFound,
    /// <summary>The target node does not exist.</summary>
    NodeNotFound,
    /// <summary>A node with the target name already exists in the group.</summary>
    Conflict,
    /// <summary>One or more input arguments were invalid.</summary>
    InvalidInput,
    /// <summary>The specified owner user does not exist.</summary>
    OwnerNotFound,
}

/// <summary>SQLite operations for managing nodes, tags, and node ownership.</summary>
public sealed class NodeDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Lists nodes, optionally filtered to the specified group names.</summary>
    public async Task<IReadOnlyList<NodeInfo>> ListAsync(IReadOnlyCollection<string>? groups, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var query = from node in db.Nodes.AsNoTracking()
                    join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                    select new { Node = node, GroupName = g.Name };
        if (groups is { Count: > 0 })
            query = query.Where(x => groups.Contains(x.GroupName));
        var rows = await query.OrderBy(x => x.GroupName).ThenBy(x => x.Node.Name).ToArrayAsync(cancellationToken);
        int[] groupIds = [.. rows.Select(x => x.Node.GroupId).Distinct()];
        var values = await db.NodeValues.AsNoTracking()
            .Where(x => groupIds.Contains(x.GroupId))
            .OrderBy(x => x.Position)
            .ToArrayAsync(cancellationToken);
        var owners = await GetOwnerNamesAsync(db, rows.Select(x => x.Node.OwnerUserId), cancellationToken);
        return [.. rows.Select(row =>
        {
            var node = row.Node;
            var nodeValues = values.Where(x => x.GroupId == node.GroupId && x.NodeName == node.Name).ToArray();
            return new NodeInfo(
                row.GroupName,
                node.Name,
                node.Uuid,
                node.Host,
                node.Port,
                node.Plugin,
                node.PluginVersion,
                node.PluginOpts,
                node.PluginArguments,
                node.Deactivated,
                node.OwnerUserId,
                node.OwnerUserId is int id && owners.TryGetValue(id, out string? owner) ? owner : "N/A",
                [.. nodeValues.Where(x => !x.IsIdentityPsk).Select(x => x.Value)],
                [.. nodeValues.Where(x => x.IsIdentityPsk).Select(x => x.Value)]);
        })];
    }

    /// <summary>Gets a single node by group and node name, or <see langword="null"/> if not found.</summary>
    public async Task<NodeInfo?> GetAsync(string group, string name, CancellationToken cancellationToken = default)
    {
        var nodes = await ListAsync([group], cancellationToken);
        return nodes.SingleOrDefault(x => x.Name == name);
    }

    /// <summary>Adds a new node to a group.</summary>
    public async Task<NodeMutation> AddAsync(
        string group,
        string name,
        string host,
        int port,
        string? plugin,
        string? pluginVersion,
        string? pluginOptions,
        string? pluginArguments,
        string? owner,
        IReadOnlyList<string> tags,
        IReadOnlyList<string> identityPsks,
        CancellationToken cancellationToken = default)
    {
        if (port is <= 0 or > 65535)
            return new(group, name, NodeMutationStatus.InvalidInput);
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return new(group, name, NodeMutationStatus.GroupNotFound);
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupRecord.Id && x.Name == name, cancellationToken))
            return new(group, name, NodeMutationStatus.Conflict);
        int? ownerId = null;
        if (!string.IsNullOrEmpty(owner))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == owner, cancellationToken);
            if (user is null)
                return new(group, name, NodeMutationStatus.OwnerNotFound);
            ownerId = user.Id;
        }
        db.Nodes.Add(new NodeRecord
        {
            GroupId = groupRecord.Id,
            Name = name,
            Uuid = Guid.CreateVersion7(),
            Host = host,
            Port = port,
            Plugin = plugin,
            PluginVersion = pluginVersion,
            PluginOpts = pluginOptions,
            PluginArguments = pluginArguments,
            OwnerUserId = ownerId,
        });
        int position = 0;
        foreach (string tag in tags.Distinct(StringComparer.Ordinal))
            db.NodeValues.Add(new NodeValueRecord { GroupId = groupRecord.Id, NodeName = name, Position = position++, Value = tag });
        foreach (string psk in identityPsks)
            db.NodeValues.Add(new NodeValueRecord { GroupId = groupRecord.Id, NodeName = name, IsIdentityPsk = true, Position = position++, Value = psk });
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(group, name, NodeMutationStatus.Success);
    }

    /// <summary>Edits an existing node's connection, plugin, ownership, tags, and identity PSKs.</summary>
    public async Task<NodeMutation> EditAsync(
        string group,
        string name,
        string? host,
        int port,
        string? plugin,
        string? pluginVersion,
        string? pluginOptions,
        string? pluginArguments,
        bool unsetPlugin,
        string? owner,
        bool unsetOwner,
        bool clearTags,
        IReadOnlyCollection<string> addTags,
        IReadOnlyCollection<string> removeTags,
        string[] identityPsks,
        bool clearIPSKs,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return new(group, name, NodeMutationStatus.GroupNotFound);
        var node = await db.Nodes.SingleOrDefaultAsync(x => x.GroupId == groupRecord.Id && x.Name == name, cancellationToken);
        if (node is null)
            return new(group, name, NodeMutationStatus.NodeNotFound);
        int groupId = node.GroupId;
        if (port is < 0 or > 65535)
            return new(group, name, NodeMutationStatus.InvalidInput);
        int? ownerId = null;
        if (!string.IsNullOrEmpty(owner))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == owner, cancellationToken);
            if (user is null)
                return new(group, name, NodeMutationStatus.OwnerNotFound);
            ownerId = user.Id;
        }
        if (!string.IsNullOrEmpty(host))
            node.Host = host;
        if (port > 0)
            node.Port = port;
        if (!string.IsNullOrEmpty(plugin))
            node.Plugin = plugin;
        if (!string.IsNullOrEmpty(pluginVersion))
            node.PluginVersion = pluginVersion;
        if (!string.IsNullOrEmpty(pluginOptions))
            node.PluginOpts = pluginOptions;
        if (!string.IsNullOrEmpty(pluginArguments))
            node.PluginArguments = pluginArguments;
        if (unsetPlugin)
        {
            node.Plugin = null;
            node.PluginVersion = null;
            node.PluginOpts = null;
            node.PluginArguments = null;
        }
        if (ownerId is not null)
            node.OwnerUserId = ownerId;
        if (unsetOwner)
            node.OwnerUserId = null;
        var values = await db.NodeValues.Where(x => x.GroupId == groupId && x.NodeName == name).OrderBy(x => x.Position).ToArrayAsync(cancellationToken);
        HashSet<string> existingTags;
        if (clearTags)
        {
            db.NodeValues.RemoveRange(values.Where(x => !x.IsIdentityPsk));
            existingTags = new HashSet<string>(StringComparer.Ordinal);
        }
        else
        {
            var removeTagSet = removeTags.ToHashSet(StringComparer.Ordinal);
            db.NodeValues.RemoveRange(values.Where(x => !x.IsIdentityPsk && removeTagSet.Contains(x.Value)));
            existingTags = values.Where(x => !x.IsIdentityPsk && !removeTagSet.Contains(x.Value))
                .Select(x => x.Value)
                .ToHashSet(StringComparer.Ordinal);
        }
        if (addTags.Count > 0)
        {
            int position = values.Select(x => x.Position).DefaultIfEmpty().Max() + 1;
            foreach (string tag in addTags.Distinct(StringComparer.Ordinal))
            {
                if (!existingTags.Add(tag))
                    continue;
                db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = name, Position = position++, Value = tag });
            }
        }
        if (clearIPSKs)
            db.NodeValues.RemoveRange(values.Where(x => x.IsIdentityPsk));
        else if (identityPsks.Length > 0)
        {
            db.NodeValues.RemoveRange(values.Where(x => x.IsIdentityPsk));
            int position = values.Select(x => x.Position).DefaultIfEmpty().Max() + 1;
            foreach (string psk in identityPsks)
                db.NodeValues.Add(new NodeValueRecord { GroupId = groupId, NodeName = name, IsIdentityPsk = true, Position = position++, Value = psk });
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(group, name, NodeMutationStatus.Success);
    }

    /// <summary>Renames a node within a group.</summary>
    public async Task<NodeMutation> RenameAsync(string group, string oldName, string newName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON", cancellationToken);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return new(group, oldName, NodeMutationStatus.GroupNotFound);
        int groupId = groupRecord.Id;
        if (!await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == oldName, cancellationToken))
            return new(group, oldName, NodeMutationStatus.NodeNotFound);
        if (await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == newName, cancellationToken))
            return new(group, newName, NodeMutationStatus.Conflict);
        await db.Nodes.Where(x => x.GroupId == groupId && x.Name == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, newName), cancellationToken);
        await db.NodeValues.Where(x => x.GroupId == groupId && x.NodeName == oldName)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NodeName, newName), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(group, newName, NodeMutationStatus.Success);
    }

    /// <summary>Removes one or more nodes from a group.</summary>
    public async Task<IReadOnlyList<NodeMutation>> RemoveAsync(string group, IReadOnlyCollection<string> names, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return [new(group, "*", NodeMutationStatus.GroupNotFound)];
        int groupId = groupRecord.Id;
        var results = new List<NodeMutation>(names.Count);
        foreach (string name in names)
        {
            if (!await db.Nodes.AnyAsync(x => x.GroupId == groupId && x.Name == name, cancellationToken))
            {
                results.Add(new(group, name, NodeMutationStatus.NodeNotFound));
                continue;
            }
            await db.NodeValues.Where(x => x.GroupId == groupId && x.NodeName == name).ExecuteDeleteAsync(cancellationToken);
            await db.Nodes.Where(x => x.GroupId == groupId && x.Name == name).ExecuteDeleteAsync(cancellationToken);
            results.Add(new(group, name, NodeMutationStatus.Success));
        }
        if (results.Any(x => x.Status == NodeMutationStatus.Success))
        {
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return results;
    }

    /// <summary>Activates or deactivates selected nodes in a group.</summary>
    public async Task<NodeActivationResult> SetActiveAsync(string group, IReadOnlyCollection<string> names, bool allNodes, bool active, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var groupRecord = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == group, cancellationToken);
        if (groupRecord is null)
            return new(false, []);
        var missingNodes = new List<string>();
        var query = db.Nodes.Where(x => x.GroupId == groupRecord.Id);
        if (!allNodes)
        {
            string[] distinct = [.. names.Distinct(StringComparer.Ordinal)];
            var existing = (await db.Nodes.AsNoTracking()
                .Where(x => x.GroupId == groupRecord.Id && distinct.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
            missingNodes.AddRange(distinct.Where(x => !existing.Contains(x)));
            query = query.Where(x => distinct.Contains(x.Name));
        }
        int updated = await query.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Deactivated, !active), cancellationToken);
        if (updated != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return new(true, missingNodes);
    }

    /// <summary>Clears, adds, or removes tags on matching nodes across selected groups.</summary>
    public async Task EditTagsAsync(
        IReadOnlyCollection<string> groups,
        bool allGroups,
        IReadOnlyCollection<string> names,
        bool allNodes,
        bool clear,
        IReadOnlyCollection<string> add,
        IReadOnlyCollection<string> remove,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var query = from node in db.Nodes.AsQueryable()
                    join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                    select new { Node = node, GroupName = g.Name };
        if (!allGroups)
            query = query.Where(x => groups.Contains(x.GroupName));
        if (!allNodes)
            query = query.Where(x => names.Contains(x.Node.Name));
        var rows = await query.ToArrayAsync(cancellationToken);
        foreach (var row in rows)
        {
            var node = row.Node;
            var values = await db.NodeValues.Where(x => x.GroupId == node.GroupId && x.NodeName == node.Name && !x.IsIdentityPsk).ToArrayAsync(cancellationToken);
            HashSet<string> existingTags;
            if (clear)
            {
                db.NodeValues.RemoveRange(values);
                existingTags = new HashSet<string>(StringComparer.Ordinal);
            }
            else
            {
                var removeTagSet = remove.ToHashSet(StringComparer.Ordinal);
                db.NodeValues.RemoveRange(values.Where(x => removeTagSet.Contains(x.Value)));
                existingTags = values.Where(x => !removeTagSet.Contains(x.Value))
                    .Select(x => x.Value)
                    .ToHashSet(StringComparer.Ordinal);
            }
            if (add.Count > 0)
            {
                int position = values.Select(x => x.Position).DefaultIfEmpty().Max() + 1;
                foreach (string tag in add.Distinct(StringComparer.Ordinal))
                {
                    if (!existingTags.Add(tag))
                        continue;
                    db.NodeValues.Add(new NodeValueRecord { GroupId = node.GroupId, NodeName = node.Name, Position = position++, Value = tag });
                }
            }
        }
        if (rows.Length != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Assigns or clears the owner of matching nodes across selected groups.</summary>
    public async Task<bool> SetOwnerAsync(
        IReadOnlyCollection<string> groups,
        bool allGroups,
        IReadOnlyCollection<string> names,
        bool allNodes,
        string? owner,
        bool unsetOwner,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int? ownerId = null;
        if (!string.IsNullOrEmpty(owner))
        {
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == owner, cancellationToken);
            if (user is null)
                return false;
            ownerId = user.Id;
        }
        var query = db.Nodes.AsQueryable();
        if (!allGroups)
        {
            int[] groupIds = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            query = query.Where(x => groupIds.Contains(x.GroupId));
        }
        if (!allNodes)
            query = query.Where(x => names.Contains(x.Name));
        var nodes = await query.ToArrayAsync(cancellationToken);
        foreach (var node in nodes)
            node.OwnerUserId = unsetOwner ? null : ownerId;
        if (nodes.Length != 0)
        {
            await BumpRevisionAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return true;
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
