using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class TagRuleCliTests
{
    [Test]
    public async Task RuleLifecycleAndDiagnosticsUseTheSameNodeDecisions()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddGroupAsync();
            await fixture.AddNodeAsync(psks: ["secret-psk"]);
            var (_, hash) = await fixture.AddProbeAsync(threshold: 1);
            await fixture.AddProbeAsync("bob", "outside");
            async Task<string> RunAsync(int expected, params string[] args)
            {
                var (exit, output) = await ProbeCliTests.RunCliAsync(directory.FullName, args);
                await Assert.That(exit).IsEqualTo(expected).Because(output);
                return output;
            }

            await Assert.That(await RunAsync(0, "tag-rule", "add", "reachable", "--any-up", "probe", "outside"))
                .Contains("Added rule 1: reachable").And.Contains("Nodes changed: 1");
            await RunAsync(1, "tr", "add", "empty");
            await RunAsync(1, "tr", "add", "bad", "--any-up", "missing");
            await RunAsync(1, "tr", "add", "REACHABLE", "--any-up", "1");
            await RunAsync(1, "tr", "edit", "1", "--clear-any-up");
            await RunAsync(1, "tr", "edit", "1", "--any-up", "probe", "--clear-any-up");
            await RunAsync(0, "tr", "add", "private", "--all-up", "1", "id:2");
            await RunAsync(0, "tr", "add", "down", "--any-down", "1", "--all-down", "probe");
            var list = await RunAsync(0, "tr", "list");
            await Assert.That(list).Contains("Rule 1: reachable").And.Contains("AnyUp: probe (ID 1), outside (ID 2)")
                .And.Contains("AllUp: probe").And.Contains("AnyDown: probe").And.Contains("AllDown: probe");
            await RunAsync(0, "node", "clear-tags", "--all-groups", "--all-nodes");
            await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.Single()).IsEqualTo("reachable");
            long revision = await fixture.Store.GetRevisionAsync();
            var explained = await RunAsync(0, "tr", "explain", "alpha", "node");
            await Assert.That(explained).Contains("Current tags for alpha/node: reachable").And.Contains("Up, no observation (default Up)")
                .And.Contains("Unprobeable (probe owner has no group credential)").And.Contains("NotApplicable (unprobeable: outside)")
                .And.Contains("reachable: Would assign").And.Contains("private: Kept unchanged (not applicable)").And.Contains("down: Would remove")
                .And.Contains("NotMatched").And.Contains("LastObservedAt: never");
            await Assert.That(explained).DoesNotContain(hash).And.DoesNotContain("secret-psk");
            await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision);

            var rename = await RunAsync(0, "tr", "edit", "1", "--tag", "new", "--clear-any-up", "--all-up", "probe");
            await Assert.That(rename).Contains("Updated rule 1: new").And.Contains("'reachable'").And.Contains("retained as manual tags");
            await fixture.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
            await fixture.ProbeAsync(hash, ProbeOutcome.LocalError, ProbeOutcome.Success);
            explained = await RunAsync(0, "tag-rule", "explain", "alpha", "node");
            await Assert.That(explained).Contains("Down, current").And.Contains("1 / 1").And.Contains("TCP: LocalError")
                .And.Contains("UDP: Success (7 ms)").And.Contains("neutral").And.Contains("Rule 3 (down): Matched");
            var remove = await RunAsync(0, "tr", "remove", "2", "3", "--remove-assigned-tags");
            await Assert.That(remove).Contains("Removed rule 2: private").And.Contains("Removed rule 3: down").And.Contains("Nodes changed: 1");
            await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.Single()).IsEqualTo("reachable");
            await fixture.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Success);
            await Assert.That(await RunAsync(0, "tr", "remove", "1")).Contains("retained as manual tags");
            await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.SequenceEqual(["reachable", "new"])).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task AddAndEditReportTheResolvedProbeWhenNamesLookLikeIds()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddProbeAsync(name: "2");
            await fixture.AddProbeAsync(name: "second");
            var add = await ProbeCliTests.RunCliAsync(directory.FullName, ["tr", "add", "tag", "--any-up", "2"]);
            await Assert.That(add.ExitCode).IsEqualTo(0);
            await Assert.That(add.Output).Contains("2 (#1)").And.DoesNotContain("second (#2)");
            var edit = await ProbeCliTests.RunCliAsync(directory.FullName, ["tr", "edit", "1", "--any-up", "id:2"]);
            await Assert.That(edit.ExitCode).IsEqualTo(0);
            await Assert.That(edit.Output).Contains("second (#2)").And.DoesNotContain("2 (#1)");
            var unchanged = await ProbeCliTests.RunCliAsync(directory.FullName, ["tr", "edit", "1", "--any-up", "second"]);
            await Assert.That(unchanged.ExitCode).IsEqualTo(0);
            await Assert.That(unchanged.Output).Contains("second (#2)").And.Contains("Nodes changed: 0");
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task StaleNeutralObservationDoesNotExplainTheCurrentStatus()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddGroupAsync();
            await fixture.AddNodeAsync();
            var (_, hash) = await fixture.AddProbeAsync();
            var rules = new TagRuleDatabase(fixture.Store.Options);
            await rules.AddAsync("up", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyUp] = ["probe"] });
            await fixture.ProbeAsync(hash, ProbeOutcome.LocalError, ProbeOutcome.Success);
            await fixture.SetCredentialAsync("alice", password: "changed");
            var (exit, output) = await ProbeCliTests.RunCliAsync(directory.FullName, ["tr", "explain", "alpha", "node"]);
            await Assert.That(exit).IsEqualTo(0);
            await Assert.That(output).Contains("stale credential").And.Contains("TCP: LocalError").And.DoesNotContain("neutral");
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task ExplainNeverCreatesOrUpgradesADatabase()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "data.db");
            Task<(int ExitCode, string Output)> ExplainAsync() => ProbeCliTests.RunCliAsync(directory.FullName, ["tr", "explain", "alpha", "node"]);
            await Assert.That((await ExplainAsync()).ExitCode).IsEqualTo(1);
            await Assert.That(File.Exists(path)).IsFalse();

            await using var fixture = await ProbeFixture.CreateAsync(path);
            await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync(TestDatabase.DropRuleTablesSql + "UPDATE Revisions SET SchemaVersion=17"));
            var (exit, message) = await ExplainAsync();
            await Assert.That(exit).IsEqualTo(1);
            await Assert.That(message).Contains("v17");
            await Assert.That(await fixture.Store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(17);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }
}
