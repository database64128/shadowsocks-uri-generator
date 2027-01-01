using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes the outcome of a probe run operation.</summary>
public enum ProbeRunStatus
{
    /// <summary>The operation succeeded.</summary>
    Success,

    /// <summary>The token does not belong to a probe.</summary>
    InvalidToken,

    /// <summary>The name sent by the probe differs from the name of the token's probe.</summary>
    NameMismatch,

    /// <summary>The probe started its previous run too recently.</summary>
    RateLimited,

    /// <summary>The probe can test more nodes than one run may contain.</summary>
    TooManyTargets,

    /// <summary>The run does not exist or belongs to another probe.</summary>
    RunNotFound,

    /// <summary>The probe has started a newer run.</summary>
    Superseded,
}

/// <summary>Represents the outcome of starting a run. The targets contain credentials of the probe's owner.</summary>
public sealed record ProbeRunStart(ProbeRunStatus Status, long RunId = 0, IReadOnlyList<ProbeTarget>? Targets = null, TimeSpan RetryAfter = default);

/// <summary>Represents a node's result as reported by a probe, together with the configuration that was tested.</summary>
public sealed record ProbeReport(
    Guid NodeId,
    long EndpointVersion,
    string CredentialHash,
    ProbeOutcome TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome UdpOutcome,
    int? UdpLatencyMs);

/// <summary>Issues probe runs and records their results.</summary>
public sealed class ProbeRunDatabase(DbContextOptions<StorageContext> options, TimeProvider? timeProvider = null)
{
    /// <summary>The highest number of nodes in one run, both when it starts and when its results are submitted.</summary>
    public const int MaxTargetsPerRun = 10_000;

    /// <summary>The highest accepted number of days to keep completed runs.</summary>
    public const int MaxRetentionDays = 36_500;

    private const int DeleteBatchSize = 500;
    private static readonly TimeSpan DeleteBatchPause = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MinimumRunInterval = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Starts a run for the probe that the token hash belongs to.</summary>
    public async Task<ProbeRunStart> StartAsync(string tokenHash, string name, bool ipv4, bool ipv6, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var probe = await db.Probes.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == tokenHash, cancellationToken);
        if (probe is null)
            return new(ProbeRunStatus.InvalidToken);
        if (probe.Name != name)
            return new(ProbeRunStatus.NameMismatch);

        var now = _clock.GetUtcNow();
        var lastStartedAt = await db.ProbeRuns.Where(x => x.ProbeId == probe.Id)
            .OrderByDescending(x => x.Id)
            .Select(x => (DateTimeOffset?)x.StartedAt)
            .FirstOrDefaultAsync(cancellationToken);
        // If the clock was set back, the newest run lies in the future and must not lock the probe out.
        if (now - lastStartedAt is { } elapsed && elapsed >= TimeSpan.Zero && elapsed < MinimumRunInterval)
            return new(ProbeRunStatus.RateLimited, RetryAfter: MinimumRunInterval - elapsed);

        var targets = await ProbeTargets.LoadAsync(db, probe.OwnerUserId, ipv4, ipv6, null, cancellationToken);
        if (targets.Length > MaxTargetsPerRun)
            return new(ProbeRunStatus.TooManyTargets);

