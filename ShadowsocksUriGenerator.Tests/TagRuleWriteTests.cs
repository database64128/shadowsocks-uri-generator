using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;
using static ShadowsocksUriGenerator.Storage.TagRuleKind;

namespace ShadowsocksUriGenerator.Tests;

public sealed class TagRuleWriteTests
{
    private static Task<TagRuleChange> AddAsync(ProbeFixture fixture, string tag, TagRuleKind kind, params string[] names) =>
        new TagRuleDatabase(fixture.Store.Options).AddAsync(tag, new Dictionary<TagRuleKind, string[]> { [kind] = names });

    private static async Task CheckAsync(ProbeFixture fixture, params string[] tags) =>
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "node"))!.Tags.SequenceEqual(tags)).IsTrue();

    [Test]
    public async Task ReachableBlockedAndDownTrackTheReportingProbeAndItsAlternatives()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        foreach (string name in new[] { "Telecom", "Unicom", "LAX", "SFO" })
            await f.AddProbeAsync(name: name, threshold: 1);
        var rules = new TagRuleDatabase(f.Store.Options);
        await AddAsync(f, "reachable", AnyUp, "Telecom");
        await AddAsync(f, "reachable", AnyUp, "Unicom");
        await rules.AddAsync("blocked", new Dictionary<TagRuleKind, string[]> { [AnyUp] = ["LAX", "SFO"], [AllDown] = ["Telecom", "Unicom"] });
        await AddAsync(f, "down", AllDown, "Telecom", "Unicom", "LAX", "SFO");
        async Task ReportAsync(string name, bool success = false)
        {
            string hash = await f.Store.ReadAsync(db => db.Probes.Where(p => p.Name == name).Select(p => p.TokenHash).SingleAsync());
            var outcome = success ? ProbeOutcome.Success : ProbeOutcome.Timeout;
            var run = await f.StartRunAsync(hash, name);
            long revision = await f.Store.GetRevisionAsync();
            await f.ReportAsync(hash, run, outcome, outcome);
            await f.ReportAsync(hash, run, ProbeOutcome.Success, ProbeOutcome.Success);
            await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision + 1);
        }

        await CheckAsync(f, "reachable");
        await ReportAsync("Telecom");
        await CheckAsync(f, "reachable");
        await ReportAsync("Unicom");
        await CheckAsync(f, "blocked");
        await ReportAsync("LAX");
        await CheckAsync(f, "blocked");
        await ReportAsync("SFO");
        await CheckAsync(f, "down");
        f.Clock.Now += TimeSpan.FromDays(365);
        await f.Runs.DeleteExpiredAsync(1);
        await CheckAsync(f, "down");
        await ReportAsync("Telecom", success: true);
        await CheckAsync(f, "reachable");
    }

    [Test]
    public async Task PartialAnyUpCanBecomeFalseAndThresholdOrOwnerChangesTakeEffectImmediately()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        var (id, hash) = await f.AddProbeAsync(threshold: 1);
        await f.AddProbeAsync("bob", "private");
        await AddAsync(f, "reachable", AnyUp, "probe", "private");
        await CheckAsync(f, "reachable");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
        await f.Probes.UpdateAsync(f.Alice, id, null, 2);
        await CheckAsync(f, "reachable");
        await f.Probes.EditAsync("probe", null, 1, null, "");
        await CheckAsync(f);
        await new AdminDatabase(f.Store.Options).AddUsersAsync(["carol"]);
        await f.SetCredentialAsync("carol");
        await f.Probes.EditAsync("probe", null, null, "carol", ManagementToken.Generate().Hash);
        await CheckAsync(f, "reachable");
        await Assert.That(await f.Store.ReadAsync(db => db.ProbeNodeStates.CountAsync())).IsEqualTo(0);
    }

    [Test]
    public async Task OnlyAcceptedNodesAndAffectedTagsAreReconciled()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        await f.AddNodeAsync("stale");
        await f.AddNodeAsync("omitted");
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await f.AddProbeAsync(name: "other");
        await AddAsync(f, "reachable", AnyUp, "probe");
        await AddAsync(f, "another", AnyUp, "other");
        await f.Store.ExecuteAsync(db => db.NodeValues.ExecuteDeleteAsync());
        var run = await f.StartRunAsync(hash);
        var ok = ProbeFixture.Report(run.Targets![0], ProbeOutcome.Success, ProbeOutcome.Success);
        var stale = ProbeFixture.Report(run.Targets[1], ProbeOutcome.Success, ProbeOutcome.Success) with { EndpointVersion = 99 };
        await Assert.That(await f.Runs.CompleteAsync(hash, run.RunId, [ok, stale])).IsEqualTo((ProbeRunStatus.Success, 1));
        await CheckAsync(f, "reachable");
        await Assert.That(await f.Store.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(1);
    }

    [Test]
    public async Task FailureWhileWritingTagsRollsBackResultStateCompletionAndRevision()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await AddAsync(f, "up", AnyUp, "probe");
        var run = await f.StartRunAsync(hash);
        long revision = await f.Store.GetRevisionAsync();
        await f.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER FailTags BEFORE DELETE ON NodeValues BEGIN SELECT RAISE(ABORT, 'failed'); END;
            """));
        await Assert.That(() => f.ReportAsync(hash, run, ProbeOutcome.Timeout, ProbeOutcome.Timeout)).Throws<SqliteException>();
        await CheckAsync(f, "up");
        await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision);
        await Assert.That(await f.Store.ReadAsync(db => db.ProbeRuns.Select(x => x.CompletedAt).SingleAsync())).IsNull();
        await Assert.That(await f.Store.ReadAsync(async db => await db.ProbeResults.CountAsync() + await db.ProbeNodeStates.CountAsync())).IsEqualTo(0);
        await f.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER FailTags"));
        await f.ReportAsync(hash, run, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
    }

    [Test]
    public async Task BulkAndIndividualNodeWritesRestoreManagedTagsWithoutTouchingIdentityKeys()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await AddAsync(f, "visible", AnyUp, "probe");
        await f.AddNodeAsync(psks: ["visible"]);
        await f.AddNodeAsync("second");
        await CheckAsync(f, "visible");
        await f.Nodes.EditTagsAsync([], true, [], true, true, ["manual"], []);
        await CheckAsync(f, "manual", "visible");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f, "manual");
        await f.Nodes.EditAsync("alpha", "node", null, 0, null, null, null, null, false, null, false, false, ["VISIBLE"], [], [], false);
        await CheckAsync(f, "manual");
        await f.Nodes.SetActiveAsync("alpha", [], true, false);
        await f.Nodes.SetActiveAsync("alpha", ["node"], false, true);
        await CheckAsync(f, "manual", "visible");
        await Assert.That((await f.Nodes.GetAsync("alpha", "second"))!.Tags.Single()).IsEqualTo("manual");
        await f.Nodes.SetActiveAsync("alpha", [], true, true);
        await Assert.That((await f.Nodes.GetAsync("alpha", "second"))!.Tags.Contains("visible")).IsTrue();
        await Assert.That((await f.Nodes.GetAsync("alpha", "node"))!.IdentityPsks.Single()).IsEqualTo("visible");
        await Assert.That((await new TagRuleDatabase(f.Store.Options).ExplainAsync("alpha", "node"))!.Probes.Single().Observation).Contains("stale endpoint");
    }

    [Test]
    public async Task OwnerEditsAllowSixtyFourManualTagsInAdditionToManagedTags()
    {
        await using var f = await ProbeFixture.CreateAsync();
        int group = await f.AddGroupAsync(owner: "alice");
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await AddAsync(f, "up", AnyUp, "probe");
        var owned = new OwnedResourceDatabase(f.Store.Options);
        string[] manual = [.. Enumerable.Range(1, 64).Select(i => $"tag{i}")];
        var details = new OwnedNodeDetails("example.org", 80, null, null, null, null, false, manual, ["up"]);
        var (result, uuid) = await owned.CreateNodeAsync(1, group, "node", details);
        await Assert.That(result).IsEqualTo(OwnedResourceResult.Success);
        await CheckAsync(f, [.. manual, "up"]);
        await Assert.That(await owned.UpdateNodeAsync(1, "alpha", "node", new OwnedNodePatch(Port: 443))).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.UpdateNodeAsync(1, "alpha", "node", details with { Tags = [.. manual, "UP"] })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid!.Value, details with { Tags = [.. manual, "extra"] })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid.Value, details with { Tags = [] })).IsEqualTo(OwnedResourceResult.Success);
        await CheckAsync(f, "up");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
        await owned.PatchNodeAsync(1, uuid.Value, null, true);
        await CheckAsync(f, "up");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RepeatedManagedTagsCountAgainstTheOwnerLimit(bool withPlugin)
    {
        await using var f = await ProbeFixture.CreateAsync();
        int group = await f.AddGroupAsync(owner: "alice");
        await f.AddProbeAsync();
        await AddAsync(f, "reachable", AnyUp, "probe");
        await AddAsync(f, "down", AnyDown, "probe");
        var owned = new OwnedResourceDatabase(f.Store.Options);
        var details = new OwnedNodeDetails("example.org", 80, withPlugin ? "plugin" : null, null, null, null, false, [], []);
        var (_, uuid) = await owned.CreateNodeAsync(1, group, "node", details);
        long revision = await f.Store.GetRevisionAsync();

        // The count fits 64 plus both managed names, but only one name is present.
        string[] tags = [.. Enumerable.Range(1, 64).Select(i => $"tag{i}"), "Reachable", "REACHABLE"];
        var create = await owned.CreateNodeAsync(1, group, "extra", details with { Tags = tags });
        var update = await owned.UpdateNodeAsync(1, uuid!.Value, details with { Port = 443, Tags = [.. Enumerable.Repeat("reachable", 10_000)] });
        await Assert.That(create.Result).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(create.NodeId).IsNull();
        await Assert.That(update).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision);
        await Assert.That(await f.Store.ReadAsync(db => db.Nodes.Select(x => x.Port).SingleAsync())).IsEqualTo(80);
        await CheckAsync(f, withPlugin ? [] : ["reachable"]);

        // Removing one manual tag brings the counted total back to 64.
        await Assert.That(await owned.UpdateNodeAsync(1, uuid.Value, details with { Tags = tags[1..] })).IsEqualTo(OwnedResourceResult.Success);
        await CheckAsync(f, withPlugin ? tags[1..] : [.. tags[1..^2], "reachable"]);
    }

    [Test]
    public async Task UnchangedTagsAfterRuleRetirementAllowFullAndPartialOwnerEdits()
    {
        await using var f = await ProbeFixture.CreateAsync();
        int group = await f.AddGroupAsync(owner: "alice");
        await f.AddProbeAsync();
        await AddAsync(f, "up", AnyUp, "probe");
        var owned = new OwnedResourceDatabase(f.Store.Options);
        string[] manual = [.. Enumerable.Range(1, 64).Select(i => $"tag{i}")];
        var details = new OwnedNodeDetails("example.org", 80, null, null, null, null, false, manual, []);
        var (_, uuid) = await owned.CreateNodeAsync(1, group, "node", details);
        await new TagRuleDatabase(f.Store.Options).RemoveAsync([1]);
        string[] retained = [.. manual, "up"];
        await CheckAsync(f, retained);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid!.Value, details with { Port = 443, Tags = retained })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.UpdateNodeAsync(1, "alpha", "node", new OwnedNodePatch(Port: 8443))).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid.Value, details with { Tags = [.. manual, "UP"] })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(await f.Store.ReadAsync(db => db.Nodes.Select(x => x.Port).SingleAsync())).IsEqualTo(8443);
        await CheckAsync(f, retained);
    }

    [Test]
    public async Task MembershipChangesRecomputeOnlyAffectedGroups()
    {
        await using var f = await ProbeFixture.CreateAsync();
        int groupId = await f.AddGroupAsync(owner: "alice");
        await f.AddGroupAsync("other");
        await f.AddNodeAsync();
        await f.AddNodeAsync("unrelated", group: "other");
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await f.AddProbeAsync("bob", "second");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await AddAsync(f, "up", AnyUp, "probe", "second");
        await f.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("INSERT INTO NodeValues VALUES (2, 0, 0, 'untouched'), (2, 0, 1, 'up')"));
        var admin = new AdminDatabase(f.Store.Options);
        var owned = new OwnedResourceDatabase(f.Store.Options);
        const string method = "aes-256-gcm";
        await admin.SetCredentialAsync("bob", "alpha", method, "pw");
        await CheckAsync(f, "up");
        await admin.LeaveGroupsAsync("bob", ["alpha"], false);
        await CheckAsync(f);
        await f.SetCredentialAsync("bob");
        await CheckAsync(f, "up");
        await admin.RemoveCredentialsAsync("bob", ["alpha"], false);
        await CheckAsync(f);
        await owned.SetMemberCredentialAsync(1, groupId, "bob", method, "pw");
        await CheckAsync(f, "up");
        await f.Groups.RemoveMembersAsync("alpha", ["bob"], false);
        await CheckAsync(f);
        await owned.GenerateCredentialsAsync(1, groupId, method, ["bob"], false, true);
        await CheckAsync(f, "up");
        await owned.RemoveMemberCredentialAsync(1, groupId, "bob");
        await CheckAsync(f);
        await f.SetCredentialAsync("bob");
        await owned.RemoveMembersAsync(1, groupId, ["bob"]);
        await CheckAsync(f);
        await f.SetCredentialAsync("bob");
        await f.Groups.RemoveCredentialsAsync("alpha", ["bob"], false);
        await CheckAsync(f);
        await Assert.That((await f.Nodes.GetAsync("other", "unrelated"))!.Tags.SequenceEqual(["untouched", "up"])).IsTrue();
        await f.SetCredentialAsync("alice", password: "new");
        await CheckAsync(f, "up");
        var stale = (await new TagRuleDatabase(f.Store.Options).ExplainAsync("alpha", "node"))!.Probes[0];
        await Assert.That(stale.Observation).Contains("stale credential");
        await Assert.That(stale.ConsecutiveFailures).IsEqualTo(0);
        await Assert.That(stale.TcpOutcome).IsEqualTo(ProbeOutcome.Timeout);
        await Assert.That(stale.LastObservedAt).IsNotNull();
    }

    [Test]
    public async Task OutlineRefreshAndPartialRotationCommitTheirTagsWithTheCredentials()
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"), OutlineStub.Key("1", "alice"));
        await using var f = await ProbeFixture.CreateAsync();
        await f.Groups.AddAsync(["alpha"], null, false, null, null);
        await f.AddNodeAsync();
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await AddAsync(f, "up", AnyUp, "probe");
        var sync = new GroupSyncDatabase(f.Store.Options);
        await sync.AssociateOutlineServerAsync("alpha", outline.ApiKey, false, null, false);
        await CheckAsync(f, "up");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
        outline.OnRequest = (request, _) => request == "DELETE /access-keys/1" ? StubAction.Fail : StubAction.Respond;
        var rotation = await sync.RotatePasswordsAsync(false, ["alpha"], ["alice"]);
        await Assert.That(rotation.Failures.Keys).IsEquivalentTo(["alpha"]);
        await CheckAsync(f, "up");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
        outline.OnRequest = (_, _) => StubAction.Respond;
        outline.Keys.RemoveAll(x => x.Name == "alice");
        outline.Keys.Add(OutlineStub.Key("3", "alice"));
        await sync.SyncAsync(["alpha"], true);
        await CheckAsync(f, "up");
        await f.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await CheckAsync(f);
        outline.Keys.RemoveAll(x => x.Name == "alice");
        outline.Keys.Add(OutlineStub.Key("4", "alice"));
        await sync.SetOutlineServerAsync("alpha", null, null, null, null, null);
        await CheckAsync(f, "up");
        await sync.RemoveOutlineServerAsync("alpha", true);
        await CheckAsync(f, "up");
        await Assert.That((await f.GetConnectivityAsync()).Status).IsEqualTo(ProbeNodeStatus.Unprobeable);
    }

    [Test]
    public async Task UnchangedDecisionsDoNotWriteTagsOrIncrementRevisionAgain()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        var (_, hash) = await f.AddProbeAsync();
        await AddAsync(f, "up", AnyUp, "probe");
        await f.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER NoInsert BEFORE INSERT ON NodeValues BEGIN SELECT RAISE(ABORT, 'unexpected insert'); END;
            CREATE TRIGGER NoUpdate BEFORE UPDATE ON NodeValues BEGIN SELECT RAISE(ABORT, 'unexpected update'); END;
            CREATE TRIGGER NoDelete BEFORE DELETE ON NodeValues BEGIN SELECT RAISE(ABORT, 'unexpected delete'); END;
            """));
        long revision = await f.Store.GetRevisionAsync();
        var added = await AddAsync(f, "up", AllUp, "probe");
        await Assert.That(added.ChangedNodes).IsEqualTo(0);
        await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision);
        await f.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Success);
        await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision + 2); // Start and complete.
        await CheckAsync(f, "up");
    }

    [Test]
    public async Task DeletingNodesAndGroupsStillCascadesWithoutRemovingRules()
    {
        await using var f = await ProbeFixture.CreateAsync();
        await f.AddGroupAsync();
        await f.AddNodeAsync();
        await f.AddNodeAsync("other");
        var (_, hash) = await f.AddProbeAsync();
        await AddAsync(f, "up", AnyUp, "probe");
        await f.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Success);
        await f.Nodes.RemoveAsync("alpha", ["node"]);
        await Assert.That(await f.Store.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(1);
        await f.Groups.RemoveAsync(["alpha"]);
        await Assert.That(await f.Store.ReadAsync(async db => await db.NodeValues.CountAsync() + await db.ProbeNodeStates.CountAsync()
            + await db.ProbeResults.CountAsync())).IsEqualTo(0);
        await Assert.That(await f.Store.ReadAsync(db => db.TagRuleConditions.CountAsync())).IsEqualTo(1);
    }

    [Test]
    public async Task TenThousandReportsUseBoundedReadsAndBatchTheTagWrites()
    {
        await using var f = await ProbeFixture.CreateAsync();
        int group = await f.AddGroupAsync();
        var (_, hash) = await f.AddProbeAsync(threshold: 1);
        await AddAsync(f, "down", AnyDown, "probe");
        await AddAsync(f, "up", AnyUp, "probe");
        await f.Store.ExecuteAsync(db => db.Database.ExecuteSqlAsync($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {ProbeRunDatabase.MaxTargetsPerRun})
            INSERT INTO Nodes (GroupId, Name, Uuid, Host, Port, Deactivated, EndpointVersion)
            SELECT {group}, 'node-' || i, printf('%08X-0000-7000-8000-000000000000', i), '192.0.2.1', 443, 0, 0 FROM n;
            INSERT INTO NodeValues SELECT Id, 0, 0, 'up' FROM Nodes;
            """));
        var run = await f.StartRunAsync(hash);
        var commands = new CommandCounter();
        var runs = new ProbeRunDatabase(new DbContextOptionsBuilder<StorageContext>(f.Store.Options).AddInterceptors(commands).Options, f.Clock);
        var outcome = await runs.CompleteAsync(hash, run.RunId, [.. run.Targets!.Select(t => ProbeFixture.Report(t, ProbeOutcome.Timeout, ProbeOutcome.Timeout))]);
        await Assert.That(outcome).IsEqualTo((ProbeRunStatus.Success, 0));
        await Assert.That(commands.Reads).IsLessThanOrEqualTo(12);
        await Assert.That(commands.TagWrites).IsEqualTo(2);
        await Assert.That(await f.Store.ReadAsync(db => db.NodeValues.CountAsync(x => x.Value == "down"))).IsEqualTo(10_000);
        await Assert.That(await f.Store.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(10_000);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Reads { get; private set; }
        public int TagWrites { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.Ordinal))
                Reads++;
            else if (command.CommandText.Contains("NodeValues", StringComparison.Ordinal))
                TagWrites++;
            return new(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("NodeValues", StringComparison.Ordinal))
                TagWrites++;
            return new(result);
        }
    }
}
