using Microsoft.EntityFrameworkCore.Diagnostics;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeConnectivityDatabaseTests
{
    [Test]
    public async Task PrivateGroupsAreVisibleOnlyToMembersAndOwners()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await new AdminDatabase(fixture.Store.Options).AddUsersAsync(["group-owner", "node-owner", "outsider"]);
        int groupId = await fixture.AddGroupAsync(owner: "group-owner");
        var node = await fixture.AddNodeAsync("node");
        var owned = await fixture.AddNodeAsync("owned", owner: "node-owner");
        int publicId = await fixture.AddGroupAsync("open", isPublic: true);
        var open = await fixture.AddNodeAsync("open", group: "open");
        await fixture.AddProbeAsync();

        await ExpectAsync("alice", node, owned, open);
        await ExpectAsync("group-owner", node, owned, open);
        await ExpectAsync("node-owner", owned, open);
        await ExpectAsync("outsider", open);

        async Task ExpectAsync(string userName, params Guid[] visible)
        {
            int userId = (await fixture.Store.FindUserAsync(userName))!.Id;
            var all = await fixture.Connectivity.GetVisibleAsync(userId);
            await Assert.That(all!.Select(x => x.NodeId).SequenceEqual(visible)).IsTrue();
            var inGroup = await fixture.Connectivity.GetVisibleAsync(userId, groupId);
            await Assert.That(inGroup is null).IsEqualTo(visible.Length == 1);
            if (inGroup is not null)
                await Assert.That(inGroup.Select(x => x.NodeId).SequenceEqual(visible[..^1])).IsTrue();
            await Assert.That((await fixture.Connectivity.GetVisibleAsync(userId, publicId))!.Single().NodeId).IsEqualTo(open);
            await Assert.That(await fixture.Connectivity.GetVisibleAsync(userId, 999)).IsNull();
            foreach (var id in new[] { node, owned, open, Guid.CreateVersion7() })
            {
                var history = await fixture.Connectivity.GetHistoryAsync(userId, id, TrafficRange.All, null, null, 1);
                await Assert.That(history is not null).IsEqualTo(visible.Contains(id));
            }
        }
    }

    [Test]
    public async Task StatesDependOnTheProbeOwnersCredentialOnly()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.SetCredentialAsync("bob", password: "bob-pw");
        await fixture.AddNodeAsync();
        var (_, aliceHash) = await fixture.AddProbeAsync("alice", "a", threshold: 1);
        var (_, bobHash) = await fixture.AddProbeAsync("bob", "b", threshold: 1);
        foreach (var (hash, name) in new[] { (aliceHash, "a"), (bobHash, "b") })
            await fixture.ReportAsync(hash, await fixture.StartRunAsync(hash, name), ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await ExpectAsync(ProbeNodeStatus.Down, ProbeNodeStatus.Down);

        await fixture.SetCredentialAsync("bob", password: "changed");
        await ExpectAsync(ProbeNodeStatus.Down, ProbeNodeStatus.Up);
        await fixture.Groups.RemoveCredentialsAsync("alpha", ["bob"], allUsers: false);
        await ExpectAsync(ProbeNodeStatus.Down, ProbeNodeStatus.Unprobeable);
        await fixture.Groups.RemoveMembersAsync("alpha", ["bob"], allUsers: false);
        await Assert.That(await fixture.Connectivity.GetVisibleAsync(ProbeFixture.BobId)).IsEmpty();

        async Task ExpectAsync(ProbeNodeStatus alice, ProbeNodeStatus bob)
        {
            foreach (int caller in new[] { ProbeFixture.AliceId, ProbeFixture.BobId })
            {
                var probes = (await fixture.Connectivity.GetVisibleAsync(caller))!.Single().Probes;
                await Assert.That(probes.Select(x => (x.Probe, x.Status, x.LastObservedAt is null)).SequenceEqual(
                    [("a", alice, alice != ProbeNodeStatus.Down), ("b", bob, bob != ProbeNodeStatus.Down)])).IsTrue();
            }
        }
    }

    [Test]
    public async Task MissingObservationsAreDistinctFromUnprobeableNodes()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync("a-new");
        await fixture.AddNodeAsync("b-plugin", plugin: "v2ray-plugin");
        await fixture.AddNodeAsync("c-inactive");
        await fixture.Nodes.SetActiveAsync("alpha", ["c-inactive"], allNodes: false, active: false);
        await fixture.Groups.AddAsync(["beta"], null, isPublic: false, null, null);
        await fixture.AddNodeAsync("d-no-credential", group: "beta");
        await fixture.AddProbeAsync();

        var all = await fixture.Connectivity.GetAllAsync([]);

        await Assert.That(all!.Select(x => x.Probes.Single().Status).SequenceEqual(
            [ProbeNodeStatus.Up, ProbeNodeStatus.Unprobeable, ProbeNodeStatus.Unprobeable, ProbeNodeStatus.Unprobeable])).IsTrue();
        await Assert.That(all!.All(x => x.Probes.Single() is { LastObservedAt: null, TcpOutcome: null, UdpOutcome: null })).IsTrue();
        await Assert.That((await fixture.Connectivity.GetAllAsync(["beta", "beta"]))!.Single().Node).IsEqualTo("d-no-credential");
        await Assert.That(await fixture.Connectivity.GetAllAsync(["alpha", "missing"])).IsNull();
    }

    [Test]
    public async Task HistoryNeverSwitchesToAnotherNodeThatReusesTheRowId()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.Store.ReadAsync(db => db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL"));
            await fixture.AddGroupAsync("private");
            await fixture.AddGroupAsync("public", isPublic: true);
            var node = await fixture.AddNodeAsync("visible", group: "public");
            int nodeId = (await fixture.Store.FindNodeAsync("public", "visible"))!.Id;
            var (_, hash) = await fixture.AddProbeAsync();
            await fixture.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Success);
            // Between the visibility check and the query for results, replace the node by one that Bob cannot see.
            var replace = new BeforeCommand("\"ProbeResults\"", async () =>
            {
                await fixture.Nodes.RemoveAsync("public", ["visible"]);
                await fixture.AddNodeAsync("hidden", group: "private");
                await Assert.That((await fixture.Store.FindNodeAsync("private", "hidden"))!.Id).IsEqualTo(nodeId);
                await fixture.ProbeAsync(hash, ProbeOutcome.ConnectFailed, ProbeOutcome.ConnectFailed);
            });
            var connectivity = new ProbeConnectivityDatabase(new DbContextOptionsBuilder<StorageContext>(fixture.Store.Options).AddInterceptors(replace).Options);

            var history = await connectivity.GetHistoryAsync(ProbeFixture.BobId, node, TrafficRange.All, null, null, 10);

            await Assert.That(replace.Ran).IsTrue();
            await Assert.That(history!.Results.Single().TcpOutcome).IsEqualTo(ProbeOutcome.Success);
            await Assert.That(await connectivity.GetHistoryAsync(ProbeFixture.BobId, node, TrafficRange.All, null, null, 10)).IsNull();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    private sealed class BeforeCommand(string text, Func<Task> action) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                Ran = true;
                await action();
            }
            return result;
        }
    }

    [Test]
    public async Task HistoryIsPagedByDescendingRunIdAndSurvivesConfigurationChanges()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        var node = await fixture.AddNodeAsync();
        var (id, hash) = await fixture.AddProbeAsync();
        var (_, otherHash) = await fixture.AddProbeAsync(name: "other");
        var start = fixture.Clock.Now;
        for (int i = 0; i < 4; i++)
            await fixture.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Timeout);
        await fixture.ReportAsync(otherHash, await fixture.StartRunAsync(otherHash, "other"), ProbeOutcome.Success, ProbeOutcome.Success);
        await fixture.SetCredentialAsync("alice", password: "changed");
        Task<NodeConnectivityHistory?> GetAsync(TrafficRange range, int? probeId, long? before, int limit) =>
            fixture.Connectivity.GetHistoryAsync(ProbeFixture.AliceId, node, range, probeId, before, limit);

        var first = await GetAsync(TrafficRange.All, null, null, 2);
        await Assert.That(first!.Results.Select(x => (x.Probe, x.StartedAt)).SequenceEqual([("other", start.AddMinutes(5)), ("probe", start.AddMinutes(4))])).IsTrue();
        await Assert.That((first.Results[1].TcpOutcome, first.Results[1].TcpLatencyMs, first.Results[1].UdpOutcome, first.Results[1].UdpLatencyMs))
            .IsEqualTo((ProbeOutcome.Success, 0, ProbeOutcome.Timeout, null));
        var second = await GetAsync(TrafficRange.All, null, first.NextBeforeRunId, 3);
        await Assert.That(second!.Results.Select(x => x.StartedAt).SequenceEqual([start.AddMinutes(3), start.AddMinutes(2), start.AddMinutes(1)])).IsTrue();
        await Assert.That(second.NextBeforeRunId).IsNull();

        await Assert.That((await GetAsync(TrafficRange.All, id, null, 10))!.Results.Count).IsEqualTo(4);
        var range = await GetAsync(new TrafficRange(start.AddMinutes(2), start.AddMinutes(4)), null, null, 10);
        await Assert.That(range!.Results.Select(x => x.StartedAt).SequenceEqual([start.AddMinutes(3), start.AddMinutes(2)])).IsTrue();
    }
}
