using ShadowsocksUriGenerator.Storage;
using System.CommandLine;
using System.Globalization;

namespace ShadowsocksUriGenerator.CLI;

internal static class TagRuleCommands
{
    public static Command Create(Func<CancellationToken, Task<StorageDatabase>> openStore)
    {
        Task<int> RunAsync(Func<TagRuleDatabase, Task<int>> action, CancellationToken ct) =>
            ManagementTokenCommands.RunStoreAsync(openStore, store => action(new TagRuleDatabase(store.Options)), "Tag rule operation failed", ct);

        var tag = new Argument<string>("tag") { Description = "Tag to assign when this rule matches." };
        var id = new Argument<int>("id") { Description = "Rule ID." };
        var newTag = new Option<string>("--tag", "--new-tag") { Description = "Change the target tag." };
        var add = new Command("add", "Add a rule and update affected nodes immediately.") { tag };
        var edit = new Command("edit", "Replace or clear selected conditions of a rule.") { id, newTag };
        var options = new Dictionary<TagRuleKind, (Option<string[]> Set, Option<bool> Clear)>();
        foreach (var (kind, name) in new[]
        {
            (TagRuleKind.AnyUp, "any-up"), (TagRuleKind.AllUp, "all-up"),
            (TagRuleKind.AnyDown, "any-down"), (TagRuleKind.AllDown, "all-down"),
        })
        {
            var set = new Option<string[]>("--" + name)
            {
                Description = $"Probes for {kind}, by name or ID.",
                AllowMultipleArgumentsPerToken = true,
                Arity = ArgumentArity.OneOrMore,
            };
            var clear = new Option<bool>("--clear-" + name) { Description = $"Remove the {kind} condition." };
            add.Options.Add(set);
            edit.Options.Add(set);
            edit.Options.Add(clear);
            options.Add(kind, (set, clear));
        }

        Dictionary<TagRuleKind, string[]> Conditions(ParseResult result, bool editing)
        {
            var conditions = new Dictionary<TagRuleKind, string[]>();
            foreach (var (kind, option) in options)
            {
                bool clear = editing && result.GetValue(option.Clear);
                if (result.GetValue(option.Set) is { Length: > 0 } values)
                {
                    if (clear)
                        throw new ArgumentException($"Cannot set and clear {kind} together.");
                    conditions.Add(kind, values);
                }
                else if (clear)
                    conditions.Add(kind, []);
            }
            return conditions;
        }

        add.SetAction((result, ct) => RunAsync(async db =>
            Report("Added", await db.AddAsync(result.GetValue(tag)!, Conditions(result, false), ct)), ct));
        edit.SetAction((result, ct) => RunAsync(async db =>
        {
            var conditions = Conditions(result, true);
            string? target = result.GetValue(newTag);
            if (target is null && conditions.Count == 0)
                throw new ArgumentException("Specify a tag or a condition to change.");
            return Report("Updated", await db.EditAsync(result.GetValue(id), target, conditions, ct));
        }, ct));

        var list = new Command("list", "List rules with probe names and IDs.");
        list.Aliases.Add("ls");
        list.SetAction((_, ct) => RunAsync(async db =>
        {
            var rules = await db.ListAsync(ct);
            Console.WriteLine($"Tag rules: {rules.Length}");
            foreach (var rule in rules)
            {
                Console.WriteLine($"Rule {rule.Id}: {rule.Tag}");
                foreach (var kind in Enum.GetValues<TagRuleKind>())
                {
                    string probes = rule.Conditions.TryGetValue(kind, out var targets)
                        ? string.Join(", ", targets.Select(x => $"{x.Name} (ID {x.Id})")) : "-";
                    Console.WriteLine($"  {kind}: {probes}");
                }
            }
            return 0;
        }, ct));

        var ids = new Argument<int[]>("ids") { Arity = ArgumentArity.OneOrMore, Description = "Rule IDs to remove." };
        var removeTags = new Option<bool>("--remove-assigned-tags")
        {
            Description = "When the last rule for a tag is removed, clear the tag on nodes where the removed rules applied.",
        };
        var remove = new Command("remove", "Remove rules. By default, keep tags that become unmanaged.") { ids, removeTags };
        remove.Aliases.Add("rm");
        remove.SetAction((result, ct) => RunAsync(async db =>
            Report("Removed", await db.RemoveAsync(result.GetValue(ids)!, result.GetValue(removeTags), ct)), ct));

        var group = new Argument<string>("group");
        var node = new Argument<string>("node");
        var explain = new Command("explain", "Show why each rule applies or does not apply to a node. Read-only.") { group, node };
        explain.SetAction((result, ct) => ExplainAsync(result.GetValue(group)!, result.GetValue(node)!, ct));

        var command = new Command("tag-rule", "Manage automatic node tags based on probe status.") { add, edit, list, remove, explain };
        command.Aliases.Add("tr");
        return command;
    }

