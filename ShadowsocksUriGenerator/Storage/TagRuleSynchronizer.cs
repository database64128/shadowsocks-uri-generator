using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Text.Json.Nodes;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Loads the inputs once per batch. All writes use the caller's SQLite transaction.</summary>
internal static class TagRuleSynchronizer
{
    internal static async Task<HashSet<string>> ManagedTagsAsync(StorageContext db, CancellationToken ct) =>
        (await db.TagRules.Select(x => x.Tag).Distinct().ToArrayAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static Task<TagRuleRecord[]> LoadRulesAsync(IQueryable<TagRuleRecord> query, CancellationToken ct) =>
        query.AsNoTracking().Include(x => x.Conditions).OrderBy(x => x.Id).ToArrayAsync(ct);

    // Replace the caller's normal revision increment, folding the empty-rules check into the same command.
    // A process-local cache could miss a rule installed by a separate CLI process.
    internal static async Task FinishWriteAsync(StorageContext db, IQueryable<NodeRecord> nodes, CancellationToken ct, int? probeId = null)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "UPDATE Revisions SET Revision = Revision + 1 WHERE Id = 1 RETURNING EXISTS (SELECT 1 FROM TagRules)";
        if (await command.ExecuteScalarAsync(ct) is not 1L)
            return;

        IQueryable<TagRuleRecord> query = db.TagRules;
        if (probeId is int id)
        {
            // Include the other alternatives for each affected tag, even those not referencing this probe.
            var tags = from condition in db.TagRuleConditions
                       join rule in db.TagRules on condition.RuleId equals rule.Id
                       where condition.ProbeId == id
                       select rule.Tag;
            query = query.Where(x => tags.Contains(x.Tag));
        }
        var rules = await LoadRulesAsync(query, ct);
        await ApplyAsync(db, nodes, rules, ct, revisionAlreadyBumped: true);
    }

    internal static Task FinishGroupWriteAsync(StorageContext db, int groupId, CancellationToken ct) =>
        FinishWriteAsync(db, db.Nodes.Where(x => x.GroupId == groupId), ct);

    internal static Task FinishNodeWriteAsync(StorageContext db, int nodeId, CancellationToken ct) =>
        FinishWriteAsync(db, db.Nodes.Where(x => x.Id == nodeId), ct);

