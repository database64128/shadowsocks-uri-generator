using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeRunDatabaseTests
{
    [Test]
    public async Task CredentialFingerprintIsStableAndUnambiguous()
    {
        // The value is stored, so changing the encoding would silently reset every node state.
        await Assert.That(ProbeTargets.HashCredential("aes-256-gcm", "pw"))
            .IsEqualTo("42ad677d65842c210beaeb625d745c8ed77786906e96bf1a2475caf3e72ac84a");
        string?[] values = [null, "", "a", "ab", "\0", "a\0", "1", "-"];
        var hashes = values.SelectMany(method => values.Select(password => ProbeTargets.HashCredential(method, password))).ToArray();
        await Assert.That(hashes.Distinct().Count()).IsEqualTo(values.Length * values.Length);
    }

    [Test]
    public async Task TargetsAreLimitedToNodesTheOwnerCanUse()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        var plain = await fixture.AddNodeAsync("plain", psks: ["psk1", "psk2"]);
        await fixture.AddNodeAsync("plugin", plugin: "v2ray-plugin");
        await fixture.AddNodeAsync("inactive");
        await fixture.Nodes.SetActiveAsync("alpha", ["inactive"], allNodes: false, active: false);
        // Owning a group and its nodes does not replace a credential.
        await fixture.Groups.AddAsync(["owned"], "alice", isPublic: false, null, null);
        await fixture.AddNodeAsync("owned", group: "owned", owner: "alice");
        await fixture.Groups.AddMembersAsync("owned", ["alice"], allUsers: false);
        await fixture.SetCredentialAsync("bob", password: "bob-pw", group: "owned");
        var (_, hash) = await fixture.AddProbeAsync();

        var target = (await fixture.StartRunAsync(hash)).Targets!.Single();

        await Assert.That((target.NodeUuid, target.EndpointVersion, target.Host, target.Port, target.Method, target.Password))
            .IsEqualTo((plain, 0L, "192.0.2.1", 8388, "aes-256-gcm", "pw"));
        await Assert.That(target.CredentialHash).IsEqualTo(ProbeTargets.HashCredential("aes-256-gcm", "pw"));
        await Assert.That(target.IdentityPsks.SequenceEqual(["psk1", "psk2"])).IsTrue();
    }

    [Test]
    [Arguments(true, true, "domain,v4,v6")]
    [Arguments(true, false, "v4")]
    [Arguments(false, true, "v6")]
    public async Task TargetsMatchTheReportedAddressFamilies(bool ipv4, bool ipv6, string expected)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        var names = new Dictionary<Guid, string>
        {
            [await fixture.AddNodeAsync("v4", "192.0.2.1")] = "v4",
            [await fixture.AddNodeAsync("v6", "2001:db8::1")] = "v6",
            [await fixture.AddNodeAsync("domain", "example.com")] = "domain",
        };
        var (_, hash) = await fixture.AddProbeAsync();
        var run = await fixture.Runs.StartAsync(hash, "probe", ipv4, ipv6);
        await Assert.That(string.Join(',', run.Targets!.Select(x => names[x.NodeUuid]).Order(StringComparer.Ordinal))).IsEqualTo(expected);
        await Assert.That(await fixture.ReportAsync(hash, run, ProbeOutcome.Success, ProbeOutcome.Success)).IsEqualTo(0);
    }

    [Test]
    public async Task StartChecksTheTokenNameAndInterval()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (id, hash) = await fixture.AddProbeAsync();
        var (_, otherHash) = await fixture.AddProbeAsync(name: "other");
        Task<ProbeRunStart> StartAsync(string tokenHash, string name) => fixture.Runs.StartAsync(tokenHash, name, ipv4: true, ipv6: false);

        await Assert.That((await StartAsync(new string('0', 64), "probe")).Status).IsEqualTo(ProbeRunStatus.InvalidToken);
        await Assert.That((await StartAsync(hash, "other")).Status).IsEqualTo(ProbeRunStatus.NameMismatch);
        await Assert.That((await StartAsync(hash, "probe")).Status).IsEqualTo(ProbeRunStatus.Success);
        await Assert.That((await StartAsync(otherHash, "other")).Status).IsEqualTo(ProbeRunStatus.Success);
        fixture.Clock.Now += TimeSpan.FromSeconds(59);
        var limited = await StartAsync(hash, "probe");
        await Assert.That((limited.Status, limited.RetryAfter)).IsEqualTo((ProbeRunStatus.RateLimited, TimeSpan.FromSeconds(1)));
        await Assert.That(limited.Targets).IsNull();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        await Assert.That((await StartAsync(hash, "probe")).Status).IsEqualTo(ProbeRunStatus.Success);
        fixture.Clock.Now -= TimeSpan.FromHours(1);
        await Assert.That((await StartAsync(hash, "probe")).Status).IsEqualTo(ProbeRunStatus.Success);
        await Assert.That((await StartAsync(hash, "probe")).Status).IsEqualTo(ProbeRunStatus.RateLimited);
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeRuns.CountAsync(x => x.ProbeId == id))).IsEqualTo(3);
    }

    [Test]
    public async Task CompletingIsIdempotentAndRejectsForeignAndSupersededRuns()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (id, hash) = await fixture.AddProbeAsync();
        var (_, otherHash) = await fixture.AddProbeAsync(name: "other");
        var first = await fixture.StartRunAsync(hash);
        Task<(ProbeRunStatus, int)> CompleteAsync(string tokenHash, Guid runId) => fixture.Runs.CompleteAsync(
            tokenHash, runId, [ProbeFixture.Report(first.Targets!.Single(), ProbeOutcome.Timeout, ProbeOutcome.Timeout)]);

        await Assert.That(await CompleteAsync(new string('0', 64), first.RunId)).IsEqualTo((ProbeRunStatus.InvalidToken, 0));
        await Assert.That(await CompleteAsync(hash, Guid.CreateVersion7())).IsEqualTo((ProbeRunStatus.RunNotFound, 0));
        await Assert.That(await CompleteAsync(otherHash, first.RunId)).IsEqualTo((ProbeRunStatus.RunNotFound, 0));
        // Renaming the probe must not invalidate a run in progress.
        await fixture.Probes.UpdateAsync(ProbeFixture.AliceId, id, "renamed", null);
        await Assert.That(await CompleteAsync(hash, first.RunId)).IsEqualTo((ProbeRunStatus.Success, 0));
        await Assert.That(await CompleteAsync(hash, first.RunId)).IsEqualTo((ProbeRunStatus.Success, 0));
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeNodeStates.Select(x => x.ConsecutiveFailures).SingleAsync())).IsEqualTo(1);

        var second = await fixture.StartRunAsync(hash, "renamed");
        var third = await fixture.StartRunAsync(hash, "renamed");
        await Assert.That(await CompleteAsync(hash, second.RunId)).IsEqualTo((ProbeRunStatus.Superseded, 0));
        await Assert.That(await CompleteAsync(hash, first.RunId)).IsEqualTo((ProbeRunStatus.Success, 0));
        await Assert.That(await CompleteAsync(hash, third.RunId)).IsEqualTo((ProbeRunStatus.Success, 0));
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeNodeStates.Select(x => x.ConsecutiveFailures).SingleAsync())).IsEqualTo(2);
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeResults.CountAsync())).IsEqualTo(2);
    }

    [Test]
    public async Task RunUuidIsNotReusedWithTheRowId()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (_, hash) = await fixture.AddProbeAsync();
        var deleted = await fixture.StartRunAsync(hash);
        long deletedId = await fixture.Store.ReadAsync(db => db.ProbeRuns.Select(x => x.Id).SingleAsync());
        await fixture.Store.ExecuteAsync(db => db.ProbeRuns.ExecuteDeleteAsync());
        await fixture.StartRunAsync(hash);
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeRuns.Select(x => x.Id).SingleAsync())).IsEqualTo(deletedId);
        await Assert.That((await fixture.Runs.CompleteAsync(hash, deleted.RunId, [])).Status).IsEqualTo(ProbeRunStatus.RunNotFound);
    }

    [Test]
    public async Task CompletionTimeNeverPrecedesTheStart()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (_, hash) = await fixture.AddProbeAsync();
        var run = await fixture.StartRunAsync(hash);
        fixture.Clock.Now -= TimeSpan.FromMinutes(5);
        await Assert.That((await fixture.Runs.CompleteAsync(hash, run.RunId, [])).Status).IsEqualTo(ProbeRunStatus.Success);
        var stored = await fixture.Store.ReadAsync(db => db.ProbeRuns.SingleAsync());
        await Assert.That(stored.CompletedAt).IsEqualTo(stored.StartedAt);
    }

    [Test]
    public async Task ConcurrentRequestsStartOneRunAndCountItsResultsOnce()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddGroupAsync();
            await fixture.AddNodeAsync();
            var (_, hash) = await fixture.AddProbeAsync();
            var starts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fixture.Runs.StartAsync(hash, "probe", true, true))));
            var run = starts.Single(x => x.Status == ProbeRunStatus.Success);
            await Assert.That(starts.Count(x => x.Status == ProbeRunStatus.RateLimited)).IsEqualTo(3);

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fixture.ReportAsync(hash, run, ProbeOutcome.Timeout, ProbeOutcome.Success))));

            await Assert.That((await fixture.GetConnectivityAsync()).ConsecutiveFailures).IsEqualTo(1);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task OnlyDualSuccessRecoversAndNeutralOutcomesTakePrecedence()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (id, hash) = await fixture.AddProbeAsync(threshold: 2);
        async Task ExpectAsync(ProbeOutcome tcp, ProbeOutcome udp, int failures, ProbeNodeStatus status)
        {
            await fixture.ProbeAsync(hash, tcp, udp);
            var actual = await fixture.GetConnectivityAsync();
            await Assert.That((actual.ConsecutiveFailures, actual.Status, actual.LastObservedAt)).IsEqualTo((failures, status, fixture.Clock.Now));
            await Assert.That((actual.TcpOutcome, actual.UdpOutcome)).IsEqualTo((tcp, udp));
            await Assert.That((actual.TcpLatencyMs, actual.UdpLatencyMs))
                .IsEqualTo((tcp == ProbeOutcome.Success ? 0 : null, udp == ProbeOutcome.Success ? 7 : null));
        }

        await ExpectAsync(ProbeOutcome.LocalError, ProbeOutcome.LocalError, 0, ProbeNodeStatus.Up);
        await Assert.That((await fixture.GetConnectivityAsync()).LastSuccessAt).IsNull();
        await ExpectAsync(ProbeOutcome.Success, ProbeOutcome.Timeout, 1, ProbeNodeStatus.Up);
        await ExpectAsync(ProbeOutcome.ConnectFailed, ProbeOutcome.Success, 2, ProbeNodeStatus.Down);
        await ExpectAsync(ProbeOutcome.Timeout, ProbeOutcome.LocalError, 2, ProbeNodeStatus.Down);
        await ExpectAsync(ProbeOutcome.Unsupported, ProbeOutcome.Success, 2, ProbeNodeStatus.Down);
        await ExpectAsync(ProbeOutcome.InvalidResponse, ProbeOutcome.InvalidResponse, 3, ProbeNodeStatus.Down);

        // The status follows the current threshold in both directions, and a silent probe keeps its last observation.
        await fixture.Probes.UpdateAsync(ProbeFixture.AliceId, id, null, 4);
        await Assert.That((await fixture.GetConnectivityAsync()).Status).IsEqualTo(ProbeNodeStatus.Up);
        await fixture.Probes.UpdateAsync(ProbeFixture.AliceId, id, null, 3);
        fixture.Clock.Now += TimeSpan.FromDays(365);
        await Assert.That((await fixture.GetConnectivityAsync()).Status).IsEqualTo(ProbeNodeStatus.Down);

        await ExpectAsync(ProbeOutcome.Success, ProbeOutcome.Success, 0, ProbeNodeStatus.Up);
        await Assert.That((await fixture.GetConnectivityAsync()).LastSuccessAt).IsEqualTo(fixture.Clock.Now);

        await fixture.Store.ExecuteAsync(db => db.ProbeNodeStates.ExecuteUpdateAsync(x => x.SetProperty(y => y.ConsecutiveFailures, int.MaxValue)));
        await ExpectAsync(ProbeOutcome.Timeout, ProbeOutcome.Timeout, int.MaxValue, ProbeNodeStatus.Down);
    }

    [Test]
    [Arguments("host")]
    [Arguments("reactivate")]
    [Arguments("password")]
    [Arguments("method")]
    [Arguments("rejoin")]
    public async Task ChangedConfigurationDiscardsPendingResultsAndResetsTheState(string change)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (_, hash) = await fixture.AddProbeAsync(threshold: 1);
        await fixture.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Success);
        await fixture.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        await Assert.That((await fixture.GetConnectivityAsync()).Status).IsEqualTo(ProbeNodeStatus.Down);
        var pending = await fixture.StartRunAsync(hash);

        switch (change)
        {
            case "host":
                await fixture.Nodes.EditAsync("alpha", "node", "192.0.2.9", 0, null, null, null, null, false, null, false, false, [], [], [], false);
                break;
            case "reactivate":
                await fixture.Nodes.SetActiveAsync("alpha", [], allNodes: true, active: false);
                await fixture.Nodes.SetActiveAsync("alpha", [], allNodes: true, active: true);
                break;
            case "password":
                await fixture.SetCredentialAsync("alice", password: "new");
                break;
            case "method":
                await fixture.SetCredentialAsync("alice", method: "chacha20-ietf-poly1305");
                break;
            case "rejoin":
                await fixture.Groups.RemoveMembersAsync("alpha", ["alice"], allUsers: false);
                await fixture.SetCredentialAsync("alice", password: "rejoined");
                break;
        }

        await Assert.That(await fixture.ReportAsync(hash, pending, ProbeOutcome.Timeout, ProbeOutcome.Timeout)).IsEqualTo(1);
        var unknown = await fixture.GetConnectivityAsync();
        await Assert.That((unknown.Status, unknown.ConsecutiveFailures, unknown.LastObservedAt)).IsEqualTo((ProbeNodeStatus.Up, 0, null));
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeResults.CountAsync())).IsEqualTo(2);

        // Even a neutral result replaces the whole stale row.
        await fixture.ProbeAsync(hash, ProbeOutcome.LocalError, ProbeOutcome.Unsupported);
        var reset = await fixture.Store.ReadAsync(db => db.ProbeNodeStates.SingleAsync());
        var node = await fixture.Store.ReadAsync(db => db.Nodes.SingleAsync());
        var membership = await fixture.Store.FindMembershipAsync("alice", "alpha");
        await Assert.That((reset.EndpointVersion, reset.CredentialHash, reset.ConsecutiveFailures, reset.LastSuccessAt, reset.LastObservedAt)).IsEqualTo(
            (node.EndpointVersion, ProbeTargets.HashCredential(membership!.Method, membership.Password), 0, null, fixture.Clock.Now));
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeResults.CountAsync())).IsEqualTo(3);
    }

    [Test]
    [Arguments("leave")]
    [Arguments("revoke")]
    [Arguments("deactivate")]
    [Arguments("plugin")]
    [Arguments("delete")]
    public async Task LostEligibilityDiscardsPendingResults(string change)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (_, hash) = await fixture.AddProbeAsync(threshold: 1);
        await fixture.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        var pending = await fixture.StartRunAsync(hash);

        switch (change)
        {
            case "leave":
                await fixture.Groups.RemoveMembersAsync("alpha", ["alice"], allUsers: false);
                break;
            case "revoke":
                await fixture.Groups.RemoveCredentialsAsync("alpha", ["alice"], allUsers: false);
                break;
            case "deactivate":
                await fixture.Nodes.SetActiveAsync("alpha", ["node"], allNodes: false, active: false);
                break;
            case "plugin":
                await fixture.Nodes.EditAsync("alpha", "node", null, 0, "v2ray-plugin", null, null, null, false, null, false, false, [], [], [], false);
                break;
            case "delete":
                await fixture.Nodes.RemoveAsync("alpha", ["node"]);
                break;
        }

        await Assert.That(await fixture.ReportAsync(hash, pending, ProbeOutcome.Timeout, ProbeOutcome.Timeout)).IsEqualTo(1);
        await Assert.That((await fixture.StartRunAsync(hash)).Targets!).IsEmpty();
        if (change != "delete")
            await Assert.That((await fixture.GetConnectivityAsync()) is { Status: ProbeNodeStatus.Unprobeable, LastObservedAt: null, ConsecutiveFailures: 0 }).IsTrue();
    }

    [Test]
    public async Task RenamesAndTagsKeepPendingResultsAndState()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.AddNodeAsync();
        var (_, hash) = await fixture.AddProbeAsync();
        await fixture.ProbeAsync(hash, ProbeOutcome.Timeout, ProbeOutcome.Timeout);
        var pending = await fixture.StartRunAsync(hash);

        await fixture.Nodes.RenameAsync("alpha", "node", "renamed-node");
        await fixture.Nodes.EditTagsAsync(["alpha"], false, ["renamed-node"], false, false, ["tag"], []);
        await fixture.Groups.RenameAsync("alpha", "renamed-group");
        await new AdminDatabase(fixture.Store.Options).RenameUserAsync("alice", "renamed-user");

        await Assert.That(await fixture.ReportAsync(hash, pending, ProbeOutcome.Timeout, ProbeOutcome.Timeout)).IsEqualTo(0);
        await Assert.That((await fixture.GetConnectivityAsync()).ConsecutiveFailures).IsEqualTo(2);
    }
}