        var run = new ProbeRunRecord { ProbeId = probe.Id, StartedAt = now, IPv4 = ipv4, IPv6 = ipv6 };
        db.ProbeRuns.Add(run);
        await ProbeDatabase.SaveAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(ProbeRunStatus.Success, run.Id, targets);
    }

    /// <summary>
    /// Records the results of a run once. Entries whose node or credential changed since the run started are discarded, and
    /// repeating a completed run has no effect.
    /// </summary>
    public async Task<(ProbeRunStatus Status, int Discarded)> CompleteAsync(
        string tokenHash, long runId, IReadOnlyCollection<ProbeReport> reports, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var probe = await db.Probes.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == tokenHash, cancellationToken);
        if (probe is null)
            return (ProbeRunStatus.InvalidToken, 0);
        var run = await db.ProbeRuns.SingleOrDefaultAsync(x => x.Id == runId && x.ProbeId == probe.Id, cancellationToken);
        if (run is null)
            return (ProbeRunStatus.RunNotFound, 0);
        if (run.CompletedAt is not null)
            return (ProbeRunStatus.Success, 0);
        if (await db.ProbeRuns.AnyAsync(x => x.ProbeId == probe.Id && x.Id > run.Id, cancellationToken))
            return (ProbeRunStatus.Superseded, 0);

        var now = _clock.GetUtcNow();
        run.CompletedAt = now < run.StartedAt ? run.StartedAt : now;
        Guid[] nodeUuids = [.. reports.Select(x => x.NodeId)];
        var targets = (await ProbeTargets.LoadAsync(db, probe.OwnerUserId, run.IPv4, run.IPv6, nodeUuids, cancellationToken)).ToDictionary(x => x.NodeUuid);
        int[] nodeIds = [.. targets.Values.Select(x => x.NodeId)];
        var states = await db.ProbeNodeStates.Where(x => x.ProbeId == probe.Id && EF.Parameter(nodeIds).Contains(x.NodeId))
            .ToDictionaryAsync(x => x.NodeId, cancellationToken);
        var accepted = new List<int>(reports.Count);
        int discarded = 0;
        foreach (var report in reports)
        {
            if (!targets.TryGetValue(report.NodeId, out var target)
                || target.EndpointVersion != report.EndpointVersion || target.CredentialHash != report.CredentialHash)
            {
                discarded++;
                continue;
            }

            db.ProbeResults.Add(new ProbeResultRecord
            {
                RunId = run.Id,
                NodeId = target.NodeId,
                TcpOutcome = report.TcpOutcome,
                TcpLatencyMs = report.TcpLatencyMs,
                UdpOutcome = report.UdpOutcome,
                UdpLatencyMs = report.UdpLatencyMs,
            });
            if (!states.TryGetValue(target.NodeId, out var state))
            {
                state = new ProbeNodeStateRecord { ProbeId = probe.Id, NodeId = target.NodeId };
                db.ProbeNodeStates.Add(state);
            }
            state.Observe(report, run.CompletedAt.Value);
            accepted.Add(target.NodeId);
        }
        if (accepted.Count == 0)
            await ProbeDatabase.SaveAsync(db, cancellationToken);
        else
        {
            await db.SaveChangesAsync(cancellationToken);
            await TagRuleSynchronizer.FinishWriteAsync(db, db.Nodes.Where(x => EF.Parameter(accepted).Contains(x.Id)), cancellationToken, probe.Id);
        }
        await transaction.CommitAsync(cancellationToken);
        return (ProbeRunStatus.Success, discarded);
    }

    /// <summary>
    /// Deletes completed runs older than <paramref name="retentionDays"/> days, or none of them if it is 0, and unfinished runs
    /// older than 24 hours. Results are deleted with their run, while current node states are kept. Returns the number of deleted runs.
    /// </summary>
    public async Task<int> DeleteExpiredAsync(int retentionDays, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var abandonedBefore = now.AddDays(-1);
        DateTimeOffset? completedBefore = retentionDays == 0 ? null : now.AddDays(-retentionDays);
        await using var db = new StorageContext(options);
        for (int total = 0; ;)
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                int deleted = await db.ProbeRuns
                    .Where(x => x.CompletedAt == null ? x.StartedAt < abandonedBefore : x.StartedAt < completedBefore)
                    .OrderBy(x => x.StartedAt)
                    .Take(DeleteBatchSize)
                    .ExecuteDeleteAsync(cancellationToken);
                if (deleted != 0)
                    await ProbeDatabase.SaveAsync(db, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                total += deleted;
                if (deleted < DeleteBatchSize)
                    return total;
            }
            // Give waiting writers a chance to take the lock.
            await Task.Delay(DeleteBatchPause, cancellationToken);
        }
    }
}