    internal static async Task<int> ApplyAsync(StorageContext db, IQueryable<NodeRecord> query, TagRuleRecord[] rules, CancellationToken ct,
        HashSet<string>? retired = null, bool revisionAlreadyBumped = false)
    {
        if (rules.Length == 0)
            return 0;
        var nodes = await query.AsNoTracking().Include(x => x.Values.Where(v => !v.IsIdentityPsk).OrderBy(v => v.Position)).ToArrayAsync(ct);
        if (nodes.Length == 0)
            return 0;
        var batch = await LoadAsync(db, nodes, rules, ct);
        var deletes = new JsonArray();
        var writes = new JsonArray();
        var changed = new HashSet<int>();
        var duplicates = new List<NodeValueRecord>();
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var actions = batch.Evaluate(node);
            if (!actions.Values.Any(x => x.HasValue))
                continue;
            int before = deletes.Count + writes.Count;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in node.Values)
            {
                if (!actions.TryGetValue(row.Value, out var assign))
                {
                    if (!seen.Add(row.Value))
                        duplicates.Add(row);
                    continue;
                }
                if (assign is null)
                    continue;
                if (!assign.Value || retired?.Contains(row.Value) == true || !seen.Add(row.Value))
                    deletes.Add(new JsonArray(node.Id, row.Position));
                else if (batch.CanonicalTags[row.Value] != row.Value)
                    writes.Add(new JsonArray(node.Id, row.Position, batch.CanonicalTags[row.Value]));
            }
            int position = node.Values.Count == 0 ? 0 : node.Values[^1].Position + 1;
            foreach (var (tag, assign) in actions)
                if (assign == true && retired?.Contains(tag) != true && !seen.Contains(tag))
                    writes.Add(new JsonArray(node.Id, position++, tag));
            if (before != deletes.Count + writes.Count)
                changed.Add(node.Id);
        }

        // Keep the first spelling and position of duplicate manual tags. A scoped update can omit
        // other managed tags, so check their names once before touching any duplicate outside the scope.
        if (duplicates.Count != 0)
        {
            var managed = await ManagedTagsAsync(db, ct);
            foreach (var row in duplicates)
            {
                if (managed.Contains(row.Value) || retired?.Contains(row.Value) == true)
                    continue;
                deletes.Add(new JsonArray(row.NodeId, row.Position));
                changed.Add(row.NodeId);
            }
        }

        // Only changed positions are written. Use a bounded number of commands even for a 10,000-target PUT.
        if (deletes.Count != 0)
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM NodeValues WHERE IsIdentityPsk = 0 AND (NodeId, Position) IN
                    (SELECT value ->> 0, value ->> 1 FROM json_each({deletes.ToJsonString()}))
                """, ct);
        if (writes.Count != 0)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO NodeValues (NodeId, IsIdentityPsk, Position, Value)
                SELECT value ->> 0, 0, value ->> 1, value ->> 2 FROM json_each({writes.ToJsonString()}) WHERE true
                ON CONFLICT (NodeId, IsIdentityPsk, Position) DO UPDATE SET Value = excluded.Value
                """, ct);
        if (changed.Count != 0 && !revisionAlreadyBumped)
            await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision + 1), ct);
        return changed.Count;
    }

    internal static async Task<TagRuleExplanation> ExplainAsync(StorageContext db, NodeRecord node, TagRuleRecord[] rules, CancellationToken ct)
    {
        var batch = await LoadAsync(db, [node], rules, ct);
        var probes = new List<TagProbeExplanation>();
        var decisions = new List<TagRuleDecision>();
        var assignments = batch.Evaluate(node, probes, decisions);
        return new([.. node.Values.Select(x => x.Value)], probes, decisions, assignments);
    }

    private static async Task<Batch> LoadAsync(StorageContext db, NodeRecord[] nodes, TagRuleRecord[] rules, CancellationToken ct)
    {
        int[] probeIds = [.. rules.SelectMany(x => x.Conditions).Select(x => x.ProbeId).Distinct()];
        int[] nodeIds = [.. nodes.Select(x => x.Id)];
        var probes = await db.Probes.AsNoTracking().Where(x => probeIds.Contains(x.Id)).OrderBy(x => x.Id).ToArrayAsync(ct);
        var credentials = await ProbeTargets.LoadCredentialsAsync(db, [.. probes.Select(x => x.OwnerUserId).Distinct()], ct,
            [.. nodes.Select(x => x.GroupId).Distinct()]);
        var states = await db.ProbeNodeStates.AsNoTracking()
            .Where(x => probeIds.Contains(x.ProbeId) && EF.Parameter(nodeIds).Contains(x.NodeId))
            .ToDictionaryAsync(x => (x.ProbeId, x.NodeId), ct);
        return new Batch(probes, credentials, states, rules);
    }

    private sealed record Condition(TagRuleKind Kind, int[] ProbeIds);
    private sealed record Rule(int Id, string Tag, Condition[] Conditions);

    private sealed class Batch(ProbeRecord[] probes, Dictionary<(int, int), ProbeCredential> credentials,
        Dictionary<(int, int), ProbeNodeStateRecord> states, TagRuleRecord[] rules)
    {
        private readonly Rule[] _rules = [.. rules.Select(r => new Rule(r.Id, r.Tag,
            [.. r.Conditions.GroupBy(c => c.Kind).Select(g => new Condition(g.Key, [.. g.Select(c => c.ProbeId)]))]))];

        public Dictionary<string, string> CanonicalTags { get; } = rules.Select(x => x.Tag).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, bool?> Evaluate(NodeRecord node, List<TagProbeExplanation>? diagnostics = null, List<TagRuleDecision>? decisions = null)
        {
            var statuses = new Dictionary<int, ProbeNodeStatus>(probes.Length);
            foreach (var probe in probes)
            {
                string? hash = credentials.GetValueOrDefault((probe.OwnerUserId, node.GroupId))?.Hash;
                var stored = states.GetValueOrDefault((probe.Id, node.Id));
                var (status, current) = ProbeTargets.Evaluate(probe, node, hash, stored);
                statuses.Add(probe.Id, status);
                if (diagnostics is not null)
                {
                    string observation = current is not null ? "current" :
                        stored is null ? "no observation" :
                        stored.EndpointVersion != node.EndpointVersion ? "stale endpoint" :
                        stored.CredentialHash != hash ? "stale credential" : "not applicable";
                    if (current is null && status == ProbeNodeStatus.Up)
                        observation += " (default Up)";
                    diagnostics.Add(new(new ProbeConnectivity(probe.Id, probe.Name, status, stored?.ConsecutiveFailures ?? 0,
                        stored?.LastObservedAt, stored?.LastSuccessAt, stored?.LastTcpOutcome, stored?.LastTcpLatencyMs,
                        stored?.LastUdpOutcome, stored?.LastUdpLatencyMs), probe.DownConsecutiveFailures,
                        ProbeTargets.EndpointExclusion(node) ?? (hash is null ? "probe owner has no group credential" : null), observation));
                }
            }

            var assignments = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in _rules)
            {
                var blockers = decisions is null ? null : new HashSet<int>();
                var result = EvaluateRule(rule, statuses, blockers);
                if (decisions is not null)
                    decisions.Add(new(rule.Id, rule.Tag, result, [.. probes.Where(p => blockers!.Contains(p.Id)).Select(p => p.Name)]));
                assignments.TryAdd(rule.Tag, null);
                if (result == TagRuleResult.Matched)
                    assignments[rule.Tag] = true;
                else if (result == TagRuleResult.NotMatched)
                    assignments[rule.Tag] ??= false;
            }
            return assignments;
        }

        private static TagRuleResult EvaluateRule(Rule rule, Dictionary<int, ProbeNodeStatus> statuses, HashSet<int>? blockers)
        {
            bool applicable = rule.Conditions.Length != 0;
            bool matched = true;
            foreach (var condition in rule.Conditions)
            {
                bool all = condition.Kind is TagRuleKind.AllUp or TagRuleKind.AllDown;
                var required = condition.Kind is TagRuleKind.AnyUp or TagRuleKind.AllUp ? ProbeNodeStatus.Up : ProbeNodeStatus.Down;
                int needed = all ? condition.ProbeIds.Length : 1;
                int measurable = 0, matches = 0;
                foreach (int id in condition.ProbeIds)
                {
                    if (statuses[id] != ProbeNodeStatus.Unprobeable)
                        measurable++;
                    if (statuses[id] == required)
                        matches++;
                }
                if (measurable < needed)
                {
                    applicable = false;
                    blockers?.UnionWith(condition.ProbeIds.Where(id => statuses[id] == ProbeNodeStatus.Unprobeable));
                }
                matched &= matches >= needed;
            }
            return !applicable ? TagRuleResult.NotApplicable : matched ? TagRuleResult.Matched : TagRuleResult.NotMatched;
        }
    }
}
