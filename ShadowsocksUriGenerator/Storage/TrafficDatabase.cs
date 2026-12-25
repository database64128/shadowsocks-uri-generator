using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.SSMv1;
using System.Globalization;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Traffic counters reported by SSMv1.</summary>
public readonly record struct TrafficCounters(
    long DownlinkPackets,
    long DownlinkBytes,
    long UplinkPackets,
    long UplinkBytes,
    long TcpSessions,
    long UdpSessions)
{
    /// <summary>Gets a zero counter set.</summary>
    public static TrafficCounters Zero => default;

    /// <summary>Gets the total transferred bytes.</summary>
    public long TotalBytes => DownlinkBytes + UplinkBytes;

    /// <summary>Adds another counter set.</summary>
    public TrafficCounters Add(TrafficCounters other) => new(
        DownlinkPackets + other.DownlinkPackets,
        DownlinkBytes + other.DownlinkBytes,
        UplinkPackets + other.UplinkPackets,
        UplinkBytes + other.UplinkBytes,
        TcpSessions + other.TcpSessions,
        UdpSessions + other.UdpSessions);

    /// <summary>Creates counters from an SSMv1 stats object.</summary>
    public static TrafficCounters From(SSMv1StatsBase stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.DownlinkPackets);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.DownlinkBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.UplinkPackets);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.UplinkBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.TcpSessions);
        ArgumentOutOfRangeException.ThrowIfNegative(stats.UdpSessions);
        return new(
            stats.DownlinkPackets,
            stats.DownlinkBytes,
            stats.UplinkPackets,
            stats.UplinkBytes,
            stats.TcpSessions,
            stats.UdpSessions);
    }
}

/// <summary>A half-open time range. The start is inclusive and the end is exclusive.</summary>
public sealed record TrafficRange(DateTimeOffset? From, DateTimeOffset? ToExclusive)
{
    /// <summary>Gets an unbounded range.</summary>
    public static TrafficRange All { get; } = new(null, null);

