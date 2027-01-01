using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;
using System.Globalization;

namespace ShadowsocksUriGenerator.CLI;

internal static class ProbeCommands
{
    public static Command Create(Func<CancellationToken, Task<StorageDatabase>> openStore)
    {
        var name = new Argument<string>("name") { Description = "Name of the probe." };
        var threshold = new Option<int?>("--down-consecutive-failures")
        {
            Description = $"Consecutive failures after which a node is down (1-{ProbeRecord.MaxDownConsecutiveFailures}; default {ProbeRecord.DefaultDownConsecutiveFailures}).",
        };

        var owner = new Argument<string>("owner") { Description = "User whose credentials the probe tests nodes with." };
        var add = new Command("add", "Create a probe. Its token is shown once.") { owner, name, threshold };
        add.Aliases.Add("a");
        add.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            var (token, hash) = ManagementToken.Generate();
            var (status, _) = await new ProbeDatabase(store.Options).CreateAsync(result.GetValue(owner)!, result.GetValue(name)!,
                result.GetValue(threshold) ?? ProbeRecord.DefaultDownConsecutiveFailures, hash, ct);
            return Report(status, $"Added probe {result.GetValue(name)}.", token);
        }, ct));

        var newName = new Option<string?>("--new-name") { Description = "New name. Update the name in the probe's configuration as well." };
        var newOwner = new Option<string?>("--owner") { Description = "New owner. Changing the owner replaces the token, discards unfinished runs, and clears current states." };
        var edit = new Command("edit", "Rename a probe, change its failure threshold, or move it to another user.") { name, newName, threshold, newOwner };
        edit.Aliases.Add("e");
        edit.Validators.Add(result =>
        {
            if (result.GetValue(newName) is null && result.GetValue(threshold) is null && result.GetValue(newOwner) is null)
                result.AddError("Specify at least one of --new-name, --down-consecutive-failures, or --owner.");
        });
        edit.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            var (token, hash) = ManagementToken.Generate();
            var (status, transferred) = await new ProbeDatabase(store.Options).EditAsync(result.GetValue(name)!,
                result.GetValue(newName), result.GetValue(threshold), result.GetValue(newOwner), hash, ct);
            return Report(status, $"Updated probe {result.GetValue(newName) ?? result.GetValue(name)}.", transferred ? token : null);
        }, ct));

        var rotateToken = new Command("rotate-token", "Replace a probe's token. The new token is shown once.") { name };
        rotateToken.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            var (token, hash) = ManagementToken.Generate();
            var status = await new ProbeDatabase(store.Options).RotateTokenAsync(result.GetValue(name)!, hash, ct);
            return Report(status, $"Replaced the token of probe {result.GetValue(name)}.", token);
        }, ct));

        var ownerFilter = new Option<string?>("--owner") { Description = "Only list probes owned by this user." };
        var namesOnly = new Option<bool>("--names-only", "--short", "-s") { Description = "Display names only, without a table." };
        var onePerLine = new Option<bool>("--one-per-line", "-1") { Description = "Display one name per line." };
        var list = new Command("list", "List probes.") { ownerFilter, namesOnly, onePerLine };
        list.Aliases.Add("l");
        list.Aliases.Add("ls");
        list.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            var probes = await new ProbeDatabase(store.Options).ListAsync(cancellationToken: ct);
            if (result.GetValue(ownerFilter) is { } filter)
                probes = [.. probes.Where(x => x.Owner == filter)];
            Console.WriteLine($"Probes: {probes.Count}");
            if (result.GetValue(namesOnly))
                Console.Out.WriteNameList(probes.Select(x => x.Name), result.GetValue(onePerLine));
            else
                WriteTable(["ID", "Probe", "Owner", "Down After", "Created (UTC)", "Last Run (UTC)", "Completed (UTC)"], [.. probes.Select(x => new[]
                {
                    x.Id.ToString(CultureInfo.InvariantCulture), x.Name, x.Owner, x.DownConsecutiveFailures.ToString(CultureInfo.InvariantCulture),
                    Format(x.CreatedAt), Format(x.LastRunStartedAt), Format(x.LastRunCompletedAt),
                })]);
            return 0;
        }, ct));

        var names = new Argument<string[]>("names") { Description = "Names of the probes to remove.", Arity = ArgumentArity.OneOrMore };
        var remove = new Command("remove", "Remove probes and their history.") { names };
        remove.Aliases.Add("rm");
        remove.Aliases.Add("del");
        remove.Aliases.Add("delete");
        remove.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            int exitCode = 0;
            foreach (string probe in result.GetValue(names)!)
            {
                var (status, references) = await new ProbeDatabase(store.Options).DeleteWithReferencesAsync(probe, ct);
                if (status == ProbeMutationStatus.ReferencedByTagRule)
                {
                    ReportReferences(references);
                    exitCode = 1;
                }
                else
                    exitCode |= Report(status, $"Removed probe {probe}.");
            }
            return exitCode;
        }, ct));

        var groups = new Option<string[]>("--groups") { Description = "Target these specific groups. If unspecified, target all groups.", AllowMultipleArgumentsPerToken = true };
        var status = new Command("status", "Show how each probe currently sees each node.") { groups };
        status.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            var nodes = await new ProbeConnectivityDatabase(store.Options).GetAllAsync(result.GetValue(groups) ?? [], ct);
            if (nodes is null)
            {
                Console.Error.WriteLine("Error: One or more groups don't exist.");
                return 1;
            }
            Console.WriteLine($"Nodes: {nodes.Count}");
            WriteTable(["Group", "Node", "Probe", "Status", "Failures", "TCP", "UDP", "Last Observed (UTC)"], [.. nodes.SelectMany(node => node.Probes.Select(x => new[]
            {
                node.Group, node.Node, x.Probe, x.Status.ToString(), x.ConsecutiveFailures.ToString(CultureInfo.InvariantCulture),
                Format(x.TcpOutcome, x.TcpLatencyMs), Format(x.UdpOutcome, x.UdpLatencyMs), Format(x.LastObservedAt),
            }))]);
            return 0;
        }, ct));

        var olderThanDays = new Option<int>("--older-than-days") { Description = $"Delete completed runs older than this many days (1-{ProbeRunDatabase.MaxRetentionDays}).", Required = true };
        olderThanDays.Validators.Add(result =>
        {
            if (result.GetValueOrDefault<int>() is < 1 or > ProbeRunDatabase.MaxRetentionDays)
                result.AddError($"The number of days must be between 1 and {ProbeRunDatabase.MaxRetentionDays}.");
        });
        var prune = new Command("prune", "Delete old probe runs and unfinished runs older than 24 hours. Current states are kept.") { olderThanDays };
        prune.SetAction((result, ct) => RunAsync(openStore, async store =>
        {
            int deleted = await new ProbeRunDatabase(store.Options).DeleteExpiredAsync(result.GetValue(olderThanDays), ct);
            Console.WriteLine($"Deleted {deleted} probe runs.");
            return 0;
        }, ct));

        var command = new Command("probe", "Manage connectivity probes.") { add, edit, rotateToken, list, remove, status, prune };
        command.Aliases.Add("p");
        return command;
    }

    private static Task<int> RunAsync(Func<CancellationToken, Task<StorageDatabase>> openStore, Func<StorageDatabase, Task<int>> action, CancellationToken ct) =>
        ManagementTokenCommands.RunStoreAsync(openStore, action, "Probe operation failed", ct);

    internal static void ReportReferences(IEnumerable<TagRuleReference> references)
    {
        foreach (var reference in references)
            Console.Error.WriteLine($"Error: Probe {reference.Probe} (owner {reference.Owner}) is referenced by tag rule {reference.RuleId} ({reference.Tag}).");
    }

    private static int Report(ProbeMutationStatus status, string success, string? token = null)
    {
        if (status == ProbeMutationStatus.Success)
        {
            Console.WriteLine(success);
            if (token is not null)
            {
                Console.WriteLine($"Probe token: {token}");
                Console.WriteLine("Save this token securely; it cannot be recovered.");
            }
            return 0;
        }
        Console.Error.WriteLine(status switch
        {
            ProbeMutationStatus.InvalidName => "Error: Invalid probe name.",
            ProbeMutationStatus.InvalidThreshold => $"Error: The number of consecutive failures must be between 1 and {ProbeRecord.MaxDownConsecutiveFailures}.",
            ProbeMutationStatus.UserNotFound => "Error: The owner doesn't exist.",
            ProbeMutationStatus.ProbeNotFound => "Error: The probe doesn't exist.",
            ProbeMutationStatus.DuplicateName => "Error: A probe with that name already exists.",
            _ => $"Error: Probe operation failed: {status}.",
        });
        return 1;
    }

    private static void WriteTable(string[] headers, string[][] rows)
    {
        if (rows.Length == 0)
            return;
        int[] widths = [.. headers.Select((header, i) => ConsoleHelper.MeasureTableColumn(header, rows.Select(row => row[i])))];
        var alignments = new TableColumnAlignment[headers.Length];
        Array.Fill(alignments, TableColumnAlignment.Left);
        Console.Out.WriteTableBorder(widths);
        Console.Out.WriteTableRow(widths, headers, alignments);
        Console.Out.WriteTableBorder(widths);
        foreach (string[] row in rows)
            Console.Out.WriteTableRow(widths, row, alignments);
        Console.Out.WriteTableBorder(widths);
    }

    private static string Format(DateTimeOffset? time) => time?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "never";

    private static string Format(ProbeOutcome? outcome, int? latencyMs) => latencyMs is null ? outcome?.ToString() ?? "" : $"{latencyMs} ms";
}
