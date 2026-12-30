using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeDatabaseTests
{
    private static string NewHash() => ManagementToken.Generate().Hash;

    [Test]
    public async Task CreateValidatesInputAndEnforcesUniqueNamesAndTheUserLimit()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var probes = fixture.Probes;
        long revision = await fixture.Store.GetRevisionAsync();

        await Assert.That((await probes.CreateAsync(new ManagementActor(ProbeFixture.AliceId, NewHash()), "a", 3, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.Unauthorized);
        await Assert.That((await probes.CreateAsync("nobody", "a", 3, NewHash())).Status).IsEqualTo(ProbeMutationStatus.UserNotFound);
        foreach (string? name in new[] { null, "", " ", "a/b", new string('a', 129) })
            await Assert.That((await probes.CreateAsync(fixture.Alice, name, 3, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.InvalidName);
        foreach (int threshold in new[] { 0, -1, 101 })
            await Assert.That((await probes.CreateAsync(fixture.Alice, "a", threshold, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.InvalidThreshold);
        await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision);

        await Assert.That((await probes.CreateAsync(fixture.Alice, "a", 1, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That((await probes.CreateAsync(fixture.Bob, "a", 3, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.DuplicateName);
        await Assert.That((await probes.CreateAsync(fixture.Alice, "b", 100, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That((await probes.CreateAsync(fixture.Alice, "c", 3, NewHash(), 2)).Status).IsEqualTo(ProbeMutationStatus.LimitReached);
        await Assert.That((await probes.CreateAsync("alice", "c", 3, NewHash())).Status).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision + 3);

        var list = (await probes.ListAsync(fixture.Alice))!;
        await Assert.That(list.Select(x => (x.Name, x.DownConsecutiveFailures, x.CreatedAt)).SequenceEqual(
            [("a", 1, fixture.Clock.Now), ("b", 100, fixture.Clock.Now), ("c", 3, fixture.Clock.Now)])).IsTrue();
        await Assert.That(await probes.ListAsync(fixture.Bob)).IsEmpty();
        await Assert.That((await probes.ListAsync()).Count).IsEqualTo(3);
    }

    [Test]
    public async Task UsersCanOnlyChangeTheirOwnProbes()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (id, hash) = await fixture.AddProbeAsync();
        await fixture.AddProbeAsync("bob", "other");
        var probes = fixture.Probes;

        await Assert.That(await probes.UpdateAsync(fixture.Bob, id, "stolen", null)).IsEqualTo(ProbeMutationStatus.Forbidden);
        await Assert.That(await probes.RotateTokenAsync(fixture.Bob, id, NewHash())).IsEqualTo(ProbeMutationStatus.Forbidden);
        await Assert.That(await probes.DeleteAsync(fixture.Bob, id)).IsEqualTo(ProbeMutationStatus.Forbidden);
        await Assert.That(await probes.UpdateAsync(fixture.Alice, 999, "x", null)).IsEqualTo(ProbeMutationStatus.ProbeNotFound);
        await Assert.That(await probes.RotateTokenAsync(fixture.Alice, 999, NewHash())).IsEqualTo(ProbeMutationStatus.ProbeNotFound);
        await Assert.That(await probes.DeleteAsync(fixture.Alice, 999)).IsEqualTo(ProbeMutationStatus.ProbeNotFound);
        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, "other", null)).IsEqualTo(ProbeMutationStatus.DuplicateName);
        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, "..", null)).IsEqualTo(ProbeMutationStatus.InvalidName);
        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, "valid", 101)).IsEqualTo(ProbeMutationStatus.InvalidThreshold);
        await Assert.That((await probes.ResolveTokenAsync(hash))!.Name).IsEqualTo("probe");

        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, "probe", 7)).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, "renamed", null)).IsEqualTo(ProbeMutationStatus.Success);
        var renamed = (await probes.ListAsync(fixture.Alice))!.Single();
        await Assert.That((renamed.Name, renamed.DownConsecutiveFailures)).IsEqualTo(("renamed", 7));
        // 3 is also the database default, which must not interfere with an explicit update.
        await Assert.That(await probes.UpdateAsync(fixture.Alice, id, null, 3)).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That((await probes.ListAsync(fixture.Alice))!.Single().DownConsecutiveFailures).IsEqualTo(3);
        await Assert.That(await probes.DeleteAsync(fixture.Alice, id)).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That(await probes.ResolveTokenAsync(hash)).IsNull();
    }

    [Test]
    public async Task ManagementRequiresTheTokenThatWasAuthenticated()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (bobProbe, bobHash) = await fixture.AddProbeAsync("bob");
        var admin = new AdminDatabase(fixture.Store.Options);
        await admin.RemoveUsersAsync(["bob"]);
        await admin.AddUsersAsync(["carol"]);
        // SQLite gives Bob's user and probe IDs to Carol, so his IDs alone would now grant access to her account.
        await Assert.That((await fixture.Store.FindUserAsync("carol"))!.Id).IsEqualTo(ProbeFixture.BobId);
        var (carolProbe, carolHash) = await fixture.AddProbeAsync("carol", "hers");
        await Assert.That(carolProbe).IsEqualTo(bobProbe);
        long revision = await fixture.Store.GetRevisionAsync();

        await Assert.That(await fixture.Probes.CreateAsync(fixture.Bob, "new", 3, NewHash(), 10)).IsEqualTo((ProbeMutationStatus.Unauthorized, null));
        await Assert.That(await fixture.Probes.UpdateAsync(fixture.Bob, carolProbe, "stolen", 1)).IsEqualTo(ProbeMutationStatus.Unauthorized);
        await Assert.That(await fixture.Probes.RotateTokenAsync(fixture.Bob, carolProbe, NewHash())).IsEqualTo(ProbeMutationStatus.Unauthorized);
        await Assert.That(await fixture.Probes.DeleteAsync(fixture.Bob, carolProbe)).IsEqualTo(ProbeMutationStatus.Unauthorized);
        await Assert.That(await fixture.Probes.ListAsync(fixture.Bob)).IsNull();
        // A valid token of another user does not authorize the ID either.
        await Assert.That(await fixture.Probes.DeleteAsync(fixture.Alice with { UserId = ProbeFixture.BobId }, carolProbe)).IsEqualTo(ProbeMutationStatus.Unauthorized);

        await Assert.That(await fixture.Store.GetRevisionAsync()).IsEqualTo(revision);
        await Assert.That(await fixture.Probes.ResolveTokenAsync(bobHash)).IsNull();
        await Assert.That(await fixture.Probes.ResolveTokenAsync(carolHash)).IsEqualTo(new ProbeIdentity(carolProbe, "hers", ProbeFixture.BobId, "carol"));
        await new ManagementTokenStore(fixture.Store.Options).RevokeAsync("alice", "fixture");
        await Assert.That((await fixture.Probes.CreateAsync(fixture.Alice, "new", 3, NewHash(), 10)).Status).IsEqualTo(ProbeMutationStatus.Unauthorized);
    }

    [Test]
    public async Task LastRunIsTheNewestOneEvenIfTheClockWasSetBack()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (_, hash) = await fixture.AddProbeAsync();
        await fixture.StartRunAsync(hash);
        fixture.Clock.Now -= TimeSpan.FromHours(1);
        await fixture.StartRunAsync(hash);
        await Assert.That((await fixture.Probes.ListAsync()).Single().LastRunStartedAt).IsEqualTo(fixture.Clock.Now);
    }

    [Test]
    public async Task RotatingReplacesTheTokenAndProbeTokensAreNotManagementTokens()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (id, oldHash) = await fixture.AddProbeAsync();
        string managementHash = NewHash();
        await new ManagementTokenStore(fixture.Store.Options).CreateAsync("alice", "primary", managementHash);
        var owned = new OwnedResourceDatabase(fixture.Store.Options);

        await Assert.That(await fixture.Probes.ResolveTokenAsync(oldHash))
            .IsEqualTo(new ProbeIdentity(id, "probe", ProbeFixture.AliceId, "alice"));
        await Assert.That(await owned.ResolveBearerAsync(oldHash)).IsNull();
        await Assert.That(await fixture.Probes.ResolveTokenAsync(managementHash)).IsNull();

        string newHash = NewHash();
        await Assert.That(await fixture.Probes.RotateTokenAsync(fixture.Alice, id, newHash)).IsEqualTo(ProbeMutationStatus.Success);
        await Assert.That(await fixture.Probes.ResolveTokenAsync(oldHash)).IsNull();
        await Assert.That((await fixture.Probes.ResolveTokenAsync(newHash))!.Id).IsEqualTo(id);
    }

    [Test]
    public async Task TransferRotatesTheTokenAndDiscardsUnfinishedRunsAndStates()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        var (id, oldHash) = await fixture.AddProbeAsync();
        var (otherId, _) = await fixture.AddProbeAsync("bob", "other");
        await fixture.Store.WriteAsync(async db =>
        {
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha" });
            db.Nodes.Add(new NodeRecord { Id = 1, GroupId = 1, Name = "node", Uuid = Guid.CreateVersion7(), Host = "192.0.2.1", Port = 1 });
            foreach (int probeId in new[] { id, otherId })
            {
                db.ProbeRuns.AddRange(
                    new ProbeRunRecord { RunUuid = Guid.CreateVersion7(), ProbeId = probeId, StartedAt = fixture.Clock.Now, CompletedAt = fixture.Clock.Now, IPv4 = true },
                    new ProbeRunRecord { RunUuid = Guid.CreateVersion7(), ProbeId = probeId, StartedAt = fixture.Clock.Now.AddMinutes(1), IPv4 = true });
                db.ProbeNodeStates.Add(new ProbeNodeStateRecord
                {
                    ProbeId = probeId,
                    NodeId = 1,
                    CredentialHash = oldHash,
                    LastObservedAt = fixture.Clock.Now,
                    LastTcpOutcome = ProbeOutcome.Timeout,
                    LastUdpOutcome = ProbeOutcome.Timeout,
                });
            }
            await db.SaveChangesAsync();
        });
        var before = (await fixture.Probes.ListAsync(fixture.Alice))!.Single();
        await Assert.That((before.LastRunStartedAt, before.LastRunCompletedAt)).IsEqualTo((fixture.Clock.Now.AddMinutes(1), null));

        string newHash = NewHash();
        await Assert.That(await fixture.Probes.EditAsync("probe", null, 5, "alice", newHash)).IsEqualTo((ProbeMutationStatus.Success, false));
        await Assert.That(await fixture.Probes.ResolveTokenAsync(oldHash)).IsNotNull();
        await Assert.That(await fixture.Probes.EditAsync("probe", "other", null, "bob", newHash)).IsEqualTo((ProbeMutationStatus.DuplicateName, false));
        await Assert.That(await fixture.Probes.EditAsync("probe", null, null, "nobody", newHash)).IsEqualTo((ProbeMutationStatus.UserNotFound, false));
        await Assert.That(await fixture.Probes.EditAsync("missing", null, null, "bob", newHash)).IsEqualTo((ProbeMutationStatus.ProbeNotFound, false));
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeRuns.CountAsync())).IsEqualTo(4);
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeNodeStates.CountAsync())).IsEqualTo(2);

        await Assert.That(await fixture.Probes.EditAsync("probe", "moved", null, "bob", newHash)).IsEqualTo((ProbeMutationStatus.Success, true));

        await Assert.That(await fixture.Probes.ResolveTokenAsync(oldHash)).IsNull();
        await Assert.That(await fixture.Probes.ResolveTokenAsync(newHash)).IsEqualTo(new ProbeIdentity(id, "moved", ProbeFixture.BobId, "bob"));
        var runs = await fixture.Store.ReadAsync(db => db.ProbeRuns.AsNoTracking().ToArrayAsync());
        await Assert.That(runs.Count(x => x.ProbeId == id && x.CompletedAt is not null)).IsEqualTo(1);
        await Assert.That(runs.Count(x => x.ProbeId == id && x.CompletedAt is null)).IsEqualTo(0);
        await Assert.That(runs.Count(x => x.ProbeId == otherId)).IsEqualTo(2);
        await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeNodeStates.Select(x => x.ProbeId).SingleAsync())).IsEqualTo(otherId);
    }
}