    private static readonly DateTimeOffset MaxDay = new(DateOnly.MaxValue.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
    private static readonly string[] OffsetInstantFormats = ["yyyy-MM-ddTHH:mm:ssZ", "yyyy-MM-ddTHH:mm:sszzz"];
    private static readonly string[] PlainInstantFormats = ["yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss"];

    /// <summary>Gets the last 30 days ending at the given instant.</summary>
    public static TrafficRange Last30Days(DateTimeOffset now) => new(now.AddDays(-30), now);

    /// <summary>Parses an inclusive date-only range. Dates are interpreted in UTC.</summary>
    public static bool TryParseDateRange(string? from, string? to, out TrafficRange range)
    {
        range = All;
        DateTimeOffset start;
        DateTimeOffset end;
        if (string.IsNullOrWhiteSpace(from))
            start = DateTimeOffset.MinValue;
        else if (!TryParseDate(from, out start))
            return false;
        if (string.IsNullOrWhiteSpace(to))
            end = DateTimeOffset.MaxValue;
        else if (!TryParseDate(to, out end))
            return false;
        if (start > end)
            return false;
        DateTimeOffset? toExclusive = null;
        if (!string.IsNullOrWhiteSpace(to))
            toExclusive = end == MaxDay ? DateTimeOffset.MaxValue : end.AddDays(1);
        range = new(
            string.IsNullOrWhiteSpace(from) ? null : start,
            toExclusive);
        return true;
    }

    /// <summary>Parses a range whose bounds are either UTC dates or second-precision instants.</summary>
    /// <remarks>
    /// Date-only bounds select whole UTC days, and the end date stays inclusive. Instant bounds are
    /// half-open: the end instant is excluded. Instants without an offset are interpreted as UTC.
    /// </remarks>
    public static bool TryParseRange(string? from, string? to, out TrafficRange range)
    {
        range = All;
        DateTimeOffset? start = null;
        DateTimeOffset? end = null;
        if (!string.IsNullOrWhiteSpace(from) && !TryParseStart(from, out start))
            return false;
        if (!string.IsNullOrWhiteSpace(to) && !TryParseEnd(to, out end))
            return false;
        if (start is not null && end is not null && start.Value >= end.Value)
            return false;
        range = new(start, end);
        return true;
    }

    private static bool TryParseStart(string value, out DateTimeOffset? bound)
    {
        bound = null;
        if (TryParseDate(value, out var date))
        {
            bound = date;
            return true;
        }
        if (!TryParseInstant(value, out var instant))
            return false;
        bound = instant;
        return true;
    }

    private static bool TryParseEnd(string value, out DateTimeOffset? bound)
    {
        bound = null;
        if (TryParseDate(value, out var date))
        {
            bound = date == MaxDay ? DateTimeOffset.MaxValue : date.AddDays(1);
            return true;
        }
        if (!TryParseInstant(value, out var instant))
            return false;
        bound = instant;
        return true;
    }

    /// <summary>Parses one UTC date in yyyy-MM-dd form.</summary>
    public static bool TryParseDate(string value, out DateTimeOffset date)
    {
        date = default;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        date = new DateTimeOffset(parsed.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
        return true;
    }

    /// <summary>Parses one second-precision instant in ISO 8601 form. Offsets are honored, otherwise UTC is assumed.</summary>
    public static bool TryParseInstant(string value, out DateTimeOffset instant)
    {
        instant = default;
        if (DateTimeOffset.TryParseExact(value, OffsetInstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
        {
            instant = withOffset;
            return true;
        }
        if (!DateTime.TryParseExact(value, PlainInstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var plain))
            return false;
        instant = new DateTimeOffset(plain);
        return true;
    }

    /// <summary>Formats the range for human-readable output.</summary>
    public string Describe()
    {
        if (From is null && ToExclusive is null)
            return "all time (UTC)";
        string from = From?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "beginning";
        if (ToExclusive is null)
            return $"{from} to now UTC";
        var end = ToExclusive.Value;
        if (end == DateTimeOffset.MaxValue)
            return $"{from} to end UTC";
        if (end > DateTimeOffset.MinValue && end.UtcDateTime.TimeOfDay == TimeSpan.Zero)
            return $"{from} to {end.AddTicks(-1).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC";
        return $"{from} to {end.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC (exclusive end)";
    }
}

/// <summary>Aggregated SSMv1 traffic for one user.</summary>
public sealed record SsmUserTraffic(string UserName, int? UserId, TrafficCounters Counters);

/// <summary>Aggregated SSMv1 traffic for one group in a requested range.</summary>
public sealed record SsmGroupTraffic(
    string Group,
    TrafficRange Range,
    TrafficCounters Totals,
    IReadOnlyList<SsmUserTraffic> Users,
    int SampleCount);

/// <summary>Aggregated SSMv1 traffic for one user in one group.</summary>
public sealed record SsmUserGroupTraffic(string Group, TrafficCounters Counters);

/// <summary>One member's usage in a group report.</summary>
public sealed record TrafficMemberUsage(
    string UserName,
    TrafficCounters Traffic,
    long OutlineBytes,
    long DataLimitInBytes,
    long LifetimeBytesUsed,
    long BytesRemaining)
{
    /// <summary>Gets the SSMv1 bytes in the requested range. Outline's current counter is reported separately.</summary>
    public long TotalBytes => Traffic.TotalBytes;
    /// <summary>Gets SSMv1 bytes plus Outline's current counter for lifetime limit calculations.</summary>
    public long CombinedBytes => Traffic.TotalBytes + OutlineBytes;
}

/// <summary>One group's usage report.</summary>
public sealed record TrafficGroupUsage(
    string Group,
    TrafficRange Range,
    TrafficCounters Traffic,
    long OutlineBytes,
    long DataLimitInBytes,
    long PerUserDataLimitInBytes,
    long LifetimeBytesUsed,
    long BytesRemaining,
    IReadOnlyList<TrafficMemberUsage> Members)
{
    /// <summary>Gets the SSMv1 bytes in the requested range. Outline's current counter is reported separately.</summary>
    public long TotalBytes => Traffic.TotalBytes;
    /// <summary>Gets SSMv1 bytes plus Outline's current counter for lifetime limit calculations.</summary>
    public long CombinedBytes => Traffic.TotalBytes + OutlineBytes;
}

/// <summary>One user's usage in one group.</summary>
public sealed record TrafficUserGroupUsage(
    string Group,
    TrafficCounters Traffic,
    long OutlineBytes,
    long DataLimitInBytes,
    long LifetimeBytesUsed,
    long BytesRemaining)
{
    /// <summary>Gets the SSMv1 bytes in the requested range. Outline's current counter is reported separately.</summary>
    public long TotalBytes => Traffic.TotalBytes;
    /// <summary>Gets SSMv1 bytes plus Outline's current counter for lifetime limit calculations.</summary>
    public long CombinedBytes => Traffic.TotalBytes + OutlineBytes;
}

/// <summary>
/// Stores and aggregates SSMv1 traffic samples. Samples are immutable observations of the
/// counters returned by <c>GET /stats?clear=true</c>, so reports sum samples instead of
/// maintaining mutable lifetime counters on users or groups.
/// </summary>
public sealed class TrafficDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Gets aggregated SSMv1 traffic for one group.</summary>
    public async Task<SsmGroupTraffic?> GetSsmGroupAsync(
        string group,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        int? groupId = await GroupIds.ResolveAsync(db, group, cancellationToken);
        return groupId is null
            ? null
            : await GetSsmGroupAsync(groupId.Value, group, range, cancellationToken);
    }

    /// <summary>Gets aggregated SSMv1 traffic for one group by numeric group ID.</summary>
    public async Task<SsmGroupTraffic?> GetSsmGroupAsync(
        int groupId,
        string groupName,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");

        var sampleQuery = ApplyRange(db.SsmTrafficSamples.AsNoTracking().Where(x => x.GroupId == groupId), range);
        var summary = await sampleQuery
            .GroupBy(_ => 1)
            .Select(g => new
            {
                SampleCount = g.Count(),
                DownlinkPackets = g.Sum(x => x.DownlinkPackets),
                DownlinkBytes = g.Sum(x => x.DownlinkBytes),
                UplinkPackets = g.Sum(x => x.UplinkPackets),
                UplinkBytes = g.Sum(x => x.UplinkBytes),
                TcpSessions = g.Sum(x => x.TcpSessions),
                UdpSessions = g.Sum(x => x.UdpSessions),
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (summary is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(groupName, range, TrafficCounters.Zero, [], 0);
        }

        var sampleIdsQuery = sampleQuery.Select(x => new { x.Id });
        var userRows = await (from user in db.SsmUserTrafficSamples.AsNoTracking()
                              join sample in sampleIdsQuery on user.SampleId equals sample.Id
                              join localUser in db.Users.AsNoTracking() on user.UserId equals localUser.Id into localUsers
                              from localUser in localUsers.DefaultIfEmpty()
                              let resolvedName = localUser != null ? localUser.Name : (user.UserName ?? "")
                              group user by new { user.UserId, UserName = resolvedName } into g
                              select new
                              {
                                  g.Key.UserName,
                                  g.Key.UserId,
                                  DownlinkPackets = g.Sum(x => x.DownlinkPackets),
                                  DownlinkBytes = g.Sum(x => x.DownlinkBytes),
                                  UplinkPackets = g.Sum(x => x.UplinkPackets),
                                  UplinkBytes = g.Sum(x => x.UplinkBytes),
                                  TcpSessions = g.Sum(x => x.TcpSessions),
                                  UdpSessions = g.Sum(x => x.UdpSessions),
                              })
            .ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var totals = new TrafficCounters(
            summary.DownlinkPackets,
            summary.DownlinkBytes,
            summary.UplinkPackets,
            summary.UplinkBytes,
            summary.TcpSessions,
            summary.UdpSessions);

        var users = userRows
            .Select(x => new SsmUserTraffic(
                x.UserName,
                x.UserId,
                new TrafficCounters(x.DownlinkPackets, x.DownlinkBytes, x.UplinkPackets, x.UplinkBytes, x.TcpSessions, x.UdpSessions)))
            .OrderByDescending(x => x.Counters.TotalBytes)
            .ThenBy(x => x.UserName, StringComparer.Ordinal)
            .ToArray();
        return new(groupName, range, totals, users, summary.SampleCount);
    }

    /// <summary>Gets aggregated SSMv1 traffic for one user across all groups.</summary>
    public async Task<IReadOnlyList<SsmUserGroupTraffic>> GetSsmUserAsync(
        int userId,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await GetSsmUserAsync(db, userId, range, cancellationToken);
    }

    private static async Task<IReadOnlyList<SsmUserGroupTraffic>> GetSsmUserAsync(
        StorageContext db,
        int userId,
        TrafficRange range,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? fromInstant = range.From;
        DateTimeOffset? toInstant = range.ToExclusive;
        var rows = await (from sample in db.SsmUserTrafficSamples.AsNoTracking()
                          join parent in db.SsmTrafficSamples.AsNoTracking() on sample.SampleId equals parent.Id
                          join g in db.Groups.AsNoTracking() on parent.GroupId equals g.Id
                          where sample.UserId == userId
                          where fromInstant == null || parent.CollectedAt >= fromInstant
                          where toInstant == null || parent.CollectedAt < toInstant
                          group sample by g.Name into grouped
                          select new
                          {
                              GroupName = grouped.Key,
                              DownlinkPackets = grouped.Sum(x => x.DownlinkPackets),
                              DownlinkBytes = grouped.Sum(x => x.DownlinkBytes),
                              UplinkPackets = grouped.Sum(x => x.UplinkPackets),
                              UplinkBytes = grouped.Sum(x => x.UplinkBytes),
                              TcpSessions = grouped.Sum(x => x.TcpSessions),
                              UdpSessions = grouped.Sum(x => x.UdpSessions),
                          })
            .ToArrayAsync(cancellationToken);

        return [.. rows
            .OrderBy(x => x.GroupName, StringComparer.Ordinal)
            .Select(x => new SsmUserGroupTraffic(
                x.GroupName,
                new TrafficCounters(
                    x.DownlinkPackets,
                    x.DownlinkBytes,
                    x.UplinkPackets,
                    x.UplinkBytes,
                    x.TcpSessions,
                    x.UdpSessions)))];
    }

    /// <summary>Gets usage reports for all groups.</summary>
    public async Task<IReadOnlyList<TrafficGroupUsage>> ListGroupUsageAsync(
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");
        var result = await ListGroupUsageAsync(db, null, range, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal static async Task<TrafficGroupUsage?> GetGroupUsageAsync(
        StorageContext db,
        int groupId,
        TrafficRange range,
        CancellationToken cancellationToken) =>
        (await ListGroupUsageAsync(db, groupId, range, cancellationToken)).SingleOrDefault();

    private static async Task<IReadOnlyList<TrafficGroupUsage>> ListGroupUsageAsync(
        StorageContext db,
        int? groupId,
        TrafficRange range,
        CancellationToken cancellationToken)
    {
        var groups = await db.Groups.AsNoTracking()
            .Where(x => groupId == null || x.Id == groupId)
            .OrderBy(x => x.Name)
            .Select(x => new { x.Id, x.Name, x.DataLimitInBytes, x.PerUserDataLimitInBytes })
            .ToArrayAsync(cancellationToken);
        if (groups.Length == 0)
            return [];
        var groupNamesById = groups.ToDictionary(x => x.Id, x => x.Name);

        var membershipRows = await db.Memberships.AsNoTracking()
            .Where(x => groupId == null || x.GroupId == groupId)
            .Select(x => new { x.UserId, x.GroupId, x.DataLimitInBytes })
            .ToArrayAsync(cancellationToken);
        var userRows = await db.Users.AsNoTracking()
            .Select(x => new { x.Id, x.Name, x.PerGroupDataLimitInBytes })
            .ToArrayAsync(cancellationToken);
        var usersByName = userRows.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var userNamesById = userRows.ToDictionary(x => x.Id, x => x.Name);
        var outlineKeyRows = await db.OutlineKeys.AsNoTracking()
            .Where(x => groupId == null || x.GroupId == groupId)
            .Select(x => new { x.GroupId, x.Id, x.Name, x.DataLimit })
            .ToArrayAsync(cancellationToken);
        var outlineUsageRows = await db.OutlineUsage.AsNoTracking()
            .Where(x => groupId == null || x.GroupId == groupId)
            .ToArrayAsync(cancellationToken);

        var memberships = membershipRows
            .Select(x => new { UserName = userNamesById[x.UserId], GroupName = groupNamesById[x.GroupId], x.DataLimitInBytes })
            .OrderBy(x => x.UserName, StringComparer.Ordinal)
            .ToArray();
        var outlineKeys = outlineKeyRows
            .Select(x => new { GroupName = groupNamesById[x.GroupId], x.Id, x.Name, x.DataLimit })
            .ToArray();
        var outlineUsage = outlineUsageRows.ToDictionary(
            x => (GroupName: groupNamesById[x.GroupId], x.KeyId),
            x => x.Bytes);

        var periodSamples = await SampleRows(db, groupId, range, cancellationToken);
        var lifetimeSamples = range.From is null && range.ToExclusive is null
            ? periodSamples
            : await SampleRows(db, groupId, TrafficRange.All, cancellationToken);
        var periodUsers = await UserSampleRows(db, groupId, range, cancellationToken);
        var lifetimeUsers = range.From is null && range.ToExclusive is null
            ? periodUsers
            : await UserSampleRows(db, groupId, TrafficRange.All, cancellationToken);

        var periodByGroup = SumByGroup(periodSamples);
        var lifetimeByGroup = SumByGroup(lifetimeSamples);
        var periodByUserId = SumByUserId(periodUsers);
        var lifetimeByUserId = SumByUserId(lifetimeUsers);
        var periodByUnlinkedName = SumByUnlinkedName(periodUsers);
        var lifetimeByUnlinkedName = SumByUnlinkedName(lifetimeUsers);

        var keysByGroup = outlineKeys
            .Select(key => new OutlineKeyRow(
                key.GroupName,
                key.Id,
                key.Name,
                key.DataLimit,
                ParseKeyId(key.Id) is int keyId ? outlineUsage.GetValueOrDefault((key.GroupName, keyId)) : 0L))
            .GroupBy(x => x.GroupName, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
        var outlineByGroup = keysByGroup.ToDictionary(
            x => x.Key,
            x => x.Value.Aggregate(0L, (sum, key) => sum + key.Bytes),
            StringComparer.Ordinal);
        var membershipsByGroup = memberships
            .GroupBy(x => x.GroupName, StringComparer.Ordinal)
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);

        var result = new List<TrafficGroupUsage>(groups.Length);
        foreach (var group in groups)
        {
            var members = membershipsByGroup.GetValueOrDefault(group.Name) ?? [];
            var outline = keysByGroup.GetValueOrDefault(group.Name) ?? [];
            var memberNames = members.Select(x => x.UserName)
                .Concat(outline.Select(x => x.Name))
                .Concat(periodByUserId.Where(x => x.Key.Group == group.Name && userNamesById.ContainsKey(x.Key.UserId)).Select(x => userNamesById[x.Key.UserId]))
                .Concat(lifetimeByUserId.Where(x => x.Key.Group == group.Name && userNamesById.ContainsKey(x.Key.UserId)).Select(x => userNamesById[x.Key.UserId]))
                .Concat(periodByUnlinkedName.Where(x => x.Key.Group == group.Name && !usersByName.ContainsKey(x.Key.User)).Select(x => x.Key.User))
                .Concat(lifetimeByUnlinkedName.Where(x => x.Key.Group == group.Name && !usersByName.ContainsKey(x.Key.User)).Select(x => x.Key.User))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
            var memberRows = new List<TrafficMemberUsage>(memberNames.Length);
            foreach (string userName in memberNames)
            {
                var membership = members.FirstOrDefault(x => string.Equals(x.UserName, userName, StringComparison.Ordinal));
                TrafficCounters periodCounters;
                long lifetimeBytes;
                long userPerGroupLimit;
                if (usersByName.TryGetValue(userName, out var existingUser))
                {
                    periodCounters = periodByUserId.GetValueOrDefault((group.Name, existingUser.Id));
                    lifetimeBytes = lifetimeByUserId.GetValueOrDefault((group.Name, existingUser.Id)).TotalBytes;
                    userPerGroupLimit = existingUser.PerGroupDataLimitInBytes;
                }
                else
                {
                    periodCounters = periodByUnlinkedName.GetValueOrDefault((group.Name, userName));
                    lifetimeBytes = lifetimeByUnlinkedName.GetValueOrDefault((group.Name, userName)).TotalBytes;
                    userPerGroupLimit = 0L;
                }
                long outlineBytes = outline
                    .Where(x => string.Equals(x.Name, userName, StringComparison.Ordinal))
                    .Aggregate(0L, (sum, key) => sum + key.Bytes);
                long limit = membership is { DataLimitInBytes: > 0 }
                    ? membership.DataLimitInBytes
                    : userPerGroupLimit > 0
                        ? userPerGroupLimit
                        : group.PerUserDataLimitInBytes;
                long used = lifetimeBytes + outlineBytes;
                memberRows.Add(new(
                    userName,
                    periodCounters,
                    outlineBytes,
                    limit,
                    used,
                    limit > used ? limit - used : 0L));
            }

            long groupLifetime = lifetimeByGroup.GetValueOrDefault(group.Name).TotalBytes + outlineByGroup.GetValueOrDefault(group.Name);
            result.Add(new(
                group.Name,
                range,
                periodByGroup.GetValueOrDefault(group.Name),
                outlineByGroup.GetValueOrDefault(group.Name),
                group.DataLimitInBytes,
                group.PerUserDataLimitInBytes,
                groupLifetime,
                group.DataLimitInBytes > groupLifetime ? group.DataLimitInBytes - groupLifetime : 0L,
                memberRows));
        }
        return result;
    }

    /// <summary>Gets usage reports for one user across groups.</summary>
    public async Task<IReadOnlyList<TrafficUserGroupUsage>> GetUserUsageAsync(
        int userId,
        string userName,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await db.Database.OpenConnectionAsync(cancellationToken);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var readTransaction = connection.BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(readTransaction, cancellationToken)
            ?? throw new InvalidOperationException("Failed to attach the SQLite read transaction.");

        long userPerGroupLimit = await db.Users.AsNoTracking()
            .Where(x => x.Id == userId)
            .Select(x => x.PerGroupDataLimitInBytes)
            .SingleOrDefaultAsync(cancellationToken);
        var memberships = await db.Memberships.AsNoTracking()
            .Where(x => x.UserId == userId)
            .OrderBy(x => x.GroupId)
            .Select(x => new { x.GroupId, x.DataLimitInBytes })
            .ToArrayAsync(cancellationToken);

        var period = (await GetSsmUserAsync(db, userId, range, cancellationToken))
            .ToDictionary(x => x.Group, x => x.Counters, StringComparer.Ordinal);
        var lifetimeRange = range.From is null && range.ToExclusive is null
            ? period
            : (await GetSsmUserAsync(db, userId, TrafficRange.All, cancellationToken))
                .ToDictionary(x => x.Group, x => x.Counters, StringComparer.Ordinal);

        if (memberships.Length == 0 && lifetimeRange.Count == 0 && period.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }

        int[] groupIds = [.. memberships.Select(x => x.GroupId).Distinct()];
        var groups = groupIds.Length == 0
            ? []
            : await db.Groups.AsNoTracking()
                .Where(x => groupIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Name, x.DataLimitInBytes, x.PerUserDataLimitInBytes })
                .ToDictionaryAsync(x => x.Id, x => x, cancellationToken);
        var outlineKeyRows = groupIds.Length == 0
            ? []
            : await db.OutlineKeys.AsNoTracking()
                .Where(x => groupIds.Contains(x.GroupId) && x.Name == userName)
                .Select(x => new { x.GroupId, x.Id })
                .ToArrayAsync(cancellationToken);
        var keyIds = outlineKeyRows
            .Select(x => (x.GroupId, KeyId: ParseKeyId(x.Id)))
            .Where(x => x.KeyId is >= 0)
            .Select(x => (x.GroupId, KeyId: x.KeyId!.Value))
            .ToArray();
        var outlineUsageRows = groupIds.Length == 0
            ? []
            : await db.OutlineUsage.AsNoTracking()
                .Where(x => groupIds.Contains(x.GroupId))
                .Select(x => new { x.GroupId, x.KeyId, x.Bytes })
                .ToArrayAsync(cancellationToken);
        var outlineByGroup = outlineUsageRows
            .Where(x => keyIds.Contains((x.GroupId, x.KeyId)))
            .GroupBy(x => x.GroupId)
            .ToDictionary(x => x.Key, x => x.Aggregate(0L, (sum, row) => sum + row.Bytes));

        await transaction.CommitAsync(cancellationToken);

        var rows = new List<TrafficUserGroupUsage>(memberships.Length + lifetimeRange.Count);
        var coveredGroups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var membership in memberships)
        {
            if (!groups.TryGetValue(membership.GroupId, out var group))
                continue;
            coveredGroups.Add(group.Name);
            var periodCounters = period.GetValueOrDefault(group.Name);
            long lifetimeBytes = lifetimeRange.GetValueOrDefault(group.Name).TotalBytes;
            long outlineBytes = outlineByGroup.GetValueOrDefault(membership.GroupId);
            long limit = membership.DataLimitInBytes > 0
                ? membership.DataLimitInBytes
                : userPerGroupLimit > 0
                    ? userPerGroupLimit
                    : group.PerUserDataLimitInBytes;
            long used = lifetimeBytes + outlineBytes;
            rows.Add(new TrafficUserGroupUsage(
                group.Name,
                periodCounters,
                outlineBytes,
                limit,
                used,
                limit > used ? limit - used : 0L));
        }

        // Preserve historical SSMv1 usage from groups the user is no longer a member of.
        foreach (string formerGroup in lifetimeRange.Keys.Concat(period.Keys)
            .Where(name => !coveredGroups.Contains(name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal))
        {
            var periodCounters = period.GetValueOrDefault(formerGroup);
            long lifetimeBytes = lifetimeRange.GetValueOrDefault(formerGroup).TotalBytes;
            rows.Add(new TrafficUserGroupUsage(
                formerGroup,
                periodCounters,
                0L,
                0L,
                lifetimeBytes,
                0L));
        }

        return rows;
    }

    /// <summary>Gets a user's lifetime SSMv1 bytes plus Outline's current counter.</summary>
    public async Task<long> GetLifetimeUserBytesAsync(int userId, string userName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await GetLifetimeUserBytesAsync(db, userId, userName, cancellationToken);
    }

    internal static async Task<long> GetLifetimeUserBytesAsync(
        StorageContext db,
        int userId,
        string userName,
        CancellationToken cancellationToken = default)
    {
        long ssmBytes = await db.SsmUserTrafficSamples.AsNoTracking()
            .Where(x => x.UserId == userId)
            .SumAsync(x => (long?)(x.DownlinkBytes + x.UplinkBytes), cancellationToken) ?? 0L;
        var groups = await db.Memberships.AsNoTracking()
            .Where(x => x.UserId == userId)
            .Select(x => x.GroupId)
            .ToArrayAsync(cancellationToken);
        if (groups.Length == 0)
            return ssmBytes;
        var keyIds = await db.OutlineKeys.AsNoTracking()
            .Where(x => groups.Contains(x.GroupId) && x.Name == userName)
            .Select(x => new { x.GroupId, x.Id })
            .ToArrayAsync(cancellationToken);
        var parsed = keyIds
            .Select(x => (x.GroupId, KeyId: ParseKeyId(x.Id)))
            .Where(x => x.KeyId is >= 0)
            .Select(x => (x.GroupId, KeyId: x.KeyId!.Value))
            .ToArray();
        long outlineBytes = (await db.OutlineUsage.AsNoTracking()
            .Where(x => groups.Contains(x.GroupId))
            .Select(x => new { x.GroupId, x.KeyId, x.Bytes })
            .ToArrayAsync(cancellationToken))
            .Where(x => parsed.Contains((x.GroupId, x.KeyId)))
            .Aggregate(0L, (sum, row) => sum + row.Bytes);
        return ssmBytes + outlineBytes;
    }

    /// <summary>Gets the Outline access keys' current cumulative bytes for one group.</summary>
    public async Task<long> GetOutlineGroupBytesAsync(string group, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        int? groupId = await GroupIds.ResolveAsync(db, group, cancellationToken);
        return groupId is null ? 0L : await GetOutlineGroupBytesAsync(groupId.Value, cancellationToken);
    }

    /// <summary>Gets the Outline access keys' current cumulative bytes for one group by numeric group ID.</summary>
    public async Task<long> GetOutlineGroupBytesAsync(int groupId, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.OutlineUsage.AsNoTracking()
            .Where(x => x.GroupId == groupId)
            .SumAsync(x => (long?)x.Bytes, cancellationToken) ?? 0L;
    }

    /// <summary>Deletes SSMv1 samples for a group in a range.</summary>
    public async Task<int> DeleteSsmGroupRangeAsync(
        string group,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        int? groupId = await GroupIds.ResolveAsync(db, group, cancellationToken);
        return groupId is null ? 0 : await DeleteSsmGroupRangeAsync(groupId.Value, range, cancellationToken);
    }

    /// <summary>Deletes SSMv1 samples for a group by numeric group ID in a range.</summary>
    public async Task<int> DeleteSsmGroupRangeAsync(
        int groupId,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        int removed = await DeleteSsmGroupRangeAsync(db, groupId, range, cancellationToken);
        if (removed == 0)
            return 0;
        await db.Revisions.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    internal static async Task<int> DeleteSsmGroupRangeAsync(
        StorageContext db,
        int groupId,
        TrafficRange range,
        CancellationToken cancellationToken = default)
    {
        var sampleQuery = ApplyRange(db.SsmTrafficSamples.Where(x => x.GroupId == groupId), range);
        int removed = await sampleQuery.CountAsync(cancellationToken);
        if (removed == 0)
            return 0;
        var sampleIds = sampleQuery.Select(x => x.Id);
        await db.SsmUserTrafficSamples
            .Where(x => sampleIds.Contains(x.SampleId))
            .ExecuteDeleteAsync(cancellationToken);
        await sampleQuery.ExecuteDeleteAsync(cancellationToken);
        return removed;
    }

    /// <summary>Deletes SSMv1 samples for a group older than a cutoff. The caller owns the transaction.</summary>
    public static async Task<int> DeleteSsmSamplesBeforeAsync(
        StorageContext db,
        int groupId,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken = default)
    {
        var sampleQuery = db.SsmTrafficSamples
            .Where(x => x.GroupId == groupId && x.CollectedAt < cutoff);
        int removed = await sampleQuery.CountAsync(cancellationToken);
        if (removed == 0)
            return 0;
        var sampleIds = sampleQuery.Select(x => x.Id);
        await db.SsmUserTrafficSamples
            .Where(x => sampleIds.Contains(x.SampleId))
            .ExecuteDeleteAsync(cancellationToken);
        await sampleQuery.ExecuteDeleteAsync(cancellationToken);
        return removed;
    }

    private static IQueryable<SsmTrafficSampleRecord> ApplyRange(IQueryable<SsmTrafficSampleRecord> query, TrafficRange range)
    {
        if (range.From is DateTimeOffset from)
            query = query.Where(x => x.CollectedAt >= from);
        if (range.ToExclusive is DateTimeOffset to)
            query = query.Where(x => x.CollectedAt < to);
        return query;
    }

    private static async Task<GroupSampleRow[]> SampleRows(StorageContext db, int? groupId, TrafficRange range, CancellationToken cancellationToken)
    {
        var query = ApplyRange(db.SsmTrafficSamples.AsNoTracking().Where(x => groupId == null || x.GroupId == groupId), range);
        return await (from sample in query
                      join g in db.Groups.AsNoTracking() on sample.GroupId equals g.Id
                      group sample by g.Name into grouped
                      select new GroupSampleRow(
                          grouped.Key,
                          grouped.Sum(x => x.DownlinkPackets),
                          grouped.Sum(x => x.DownlinkBytes),
                          grouped.Sum(x => x.UplinkPackets),
                          grouped.Sum(x => x.UplinkBytes),
                          grouped.Sum(x => x.TcpSessions),
                          grouped.Sum(x => x.UdpSessions)))
            .ToArrayAsync(cancellationToken);
    }

    private static async Task<UserSampleRow[]> UserSampleRows(StorageContext db, int? groupId, TrafficRange range, CancellationToken cancellationToken)
    {
        DateTimeOffset? fromInstant = range.From;
        DateTimeOffset? toInstant = range.ToExclusive;
        var query = from sample in db.SsmUserTrafficSamples.AsNoTracking()
                    join parent in db.SsmTrafficSamples.AsNoTracking() on sample.SampleId equals parent.Id
                    join g in db.Groups.AsNoTracking() on parent.GroupId equals g.Id
                    where groupId == null || parent.GroupId == groupId
                    where fromInstant == null || parent.CollectedAt >= fromInstant
                    where toInstant == null || parent.CollectedAt < toInstant
                    group sample by new { GroupName = g.Name, sample.UserId, sample.UserName } into grouped
                    select new UserSampleRow(
                        grouped.Key.GroupName,
                        grouped.Key.UserName,
                        grouped.Key.UserId,
                        grouped.Sum(x => x.DownlinkPackets),
                        grouped.Sum(x => x.DownlinkBytes),
                        grouped.Sum(x => x.UplinkPackets),
                        grouped.Sum(x => x.UplinkBytes),
                        grouped.Sum(x => x.TcpSessions),
                        grouped.Sum(x => x.UdpSessions));
        return await query.ToArrayAsync(cancellationToken);
    }

    private static Dictionary<string, TrafficCounters> SumByGroup(GroupSampleRow[] rows)
    {
        var result = new Dictionary<string, TrafficCounters>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var counters = new TrafficCounters(
                row.DownlinkPackets,
                row.DownlinkBytes,
                row.UplinkPackets,
                row.UplinkBytes,
                row.TcpSessions,
                row.UdpSessions);
            result[row.GroupName] = result.TryGetValue(row.GroupName, out var current)
                ? current.Add(counters)
                : counters;
        }
        return result;
    }

    private static Dictionary<(string Group, int UserId), TrafficCounters> SumByUserId(UserSampleRow[] rows)
    {
        var result = new Dictionary<(string, int), TrafficCounters>();
        foreach (var row in rows)
        {
            if (row.UserId is not int userId)
                continue;
            var key = (row.GroupName, userId);
            var counters = new TrafficCounters(
                row.DownlinkPackets,
                row.DownlinkBytes,
                row.UplinkPackets,
                row.UplinkBytes,
                row.TcpSessions,
                row.UdpSessions);
            result[key] = result.TryGetValue(key, out var current) ? current.Add(counters) : counters;
        }
        return result;
    }

    private static Dictionary<(string Group, string User), TrafficCounters> SumByUnlinkedName(UserSampleRow[] rows)
    {
        var result = new Dictionary<(string, string), TrafficCounters>();
        foreach (var row in rows)
        {
            if (row.UserId is not null || row.UserName is null)
                continue;
            var key = (row.GroupName, row.UserName);
            var counters = new TrafficCounters(
                row.DownlinkPackets,
                row.DownlinkBytes,
                row.UplinkPackets,
                row.UplinkBytes,
                row.TcpSessions,
                row.UdpSessions);
            result[key] = result.TryGetValue(key, out var current) ? current.Add(counters) : counters;
        }
        return result;
    }

    /// <summary>Parses an Outline access key ID. Outline IDs are unsigned decimal integers; anything else has no usage.</summary>
    internal static int? ParseKeyId(string id) => int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;

    private sealed record GroupSampleRow(
        string GroupName,
        long DownlinkPackets,
        long DownlinkBytes,
        long UplinkPackets,
        long UplinkBytes,
        long TcpSessions,
        long UdpSessions);
    private sealed record UserSampleRow(
        string GroupName,
        string? UserName,
        int? UserId,
        long DownlinkPackets,
        long DownlinkBytes,
        long UplinkPackets,
        long UplinkBytes,
        long TcpSessions,
        long UdpSessions);
    private sealed record OutlineKeyRow(string GroupName, string Id, string Name, long? DataLimit, long Bytes);
}
