using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes a probe's current view of a node. Without a current observation, everything after the status is unset.</summary>
public sealed record ProbeConnectivity(
    int ProbeId,
    string Probe,
    ProbeNodeStatus Status,
    int ConsecutiveFailures,
    DateTimeOffset? LastObservedAt,
    DateTimeOffset? LastSuccessAt,
    ProbeOutcome? TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome? UdpOutcome,
    int? UdpLatencyMs);

/// <summary>Describes how every probe currently sees a node.</summary>
public sealed record NodeConnectivity(Guid NodeId, string Node, int GroupId, string Group, IReadOnlyList<ProbeConnectivity> Probes);

/// <summary>Describes a past result of testing a node.</summary>
public sealed record ProbeHistoryEntry(
    int ProbeId,
    string Probe,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    ProbeOutcome TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome UdpOutcome,
    int? UdpLatencyMs);

/// <summary>Contains a page of a node's results, newest first, and the cursor for the next page if there is one.</summary>
public sealed record NodeConnectivityHistory(
    Guid NodeId, string Node, int GroupId, string Group, IReadOnlyList<ProbeHistoryEntry> Results, long? NextBeforeRunId);

/// <summary>Reads current and past node connectivity.</summary>
public sealed class ProbeConnectivityDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>
    /// Gets the connectivity of the nodes visible to a user, optionally in one group.
    /// Returns <see langword="null"/> if the group does not exist or is not visible to the user.
    /// </summary>
    public Task<IReadOnlyList<NodeConnectivity>?> GetVisibleAsync(int userId, int? groupId = null, CancellationToken cancellationToken = default) =>
        GetCurrentAsync(async db =>
        {
            var nodes = VisibleNodes(db, userId);
            if (groupId is null)
                return nodes;
            nodes = nodes.Where(x => x.GroupId == groupId);
            bool visible = await db.Groups.AnyAsync(x => x.Id == groupId && (x.IsPublic || x.OwnerUserId == userId
                || db.Memberships.Any(m => m.GroupId == x.Id && m.UserId == userId)), cancellationToken)
                || await nodes.AnyAsync(cancellationToken);
            return visible ? nodes : null;
        }, cancellationToken);

    /// <summary>
    /// Gets the connectivity of all nodes, or of those in the named groups, on behalf of the administrator.
    /// Returns <see langword="null"/> if a group does not exist.
    /// </summary>
    public Task<IReadOnlyList<NodeConnectivity>?> GetAllAsync(IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default) =>
        GetCurrentAsync(async db =>
        {
            var nodes = db.Nodes.AsNoTracking();
            if (groups.Count == 0)
                return nodes;
            var groupIds = await db.Groups.Where(x => groups.Contains(x.Name)).Select(x => x.Id).ToArrayAsync(cancellationToken);
            return groupIds.Length == groups.Distinct(StringComparer.Ordinal).Count() ? nodes.Where(x => groupIds.Contains(x.GroupId)) : null;
        }, cancellationToken);

    /// <summary>
    /// Gets past results of a node visible to a user, newest first.
    /// Returns <see langword="null"/> if the node does not exist or is not visible to the user.
    /// </summary>
    public async Task<NodeConnectivityHistory?> GetHistoryAsync(
        int userId, Guid nodeId, TrafficRange range, int? probeId, long? beforeRunId, int limit, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var node = await (from visible in VisibleNodes(db, userId)
                          join g in db.Groups on visible.GroupId equals g.Id
                          where visible.Uuid == nodeId
                          select new { visible.Id, visible.Name, visible.GroupId, Group = g.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (node is null)
            return null;

        // One extra row tells whether there is another page.
        var rows = await (from result in db.ProbeResults.AsNoTracking()
                          join run in db.ProbeRuns on result.RunId equals run.Id
                          join probe in db.Probes on run.ProbeId equals probe.Id
                          where result.NodeId == node.Id
                              && (range.From == null || run.StartedAt >= range.From)
                              && (range.ToExclusive == null || run.StartedAt < range.ToExclusive)
                              && (probeId == null || run.ProbeId == probeId)
                              && (beforeRunId == null || result.RunId < beforeRunId)
                          orderby result.RunId descending
                          select new { Result = result, run.StartedAt, run.CompletedAt, run.ProbeId, Probe = probe.Name })
            .Take(limit + 1)
            .ToArrayAsync(cancellationToken);
        return new(nodeId, node.Name, node.GroupId, node.Group,
            [.. rows.Take(limit).Select(x => new ProbeHistoryEntry(x.ProbeId, x.Probe, x.StartedAt, x.CompletedAt!.Value,
                x.Result.TcpOutcome, x.Result.TcpLatencyMs, x.Result.UdpOutcome, x.Result.UdpLatencyMs))],
            rows.Length > limit ? rows[limit - 1].Result.RunId : null);
    }

    private async Task<IReadOnlyList<NodeConnectivity>?> GetCurrentAsync(
        Func<StorageContext, Task<IQueryable<NodeRecord>?>> selectNodes, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");

        var query = await selectNodes(db);
        if (query is null)
            return null;
        var nodes = await (from node in query
                           join g in db.Groups on node.GroupId equals g.Id
                           orderby g.Name, node.Name
                           select new { Node = node, Group = g.Name })
            .ToArrayAsync(cancellationToken);
        var probes = await db.Probes.AsNoTracking().OrderBy(x => x.Name).ToArrayAsync(cancellationToken);
        var credentials = await ProbeTargets.LoadCredentialsAsync(db, [.. probes.Select(x => x.OwnerUserId).Distinct()], cancellationToken);
        var states = await db.ProbeNodeStates.AsNoTracking()
            .Where(x => query.Any(node => node.Id == x.NodeId))
            .ToDictionaryAsync(x => (x.ProbeId, x.NodeId), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return [.. nodes.Select(x => new NodeConnectivity(x.Node.Uuid, x.Node.Name, x.Node.GroupId, x.Group, [.. probes.Select(probe =>
        {
            var (status, state) = ProbeTargets.Evaluate(probe, x.Node,
                credentials.GetValueOrDefault((probe.OwnerUserId, x.Node.GroupId))?.Hash, states.GetValueOrDefault((probe.Id, x.Node.Id)));
            return new ProbeConnectivity(probe.Id, probe.Name, status, state?.ConsecutiveFailures ?? 0, state?.LastObservedAt, state?.LastSuccessAt,
                state?.LastTcpOutcome, state?.LastTcpLatencyMs, state?.LastUdpOutcome, state?.LastUdpLatencyMs);
        })]))];
    }

    // Everyone can see public groups. Private groups are limited to members, the group owner, and each node's owner.
    private static IQueryable<NodeRecord> VisibleNodes(StorageContext db, int userId) =>
        db.Nodes.AsNoTracking().Where(node => node.OwnerUserId == userId
            || db.Groups.Any(x => x.Id == node.GroupId && (x.IsPublic || x.OwnerUserId == userId))
            || db.Memberships.Any(x => x.GroupId == node.GroupId && x.UserId == userId));
}