    private static int Report(string action, TagRuleChange change)
    {
        foreach (var (id, tag) in change.Rules)
            Console.WriteLine($"{action} rule {id}: {tag}");
        if (change.Conditions is not null)
            foreach (var (kind, probes) in change.Conditions.OrderBy(x => x.Key))
                Console.WriteLine($"  {kind}: {string.Join(", ", probes.Select(x => $"{x.Name} (#{x.Id})"))}");
        foreach (string tag in change.RetainedTags)
            Console.WriteLine($"No rules remain for '{tag}'. Existing assignments are retained as manual tags.");
        Console.WriteLine($"Nodes changed: {change.ChangedNodes}");
        return 0;
    }

    private static async Task<int> ExplainAsync(string group, string node, CancellationToken ct)
    {
        TagRuleExplanation? view;
        try
        {
            view = await TagRuleDatabase.ExplainFileAsync(ApplicationDatabase.DefaultFileName, group, node, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Cannot explain tag rules: {ex.Message}");
            return 1;
        }
        if (view is null)
        {
            Console.Error.WriteLine($"Node '{node}' in group '{group}' does not exist.");
            return 1;
        }

        Console.WriteLine($"Current tags for {group}/{node}: {string.Join(", ", view.Tags)}");
        foreach (var probe in view.Probes)
        {
            string reason = probe.UnprobeableReason is null ? "" : $" ({probe.UnprobeableReason})";
            Console.WriteLine($"Probe {probe.Id} {probe.Name}: {probe.Status}{reason}, {probe.Observation}");
            string observed = probe.LastObservedAt?.UtcDateTime.ToString("u", CultureInfo.InvariantCulture) ?? "never";
            Console.WriteLine($"  LastObservedAt: {observed}, effective ConsecutiveFailures / DownConsecutiveFailures: {probe.ConsecutiveFailures} / {probe.DownConsecutiveFailures}");
            Console.WriteLine($"  TCP: {Format(probe.TcpOutcome, probe.TcpLatencyMs)}, UDP: {Format(probe.UdpOutcome, probe.UdpLatencyMs)}");
            if (probe.Observation == "current" &&
                (probe.TcpOutcome is ProbeOutcome.LocalError or ProbeOutcome.Unsupported || probe.UdpOutcome is ProbeOutcome.LocalError or ProbeOutcome.Unsupported))
                Console.WriteLine("  The latest report is neutral. Its timestamp does not indicate recovery.");
        }
        foreach (var rule in view.Rules)
        {
            string blockers = rule.BlockingProbes.Count == 0 ? "" : $" (unprobeable: {string.Join(", ", rule.BlockingProbes)})";
            Console.WriteLine($"Rule {rule.RuleId} ({rule.Tag}): {rule.Result}{blockers}");
        }
        foreach (var (tag, assign) in view.Assignments)
        {
            string action = assign switch { true => "Would assign", false => "Would remove", null => "Kept unchanged (not applicable)" };
            Console.WriteLine($"{tag}: {action}");
        }
        return 0;
    }

    private static string Format(ProbeOutcome? outcome, int? latency) =>
        latency is null ? outcome?.ToString() ?? "none" : $"{outcome} ({latency} ms)";
}
