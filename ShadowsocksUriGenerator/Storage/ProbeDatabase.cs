using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Utils;
using System.Linq.Expressions;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes the outcome of a probe management operation.</summary>
public enum ProbeMutationStatus
{
    /// <summary>The operation succeeded.</summary>
    Success,

    /// <summary>The probe name is invalid.</summary>
    InvalidName,

    /// <summary>The number of consecutive failures is out of range.</summary>
    InvalidThreshold,

    /// <summary>The probe owner does not exist.</summary>
    UserNotFound,

    /// <summary>The probe does not exist.</summary>
    ProbeNotFound,

    /// <summary>The probe is owned by another user.</summary>
    Forbidden,

    /// <summary>Another probe already has this name.</summary>
    DuplicateName,

    /// <summary>The user already owns the maximum number of probes.</summary>
    LimitReached,
}

/// <summary>Describes a probe and its latest run.</summary>
public sealed record ProbeInfo(
    int Id,
    string Name,
    string Owner,
    int DownConsecutiveFailures,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastRunStartedAt,
    DateTimeOffset? LastRunCompletedAt);

/// <summary>Identifies the probe and owner that a probe token belongs to.</summary>
public sealed record ProbeIdentity(int Id, string Name, int OwnerUserId, string Owner);

/// <summary>Manages probes. Only canonical token hashes are stored; callers must never pass plaintext tokens.</summary>
public sealed class ProbeDatabase(DbContextOptions<StorageContext> options, TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    /// <summary>Lists probes by name, optionally only those owned by one user.</summary>
    public async Task<IReadOnlyList<ProbeInfo>> ListAsync(int? ownerUserId = null, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var rows = await (from probe in db.Probes.AsNoTracking()
                          join owner in db.Users.AsNoTracking() on probe.OwnerUserId equals owner.Id
                          where ownerUserId == null || probe.OwnerUserId == ownerUserId
                          orderby probe.Name
                          select new
                          {
                              Probe = probe,
                              Owner = owner.Name,
                              LastRun = db.ProbeRuns.Where(x => x.ProbeId == probe.Id)
                                  .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.Id).FirstOrDefault(),
                          })
            .ToArrayAsync(cancellationToken);
        return [.. rows.Select(x => new ProbeInfo(x.Probe.Id, x.Probe.Name, x.Owner, x.Probe.DownConsecutiveFailures,
            x.Probe.CreatedAt, x.LastRun?.StartedAt, x.LastRun?.CompletedAt))];
    }

    /// <summary>Resolves the probe that a token hash belongs to.</summary>
    public async Task<ProbeIdentity?> ResolveTokenAsync(string tokenHash, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await (from probe in db.Probes.AsNoTracking()
                      join owner in db.Users.AsNoTracking() on probe.OwnerUserId equals owner.Id
                      where probe.TokenHash == tokenHash
                      select new ProbeIdentity(probe.Id, probe.Name, owner.Id, owner.Name))
            .SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>Creates a probe for a user who may own at most <paramref name="maxProbesPerUser"/> probes.</summary>
    public Task<(ProbeMutationStatus Status, int? ProbeId)> CreateAsync(
        int ownerUserId, string? name, int threshold, string tokenHash, int maxProbesPerUser, CancellationToken cancellationToken = default) =>
        CreateAsync(x => x.Id == ownerUserId, name, threshold, tokenHash, maxProbesPerUser, cancellationToken);

    /// <summary>Creates a probe for the named user on behalf of the administrator.</summary>
    public Task<(ProbeMutationStatus Status, int? ProbeId)> CreateAsync(
        string owner, string name, int threshold, string tokenHash, CancellationToken cancellationToken = default) =>
        CreateAsync(x => x.Name == owner, name, threshold, tokenHash, int.MaxValue, cancellationToken);

    /// <summary>Changes the name and failure threshold of a user's probe. Null keeps the current value.</summary>
    public Task<ProbeMutationStatus> UpdateAsync(
        int userId, int probeId, string? newName, int? threshold, CancellationToken cancellationToken = default) =>
        MutateAsync(x => x.Id == probeId, userId, (db, probe) => ApplyAsync(db, probe, newName, threshold, cancellationToken), cancellationToken);

    /// <summary>
    /// Edits a probe on behalf of the administrator. Null keeps the current value. A new owner's credentials differ, so a
    /// transfer also installs <paramref name="tokenHash"/>, discards unfinished runs, and clears the current node states.
    /// </summary>
    public async Task<(ProbeMutationStatus Status, bool Transferred)> EditAsync(
        string name, string? newName, int? threshold, string? newOwner, string tokenHash, CancellationToken cancellationToken = default)
    {
        bool transferred = false;
        var status = await MutateAsync(x => x.Name == name, null, async (db, probe) =>
        {
            if (newOwner is not null)
            {
                var owner = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == newOwner, cancellationToken);
                if (owner is null)
                    return ProbeMutationStatus.UserNotFound;
                transferred = owner.Id != probe.OwnerUserId;
                if (transferred)
                {
                    probe.OwnerUserId = owner.Id;
                    probe.TokenHash = tokenHash;
                    await db.ProbeRuns.Where(x => x.ProbeId == probe.Id && x.CompletedAt == null).ExecuteDeleteAsync(cancellationToken);
                    await db.ProbeNodeStates.Where(x => x.ProbeId == probe.Id).ExecuteDeleteAsync(cancellationToken);
                }
            }
            return await ApplyAsync(db, probe, newName, threshold, cancellationToken);
        }, cancellationToken);
        return (status, transferred && status == ProbeMutationStatus.Success);
    }

    /// <summary>Replaces the token of a user's probe. The old token stops working immediately.</summary>
    public Task<ProbeMutationStatus> RotateTokenAsync(int userId, int probeId, string tokenHash, CancellationToken cancellationToken = default) =>
        RotateTokenAsync(x => x.Id == probeId, userId, tokenHash, cancellationToken);

    /// <summary>Replaces the token of the named probe on behalf of the administrator.</summary>
    public Task<ProbeMutationStatus> RotateTokenAsync(string name, string tokenHash, CancellationToken cancellationToken = default) =>
        RotateTokenAsync(x => x.Name == name, null, tokenHash, cancellationToken);

    /// <summary>Deletes a user's probe with its runs, results, and node states.</summary>
    public Task<ProbeMutationStatus> DeleteAsync(int userId, int probeId, CancellationToken cancellationToken = default) =>
        DeleteAsync(x => x.Id == probeId, userId, cancellationToken);

    /// <summary>Deletes the named probe on behalf of the administrator.</summary>
    public Task<ProbeMutationStatus> DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        DeleteAsync(x => x.Name == name, null, cancellationToken);

    private async Task<(ProbeMutationStatus Status, int? ProbeId)> CreateAsync(
        Expression<Func<UserRecord, bool>> ownerFilter, string? name, int threshold, string tokenHash, int maxProbesPerUser, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var owner = await db.Users.AsNoTracking().SingleOrDefaultAsync(ownerFilter, cancellationToken);
        if (owner is null)
            return (ProbeMutationStatus.UserNotFound, null);
        if (await db.Probes.CountAsync(x => x.OwnerUserId == owner.Id, cancellationToken) >= maxProbesPerUser)
            return (ProbeMutationStatus.LimitReached, null);
        var probe = new ProbeRecord { OwnerUserId = owner.Id, TokenHash = tokenHash, CreatedAt = _clock.GetUtcNow() };
        var status = await ApplyAsync(db, probe, name ?? "", threshold, cancellationToken);
        if (status != ProbeMutationStatus.Success)
            return (status, null);
        db.Probes.Add(probe);
        await SaveAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (status, probe.Id);
    }

    private Task<ProbeMutationStatus> RotateTokenAsync(
        Expression<Func<ProbeRecord, bool>> filter, int? userId, string tokenHash, CancellationToken cancellationToken) =>
        MutateAsync(filter, userId, (_, probe) =>
        {
            probe.TokenHash = tokenHash;
            return Task.FromResult(ProbeMutationStatus.Success);
        }, cancellationToken);

    private Task<ProbeMutationStatus> DeleteAsync(Expression<Func<ProbeRecord, bool>> filter, int? userId, CancellationToken cancellationToken) =>
        MutateAsync(filter, userId, (db, probe) =>
        {
            db.Probes.Remove(probe);
            return Task.FromResult(ProbeMutationStatus.Success);
        }, cancellationToken);

    private async Task<ProbeMutationStatus> MutateAsync(
        Expression<Func<ProbeRecord, bool>> filter, int? userId, Func<StorageContext, ProbeRecord, Task<ProbeMutationStatus>> mutate, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var probe = await db.Probes.SingleOrDefaultAsync(filter, cancellationToken);
        if (probe is null)
            return ProbeMutationStatus.ProbeNotFound;
        if (userId is not null && probe.OwnerUserId != userId)
            return ProbeMutationStatus.Forbidden;
        var status = await mutate(db, probe);
        if (status != ProbeMutationStatus.Success)
            return status;
        await SaveAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return status;
    }

    private static async Task<ProbeMutationStatus> ApplyAsync(
        StorageContext db, ProbeRecord probe, string? name, int? threshold, CancellationToken cancellationToken)
    {
        if (name is not null)
        {
            if (!ResourceNames.IsValidName(name))
                return ProbeMutationStatus.InvalidName;
            if (await db.Probes.AnyAsync(x => x.Name == name && x.Id != probe.Id, cancellationToken))
                return ProbeMutationStatus.DuplicateName;
            probe.Name = name;
        }
        if (threshold is int value)
        {
            if (value is < 1 or > ProbeRecord.MaxDownConsecutiveFailures)
                return ProbeMutationStatus.InvalidThreshold;
            probe.DownConsecutiveFailures = value;
        }
        return ProbeMutationStatus.Success;
    }

    internal static async Task SaveAsync(StorageContext db, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
    }
}
