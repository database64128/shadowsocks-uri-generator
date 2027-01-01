using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Identifies the rule preventing an administrator from removing a probe or its owner.</summary>
public sealed record TagRuleReference(string Owner, string Probe, int RuleId, string Tag)
{
    internal static Task<TagRuleReference[]> FindAsync(StorageContext db, IQueryable<ProbeRecord> probes, CancellationToken ct) =>
        (from probe in probes
         join owner in db.Users on probe.OwnerUserId equals owner.Id
         join condition in db.TagRuleConditions on probe.Id equals condition.ProbeId
         join rule in db.TagRules on condition.RuleId equals rule.Id
         select new { Owner = owner.Name, Probe = probe.Name, RuleId = rule.Id, rule.Tag })
        .Distinct().OrderBy(x => x.Probe).ThenBy(x => x.RuleId)
        .Select(x => new TagRuleReference(x.Owner, x.Probe, x.RuleId, x.Tag)).ToArrayAsync(ct);
}

/// <summary>An administrator's view of a rule, including each probe's stable ID and current name.</summary>
public sealed record TagRuleInfo(int Id, string Tag, IReadOnlyDictionary<TagRuleKind, (int Id, string Name)[]> Conditions);

/// <summary>The rules changed, the number of distinct nodes whose tags changed and any tags left unmanaged.</summary>
public sealed record TagRuleChange(IReadOnlyList<(int Id, string Tag)> Rules, int ChangedNodes, IReadOnlyList<string> RetainedTags)
{
    /// <summary>The resolved conditions after adding or editing a rule, including any unchanged conditions.</summary>
    public IReadOnlyDictionary<TagRuleKind, (int Id, string Name)[]>? Conditions { get; init; }
}

/// <summary>The result after checking probeability and then evaluating a rule.</summary>
public enum TagRuleResult
{
    /// <summary>No decision can be made for this node.</summary>
    NotApplicable,
    /// <summary>The rule applies but at least one condition is false.</summary>
    NotMatched,
    /// <summary>The rule applies and every condition is true.</summary>
    Matched,
}

/// <summary>The last reported result, its validity, and the current status used in rule evaluation.</summary>
public sealed record TagProbeExplanation(
    int Id, string Name, ProbeNodeStatus Status, string? UnprobeableReason, string Observation,
    int ConsecutiveFailures, int DownConsecutiveFailures, DateTimeOffset? LastObservedAt,
    ProbeOutcome? TcpOutcome, int? TcpLatencyMs, ProbeOutcome? UdpOutcome, int? UdpLatencyMs);

/// <summary>A rule's decision and the probes preventing it from applying, if any.</summary>
public sealed record TagRuleDecision(int RuleId, string Tag, TagRuleResult Result, IReadOnlyList<string> BlockingProbes);

/// <summary>Current tags, probe diagnostics, rule results and the desired presence of each tag (null leaves it unchanged).</summary>
public sealed record TagRuleExplanation(
    IReadOnlyList<string> Tags, IReadOnlyList<TagProbeExplanation> Probes, IReadOnlyList<TagRuleDecision> Rules, IReadOnlyDictionary<string, bool?> Assignments);

/// <summary>Local administration of automatic tags. Rule changes and the resulting node changes commit together.</summary>
public sealed class TagRuleDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Lists the rules in ID order.</summary>
    public Task<TagRuleInfo[]> ListAsync(CancellationToken cancellationToken = default) =>
        ProbeConnectivityDatabase.ReadSnapshotAsync(options, async db =>
        {
            var rules = await TagRuleSynchronizer.LoadRulesAsync(db.TagRules, cancellationToken);
            var names = await db.Probes.Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            return rules.Select(rule => new TagRuleInfo(rule.Id, rule.Tag, DescribeConditions(rule, names))).ToArray();
        }, cancellationToken);

    private static Dictionary<TagRuleKind, (int Id, string Name)[]> DescribeConditions(TagRuleRecord rule, Dictionary<int, string> names) =>
        rule.Conditions.GroupBy(x => x.Kind)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.ProbeId).Select(x => (x.ProbeId, names[x.ProbeId])).ToArray());

    /// <summary>Opens an existing file read-only for diagnostics, without creating, migrating or changing journal mode.</summary>
    public static Task<TagRuleExplanation?> ExplainFileAsync(string path, string group, string node, CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        var readOnly = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection.ToString()).Options;
        return new TagRuleDatabase(readOnly).ExplainAsync(group, node, cancellationToken);
    }

    /// <summary>Explains decisions in one read snapshot without synchronizing the node.</summary>
    public Task<TagRuleExplanation?> ExplainAsync(string group, string node, CancellationToken cancellationToken = default) =>
        ProbeConnectivityDatabase.ReadSnapshotAsync(options, async db =>
        {
            int version = await db.Revisions.Select(x => x.SchemaVersion).SingleAsync(cancellationToken);
            if (version != StorageDatabase.CurrentSchemaVersion)
                throw new InvalidDataException($"Expected SQLite v{StorageDatabase.CurrentSchemaVersion}, found v{version}. The database was left unchanged.");
            var row = await db.Nodes.AsNoTracking().Include(x => x.Values.Where(v => !v.IsIdentityPsk).OrderBy(v => v.Position))
                .SingleOrDefaultAsync(x => x.Name == node && db.Groups.Any(g => g.Id == x.GroupId && g.Name == group), cancellationToken);
            if (row is null)
                return null;
            var rules = await TagRuleSynchronizer.LoadRulesAsync(db.TagRules, cancellationToken);
            return await TagRuleSynchronizer.ExplainAsync(db, row, rules, cancellationToken);
        }, cancellationToken);

    /// <summary>Adds a rule. Each nonempty condition identifies probes by name or numeric ID.</summary>
    public Task<TagRuleChange> AddAsync(string tag, IReadOnlyDictionary<TagRuleKind, string[]> conditions, CancellationToken cancellationToken = default) =>
        ChangeAsync(null, tag, conditions, cancellationToken);

    /// <summary>Replaces specified conditions. Empty arrays clear a condition and omitted kinds are preserved.</summary>
    public Task<TagRuleChange> EditAsync(int id, string? tag, IReadOnlyDictionary<TagRuleKind, string[]> conditions, CancellationToken cancellationToken = default) =>
        ChangeAsync(id, tag, conditions, cancellationToken);

    private async Task<TagRuleChange> ChangeAsync(int? id, string? tag, IReadOnlyDictionary<TagRuleKind, string[]> conditions, CancellationToken ct)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var rule = id is null ? new TagRuleRecord() : await db.TagRules.Include(x => x.Conditions).SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new ArgumentException($"Tag rule {id} does not exist.");
        string oldTag = rule.Tag;
        tag ??= oldTag;
        if (string.IsNullOrWhiteSpace(tag) || tag.Length > 512 || tag.Any(char.IsControl))
            throw new ArgumentException("A tag must contain 1 to 512 characters, with no control characters.");
        // SQLite NOCASE only folds ASCII. Enforce a single spelling under the same comparer as subscription filters.
        var tags = await TagRuleSynchronizer.ManagedTagsAsync(db, ct);
        if (tags.TryGetValue(tag, out string? existing) && tag != existing)
            throw new ArgumentException($"Tag '{tag}' differs only in case from a managed tag.");

        var names = await db.Probes.Select(x => new { x.Id, x.Name }).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var ids = names.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        int Resolve(string value)
        {
            bool explicitId = value.StartsWith("id:", StringComparison.Ordinal);
            if (!explicitId && ids.TryGetValue(value, out int probeId))
                return probeId;
            var digits = explicitId ? value.AsSpan(3) : value.AsSpan();
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out probeId))
                throw new ArgumentException($"Probe '{value}' does not exist.");
            return names.ContainsKey(probeId) ? probeId : throw new ArgumentException($"Probe ID {probeId} does not exist.");
        }

        foreach (var (kind, values) in conditions)
        {
            if (!Enum.IsDefined(kind) || (id is null && values.Length == 0))
                throw new ArgumentException("Specify one or more probes per condition.");
            var wanted = values.Select(Resolve).ToHashSet();
            rule.Conditions.RemoveAll(c => c.Kind == kind && !wanted.Contains(c.ProbeId));
            wanted.ExceptWith(rule.Conditions.Where(c => c.Kind == kind).Select(c => c.ProbeId));
            foreach (int probeId in wanted)
                rule.Conditions.Add(new TagRuleConditionRecord { Kind = kind, ProbeId = probeId });
        }
        if (rule.Conditions.Count == 0)
            throw new ArgumentException("A tag rule needs at least one nonempty condition.");
        rule.Tag = tag;
        if (id is null)
            db.TagRules.Add(rule);
        var resolved = DescribeConditions(rule, names);
        if (await db.SaveChangesAsync(ct) == 0)
            return new([(rule.Id, tag)], 0, []) { Conditions = resolved };

        var affected = await TagRuleSynchronizer.LoadRulesAsync(db.TagRules.Where(x => x.Tag == tag || x.Tag == oldTag), ct);
        bool retained = id is not null && oldTag != tag && !affected.Any(x => x.Tag == oldTag);
        int changed = await TagRuleSynchronizer.ApplyAsync(db, db.Nodes, affected, ct);
        await transaction.CommitAsync(ct);
        return new([(rule.Id, tag)], changed, retained ? [oldTag] : []) { Conditions = resolved };
    }

    /// <summary>Removes rules together. Optionally clears retired tags only where the deleted rules applied.</summary>
    public async Task<TagRuleChange> RemoveAsync(int[] ids, bool removeAssignedTags = false, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var selected = db.TagRules.Where(x => ids.Contains(x.Id));
        var removed = await TagRuleSynchronizer.LoadRulesAsync(selected, cancellationToken);
        int[] missing = [.. ids.Except(removed.Select(x => x.Id))];
        if (removed.Length == 0 || missing.Length != 0)
            throw new ArgumentException($"Specify existing tag rule IDs. Missing: {string.Join(", ", missing)}.");
        await selected.ExecuteDeleteAsync(cancellationToken);
        string[] tags = [.. removed.Select(x => x.Tag).Distinct(StringComparer.OrdinalIgnoreCase)];
        var remaining = await TagRuleSynchronizer.LoadRulesAsync(db.TagRules.Where(x => tags.Contains(x.Tag)), cancellationToken);
        var retired = tags.Except(remaining.Select(x => x.Tag), StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A surviving rule owns the tag exclusively. Only use deleted rules for the applicability of a retired tag.
        if (removeAssignedTags)
            remaining = [.. remaining, .. removed.Where(x => retired.Contains(x.Tag))];
        int changed = await TagRuleSynchronizer.ApplyAsync(db, db.Nodes, remaining, cancellationToken, retired);
        await transaction.CommitAsync(cancellationToken);
        return new([.. removed.Select(x => (x.Id, x.Tag))], changed, removeAssignedTags ? [] : [.. retired]);
    }
}
