using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ImmutableRemoteUserNameTests
{
    private const string Method = "aes-256-gcm";

    // Enrollment and self-service names

    [Test]
    public async Task NewPublicMemberNeverInheritsKeysLeftBehindByADeletedMember()
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"));
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice"]);
        int oldAliceId = await fixture.UserIdAsync("alice");
        await fixture.AssociateAsync("pub", outline, isPublic: true);
        await fixture.DeployAsync("pub");
        await Assert.That(await fixture.PasswordAsync("alice", "pub")).IsEqualTo("pw-1");

        // Key 9 occupies the first suffix that the new user would get.
        outline.Keys.Add(OutlineStub.Key("9", $"alice-{oldAliceId}"));
        outline.Usage[1] = 5_000;
        outline.Usage[9] = 7_000;
        await fixture.PullAsync("pub");

        await fixture.Admin.RemoveUsersAsync(["alice"]);
        await fixture.Admin.AddUsersAsync(["alice"]);
        int newAliceId = await fixture.UserIdAsync("alice");
        await Assert.That(newAliceId).IsEqualTo(oldAliceId);
        await Assert.That(await fixture.RemoteNameAsync("alice", "pub")).IsEqualTo($"alice-{newAliceId}-2");

        // Neither the cached keys nor another pull hands over the old password or usage.
        await fixture.PullAsync("pub");
        await Assert.That(await fixture.PasswordAsync("alice", "pub")).IsEmpty();
        await Assert.That(await fixture.Traffic.GetLifetimeUserBytesAsync(newAliceId)).IsEqualTo(0L);
        await Assert.That((await fixture.Groups.ListMembersAsync("pub")).Single().BytesUsed).IsEqualTo(0L);

        await fixture.DeployAsync("pub");
        await Assert.That(outline.Keys.Select(x => x.Name)).IsEquivalentTo(["admin", $"alice-{newAliceId}-2"]);
        await Assert.That(await fixture.PasswordAsync("alice", "pub")).IsEqualTo(outline.Keys[^1].Password);
    }

    [Test]
    public async Task SelfServiceNamesAvoidOtherUsersRemoteNamesButAllowReturningToYourOwn()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (store, admin, owned) = (fixture.Store, fixture.Admin, fixture.Owned);
        await admin.AddUsersAsync(["alice", "bob", "carol"]);
        int aliceId = await fixture.UserIdAsync("alice");
        int bobId = await fixture.UserIdAsync("bob");
        await fixture.Groups.AddAsync(["vip", "keyless"], "alice", isPublic: false, null, null);
        await admin.JoinGroupAsync("alice", "vip");
        await admin.JoinGroupAsync("carol", "keyless");
        await admin.RenameUserAsync("carol", "caroline");
        int vipId = (await store.FindGroupAsync("vip"))!.Id;
        int keylessId = (await store.FindGroupAsync("keyless"))!.Id;
        await store.WriteAsync(db =>
        {
            db.OutlineKeys.AddRange(
                new OutlineKeyRecord { GroupId = vipId, Position = 0, Id = "1", Name = "alice" },
                new OutlineKeyRecord { GroupId = vipId, Position = 1, Id = "2", Name = "leftover" },
                new OutlineKeyRecord { GroupId = keylessId, Position = 0, Id = "1", Name = "elsewhere" });
            return Task.CompletedTask;
        });

        await Assert.That(await owned.RenameUserAsync(aliceId, "alicia")).IsEqualTo(OwnedResourceResult.Success);

        var registration = new RegistrationTokenStore(store.Options);
        string token = (await registration.IssueRegistrationAsync()).Token;
        // "alice" has a cached key, "carol" is only a remote name, and "leftover" is a key without a member.
        foreach (string reserved in new[] { "alice", "carol", "leftover" })
        {
            await Assert.That(await owned.RenameUserAsync(bobId, reserved)).IsEqualTo(OwnedResourceResult.Conflict);
            await Assert.That((await registration.RedeemRegistrationAsync(token, reserved)).Status).IsEqualTo(RegistrationTokenStatus.UsernameTaken);
        }
        await Assert.That((await registration.RedeemRegistrationAsync(token, "dave")).Status).IsEqualTo(RegistrationTokenStatus.Success);

        await Assert.That(await owned.RenameUserAsync(aliceId, "alice")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await fixture.RemoteNameAsync("alice", "vip")).IsEqualTo("alice");
        // Owning a remote name in one group does not free the same name on a key in another group.
        await Assert.That(await owned.RenameUserAsync(aliceId, "elsewhere")).IsEqualTo(OwnedResourceResult.Conflict);
    }

    // SSMv1

    [Test]
    public async Task Ssmv1SyncKeepsRemoteNamesAcrossRenamesAndPushesChangedPasswords()
    {
        await using var ssm = await SsmStub.StartAsync();
        await using var fixture = await Fixture.CreateAsync();
        var (admin, traffic) = (fixture.Admin, fixture.Traffic);
        await admin.AddUsersAsync(["alice", "bob"]);
        int aliceId = await fixture.UserIdAsync("alice");
        await fixture.Groups.AddAsync(["ssm-g"], "alice", isPublic: false, ssm.BaseUri, ShadowsocksMethods.DefaultSsmv1ServerMethod);
        await admin.JoinGroupAsync("alice", "ssm-g");

        await fixture.DeployAsync("ssm-g");
        await Assert.That(ssm.Users["alice"]).IsNotEmpty();
        await Assert.That(await fixture.PasswordAsync("alice", "ssm-g")).IsEqualTo(ssm.Users["alice"]);

        ssm.AddStats("alice", 1024, 512);
        await fixture.PullAsync("ssm-g");
        await Assert.That(await fixture.Owned.RenameUserAsync(aliceId, "alicia")).IsEqualTo(OwnedResourceResult.Success);
        await admin.AddUsersAsync(["alice"]);
        int otherAliceId = await fixture.UserIdAsync("alice");

        // Deploying after the rename neither deletes nor recreates the remote user.
        ssm.Requests.Clear();
        await fixture.DeployAsync("ssm-g");
        await Assert.That(ssm.Requests).IsEquivalentTo(["GET /ssm/users"]);

        // A password changed locally is pushed with PATCH.
        await fixture.Groups.SetCredentialAsync("ssm-g", ShadowsocksMethods.DefaultSsmv1ServerMethod, "changed-locally", ["alicia"], allUsers: false, generate: false, overwrite: true);
        ssm.Requests.Clear();
        await fixture.DeployAsync("ssm-g");
        await Assert.That(ssm.Requests).IsEquivalentTo(["GET /ssm/users", "PATCH /ssm/users/alice"]);
        await Assert.That(ssm.Users["alice"]).IsEqualTo("changed-locally");

        // Passwords and usage pulled under the old name go to the renamed member. The remote user "alicia" matches
        // a member's local name only, so it must not overwrite that member.
        ssm.Users["alice"] = "changed-remotely";
        ssm.Users["alicia"] = "unrelated";
        ssm.AddStats("alice", 2048, 1024);
        ssm.AddStats("alicia", 100, 50);
        await fixture.PullAsync("ssm-g");
        await Assert.That(await fixture.PasswordAsync("alicia", "ssm-g")).IsEqualTo("changed-remotely");
        await Assert.That(await fixture.Store.FindMembershipAsync("alice", "ssm-g")).IsNull();
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(aliceId)).IsEqualTo(4608L);
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(otherAliceId)).IsEqualTo(0L);

        // Leaving, renaming, and rejoining keeps the usage history and replaces the remote user.
        await admin.LeaveGroupsAsync("alicia", ["ssm-g"], allGroups: false);
        await admin.RenameUserAsync("alicia", "alice-rejoined");
        await admin.JoinGroupAsync("alice-rejoined", "ssm-g");
        await fixture.DeployAsync("ssm-g");
        await Assert.That(ssm.Users.Keys).IsEquivalentTo(["alice-rejoined"]);
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(aliceId)).IsEqualTo(4608L);
    }

    [Test]
    public async Task Ssmv1UsageOfARemovedMemberStaysUnlinkedUntilTheNameIsEnrolled()
    {
        await using var ssm = await SsmStub.StartAsync();
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice"]);
        int aliceId = await fixture.UserIdAsync("alice");
        await fixture.Groups.AddAsync(["ssm-g"], null, isPublic: false, ssm.BaseUri, null);

        // The server still reports usage for a removed user whose name now belongs to someone else.
        ssm.AddStats("alice", 700, 300);
        await fixture.PullAsync("ssm-g");
        await Assert.That(await fixture.Store.FindMembershipAsync("alice", "ssm-g")).IsNull();
        await Assert.That(await fixture.Traffic.GetLifetimeUserBytesAsync(aliceId)).IsEqualTo(0L);
        var sample = await fixture.Store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking().SingleAsync());
        await Assert.That(sample.UserId).IsNull();
        await Assert.That(sample.UserName).IsEqualTo("alice");

        // A user listed by the server is still enrolled by the pull, and owns the usage from then on.
        ssm.Users["alice"] = "psk";
        ssm.AddStats("alice", 40, 2);
        await fixture.PullAsync("ssm-g");
        await Assert.That(await fixture.PasswordAsync("alice", "ssm-g")).IsEqualTo("psk");
        await Assert.That(await fixture.Traffic.GetLifetimeUserBytesAsync(aliceId)).IsEqualTo(42L);
    }

    [Test]
    [Arguments(StubAction.Fail)]
    [Arguments(StubAction.Hang)]
    public async Task InterruptedSsmv1DeployKeepsPasswordsAlreadyOnTheServer(StubAction interruption)
    {
        await using var ssm = await SsmStub.StartAsync();
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice", "bob"]);
        await fixture.Groups.AddAsync(["ssm-g"], null, isPublic: true, ssm.BaseUri, null);
        using var cancellation = new CancellationTokenSource();
        ssm.OnRequest = (request, body) => request == "POST /ssm/users" && body.Contains("bob")
            ? Interrupt(interruption, cancellation)
            : StubAction.Respond;

        await fixture.ExpectInterruptedDeployAsync("ssm-g", interruption, cancellation.Token);

        await Assert.That(ssm.Users.Keys).IsEquivalentTo(["alice"]);
        await Assert.That(await fixture.PasswordAsync("alice", "ssm-g")).IsEqualTo(ssm.Users["alice"]);
        await Assert.That(await fixture.PasswordAsync("bob", "ssm-g")).IsEmpty();
    }

    // Outline

    [Test]
    public async Task OutlineSyncKeepsRemoteNamesAcrossRenamesAndRotations()
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"));
        await using var fixture = await Fixture.CreateAsync();
        var (admin, sync) = (fixture.Admin, fixture.Sync);
        await admin.AddUsersAsync(["alice", "bob", "charlie"]);
        await fixture.AssociateAsync("out", outline, isPublic: true, defaultUser: "charlie");
        await admin.SetUserDataLimitAsync("alice", global: null, perGroup: 4096, ["out"]);

        await fixture.DeployAsync("out");
        await Assert.That(outline.Keys.Select(x => x.Name)).IsEquivalentTo(["charlie", "alice", "bob"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-1");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEqualTo("pw-2");

        await admin.RenameUserAsync("alice", "alicia");
        await admin.RenameUserAsync("charlie", "charles");
        await admin.AddUsersAsync(["alice"]);
        string newAliceRemoteName = await fixture.RemoteNameAsync("alice", "out");
        await Assert.That((await sync.GetOutlineServerAsync("out"))!.DefaultUser).IsEqualTo("charles");

        // The next deploy only creates a key for the new user.
        outline.Requests.Clear();
        await fixture.DeployAsync("out");
        await Assert.That(outline.Requests.Where(x => x.StartsWith("DELETE /access-keys/", StringComparison.Ordinal))).IsEmpty();
        await Assert.That(outline.Keys.Single(x => x.Name == "alice").Password).IsEqualTo("pw-1");
        await Assert.That(outline.Keys.Single(x => x.Name == newAliceRemoteName).Password).IsEqualTo("pw-3");

        // Rotation is requested by local name and replaces the key under the remote name.
        var rotation = await sync.RotatePasswordsAsync(allGroups: false, ["out"], ["alicia"]);
        await Assert.That(rotation.Failures).IsEmpty();
        await Assert.That(await fixture.PasswordAsync("alicia", "out")).IsEqualTo("pw-4");
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-3");
        await Assert.That(outline.Keys.Single(x => x.Name == "alice").DataLimit!.Bytes).IsEqualTo(4096L);

        await fixture.PullAsync("out");
        await Assert.That(await fixture.PasswordAsync("alicia", "out")).IsEqualTo("pw-4");
        await Assert.That(await fixture.PasswordAsync("charles", "out")).IsEqualTo("pw-0");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEqualTo("pw-2");
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-3");
    }

    [Test]
    public async Task OutlineDeployKeepsTheDuplicateKeyThatTheMemberUses()
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"), OutlineStub.Key("1", "alice"));
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice"]);
        await fixture.AssociateAsync("out", outline, isPublic: false);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-1");

        // The rotation creates key 2 but fails to delete key 1, which leaves two keys named "alice".
        outline.OnRequest = (request, _) => request == "DELETE /access-keys/1" ? StubAction.Fail : StubAction.Respond;
        var rotation = await fixture.Sync.RotatePasswordsAsync(allGroups: false, ["out"], ["alice"]);
        await Assert.That(rotation.Failures.Keys).IsEquivalentTo(["out"]);
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "1", "2"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-2");

        outline.OnRequest = (_, _) => StubAction.Respond;
        await fixture.DeployAsync("out");
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "2"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-2");

        // Key "0" cannot be deleted, so when it has the same name both keys stay and the member keeps theirs.
        outline.Keys.Single(x => x.Id == "0").Name = "alice";
        await fixture.DeployAsync("out");
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "2"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-2");

        // A member who uses key "0" keeps it, and the other duplicate goes away.
        await fixture.Groups.SetCredentialAsync("out", Method, "pw-0", ["alice"], allUsers: false, generate: false, overwrite: true);
        await fixture.DeployAsync("out");
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-0");
    }

    [Test]
    public async Task OutlineDeployDiscardsANewKeyWhoseDataLimitCannotBeSet()
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"));
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice", "bob"]);
        await fixture.AssociateAsync("out", outline, isPublic: true);
        await fixture.Admin.SetUserDataLimitAsync("bob", global: null, perGroup: 4096, ["out"]);

        // Alice's finished key is kept. Bob's key without its limit is deleted and never stored.
        outline.OnRequest = (request, _) => request == "PUT /access-keys/2/data-limit" ? StubAction.Fail : StubAction.Respond;
        await Assert.That((await fixture.Sync.SyncAsync(["out"], pull: false)).FailedGroups).IsEquivalentTo(["out"]);
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "1"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-1");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEmpty();
        await Assert.That(await fixture.CachedKeyIdsAsync("out")).IsEquivalentTo(["0", "1"]);

        // If the server also refuses the deletion, the cache keeps showing the leftover key, still without a password for Bob.
        outline.OnRequest = (request, _) => request is "PUT /access-keys/3/data-limit" or "DELETE /access-keys/3" ? StubAction.Fail : StubAction.Respond;
        await Assert.That((await fixture.Sync.SyncAsync(["out"], pull: false)).FailedGroups).IsEquivalentTo(["out"]);
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEmpty();
        await Assert.That(await fixture.CachedKeyIdsAsync("out")).IsEquivalentTo(["0", "1", "3"]);

        // The next deploy finishes that key instead of creating another one.
        outline.OnRequest = (_, _) => StubAction.Respond;
        await fixture.DeployAsync("out");
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "1", "3"]);
        await Assert.That(outline.Keys.Single(x => x.Id == "3").DataLimit!.Bytes).IsEqualTo(4096L);
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEqualTo("pw-3");
    }

    [Test]
    [Arguments(StubAction.Fail)]
    [Arguments(StubAction.Hang)]
    public async Task InterruptedOutlineDeployAndRotationKeepFinishedKeysAndRollBackTheUnfinishedOne(StubAction interruption)
    {
        await using var outline = await OutlineStub.StartAsync(OutlineStub.Key("0", "admin"));
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice", "bob"]);
        await fixture.AssociateAsync("out", outline, isPublic: true);

        using var deployCancellation = new CancellationTokenSource();
        outline.OnRequest = (request, _) => request == "PUT /access-keys/2/name" ? Interrupt(interruption, deployCancellation) : StubAction.Respond;
        await fixture.ExpectInterruptedDeployAsync("out", interruption, deployCancellation.Token);
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "1"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-1");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEmpty();

        outline.OnRequest = (_, _) => StubAction.Respond;
        await fixture.DeployAsync("out");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEqualTo("pw-3");

        // Alice's key 1 is replaced by key 4. Bob's key 5 is interrupted, so key 3 stays valid.
        using var rotationCancellation = new CancellationTokenSource();
        outline.OnRequest = (request, _) => request == "PUT /access-keys/5/name" ? Interrupt(interruption, rotationCancellation) : StubAction.Respond;
        var rotation = fixture.Sync.RotatePasswordsAsync(allGroups: false, ["out"], [], rotationCancellation.Token);
        if (interruption == StubAction.Hang)
            await Assert.That(async () => await rotation).Throws<OperationCanceledException>();
        else
            await Assert.That((await rotation).Failures.Keys).IsEquivalentTo(["out"]);
        await Assert.That(outline.Keys.Select(x => x.Id)).IsEquivalentTo(["0", "3", "4"]);
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-4");
        await Assert.That(await fixture.PasswordAsync("bob", "out")).IsEqualTo("pw-3");
        await Assert.That(await fixture.CachedKeyIdsAsync("out")).IsEquivalentTo(["0", "3", "4"]);
    }

    [Test]
    public async Task DefaultUserIsEnrolledOnlyWhenKeyZeroCarriesTheirName()
    {
        await using var outline = await OutlineStub.StartAsync();
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice"]);

        // Without key "0" there is nothing to assign, so no membership without credentials appears.
        await fixture.AssociateAsync("out", outline, isPublic: false, defaultUser: "alice");
        await Assert.That(await fixture.Store.FindMembershipAsync("alice", "out")).IsNull();

        outline.Keys.Add(OutlineStub.Key("0", ""));
        await fixture.Sync.SetOutlineServerAsync("out", null, null, null, null, "alice");
        await Assert.That(await fixture.RemoteNameAsync("alice", "out")).IsEqualTo("alice");
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-0");

        // Assigning key "0" again after leaving reuses its cached name instead of avoiding it.
        await fixture.Admin.LeaveGroupsAsync("alice", ["out"], allGroups: false);
        await fixture.Sync.SetOutlineServerAsync("out", null, null, null, null, "alice");
        await Assert.That(await fixture.RemoteNameAsync("alice", "out")).IsEqualTo("alice");
        await Assert.That(await fixture.PasswordAsync("alice", "out")).IsEqualTo("pw-0");
    }

    // Usage, limits, and reports

    [Test]
    public async Task UnlinkedKeysStaySeparateFromAMemberWithTheSameName()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Admin.AddUsersAsync(["alice"]);
        int aliceId = await fixture.UserIdAsync("alice");
        await fixture.Groups.AddAsync(["out"], null, isPublic: false, null, null);
        int groupId = (await fixture.Store.FindGroupAsync("out"))!.Id;
        await fixture.Store.WriteAsync(db =>
        {
            db.OutlineKeys.AddRange(
                new OutlineKeyRecord { GroupId = groupId, Position = 0, Id = "1", Name = "alice", DataLimit = 5_000 },
                new OutlineKeyRecord { GroupId = groupId, Position = 1, Id = "2", Name = $"alice-{aliceId}" });
            db.Memberships.Add(new MembershipRecord { UserId = aliceId, GroupId = groupId, RemoteUserName = $"alice-{aliceId}" });
            db.OutlineUsage.AddRange(
                new OutlineUsageRecord { GroupId = groupId, KeyId = 1, Bytes = 700 },
                new OutlineUsageRecord { GroupId = groupId, KeyId = 2, Bytes = 30 });
            return Task.CompletedTask;
        });

        var limits = await fixture.Groups.GetCustomDataLimitsAsync("out");
        await Assert.That(string.Join("; ", limits)).IsEqualTo("(alice, , 5000)");
        await fixture.Store.ExecuteAsync(db => db.OutlineKeys.Where(x => x.Id == "2")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DataLimit, 9_000L)));
        limits = await fixture.Groups.GetCustomDataLimitsAsync("out");
        await Assert.That(string.Join("; ", limits)).IsEqualTo($"(alice, {aliceId}, 9000); (alice, , 5000)");

        var usage = (await fixture.Traffic.ListGroupUsageAsync(TrafficRange.All)).Single();
        await Assert.That(usage.OutlineBytes).IsEqualTo(730L);
        await Assert.That(usage.Members.Select(x => $"{x.UserName}/{x.UserId}: {x.OutlineBytes}"))
            .IsEquivalentTo([$"alice/{aliceId}: 30", "alice/: 700"]);
        await Assert.That((await fixture.Groups.ListMembersAsync("out")).Single().BytesUsed).IsEqualTo(30L);

        await Assert.That(ReportHelper.FormatUserName("alice", aliceId)).IsEqualTo("alice");
        await Assert.That(ReportHelper.FormatUserName("alice", null)).IsEqualTo("alice (unlinked)");
        await Assert.That(ReportHelper.FormatUserName("", null)).IsEqualTo("(unlinked)");
    }

    [Test]
    public async Task TrafficLimitsAndReportsAcrossCliServerAndBotShowCurrentUsernameAndNeverLeakOldRemoteNameOrSwallowOrphanUsage()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-remote-name-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory);
            var admin = new AdminDatabase(store.Options);
            var groups = new GroupDatabase(store.Options);
            var owned = new OwnedResourceDatabase(store.Options);
            var traffic = new TrafficDatabase(store.Options);
            var onlineConfig = new OnlineConfigDatabase(store.Options);

            // Use distinctive old remote name "legacyhandle01" so substring leak checks are unambiguous.
            await admin.AddUsersAsync(["legacyhandle01", "owner"]);
            int renamedUserId = (await store.FindUserAsync("legacyhandle01"))!.Id;
            int ownerId = (await store.FindUserAsync("owner"))!.Id;

            await groups.AddAsync(["hybrid-group", "orphan-group"], "owner", isPublic: false, null, null);
            int hybridGroupId = (await store.FindGroupAsync("hybrid-group"))!.Id;
            int orphanGroupId = (await store.FindGroupAsync("orphan-group"))!.Id;

            await admin.JoinGroupAsync("legacyhandle01", "hybrid-group");
            await admin.SetCredentialAsync("legacyhandle01", "hybrid-group", "aes-256-gcm", "secret-pw");
            await admin.SetUserDataLimitAsync("legacyhandle01", global: 100_000L, perGroup: 50_000L, ["hybrid-group"]);

            var now = DateTimeOffset.UtcNow.AddMinutes(-10);
            await store.WriteAsync(db =>
            {
                db.Nodes.Add(new NodeRecord
                {
                    GroupId = hybridGroupId,
                    Name = "n1",
                    Uuid = Guid.CreateVersion7(),
                    Host = "node.example.test",
                    Port = 8388,
                    OwnerUserId = ownerId,
                });
                // Outline key in hybrid-group still carries the join-time RemoteUserName "legacyhandle01".
                db.OutlineKeys.Add(new OutlineKeyRecord
                {
                    GroupId = hybridGroupId,
                    Position = 0,
                    Id = "7",
                    Name = "legacyhandle01",
                    Password = "secret-pw",
                    Port = 8388,
                    Method = "aes-256-gcm",
                    DataLimit = 50_000L,
                    AccessUrl = "ss://7",
                });
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = hybridGroupId, KeyId = 7, Bytes = 4_000L });

                var hybridSample = new SsmTrafficSampleRecord
                {
                    GroupId = hybridGroupId,
                    CollectedAt = now,
                    DownlinkPackets = 10,
                    DownlinkBytes = 6_000L,
                    UplinkPackets = 5,
                    UplinkBytes = 2_000L,
                };
                hybridSample.Users.Add(new SsmUserTrafficSampleRecord
                {
                    UserId = renamedUserId,
                    DownlinkPackets = 10,
                    DownlinkBytes = 6_000L,
                    UplinkPackets = 5,
                    UplinkBytes = 2_000L,
                });
                db.SsmTrafficSamples.Add(hybridSample);

                // Unlinked orphan Outline and SSMv1 usage under name "ghosttwin" in orphan-group.
                db.OutlineKeys.Add(new OutlineKeyRecord
                {
                    GroupId = orphanGroupId,
                    Position = 0,
                    Id = "8",
                    Name = "ghosttwin",
                    Password = "pw",
                    Port = 8388,
                    Method = "aes-256-gcm",
                    AccessUrl = "ss://8",
                });
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = orphanGroupId, KeyId = 8, Bytes = 9_999L });
                var orphanSample = new SsmTrafficSampleRecord
                {
                    GroupId = orphanGroupId,
                    CollectedAt = now,
                    DownlinkBytes = 8_888L,
                };
                orphanSample.Users.Add(new SsmUserTrafficSampleRecord
                {
                    UserId = null,
                    UserName = "ghosttwin",
                    DownlinkBytes = 8_888L,
                });
                db.SsmTrafficSamples.Add(orphanSample);
                return Task.CompletedTask;
            });

            // Rename "legacyhandle01" -> "freshpersona", and AFTER orphan traffic exists, create a new user named "ghosttwin".
            await Assert.That((await admin.RenameUserAsync("legacyhandle01", "freshpersona")).Changed).IsTrue();
            await Assert.That((await admin.AddUsersAsync(["ghosttwin"])).Single().Changed).IsTrue();
            var freshUser = (await store.FindUserAsync("freshpersona"))!;
            var ghostTwin = (await store.FindUserAsync("ghosttwin"))!;

            // Add post-rename SSMv1 sample for freshpersona (linked by UserId).
            await store.WriteAsync(db =>
            {
                var postRenameSample = new SsmTrafficSampleRecord
                {
                    GroupId = hybridGroupId,
                    CollectedAt = now.AddMinutes(5),
                    DownlinkBytes = 3_000L,
                    UplinkBytes = 1_000L,
                };
                postRenameSample.Users.Add(new SsmUserTrafficSampleRecord
                {
                    UserId = renamedUserId,
                    DownlinkBytes = 3_000L,
                    UplinkBytes = 1_000L,
                });
                db.SsmTrafficSamples.Add(postRenameSample);
                return Task.CompletedTask;
            });

            // Expected total for freshpersona: historical SSM (8,000) + post-rename SSM (4,000) + Outline (4,000) = 16,000 bytes.
            const long expectedBytes = 16_000L;
            await Assert.That(await traffic.GetLifetimeUserBytesAsync(freshUser.Id)).IsEqualTo(expectedBytes);
            var userUsage = await traffic.GetUserUsageAsync(freshUser.Id, TrafficRange.All);
            await Assert.That(userUsage.Single().LifetimeBytesUsed).IsEqualTo(expectedBytes);
            await Assert.That(userUsage.Single().BytesRemaining).IsEqualTo(50_000L - expectedBytes);

            // New user "ghosttwin" MUST have 0 bytes across every API and never swallow orphan-group's unlinked usage!
            await Assert.That(await traffic.GetLifetimeUserBytesAsync(ghostTwin.Id)).IsEqualTo(0L);
            await Assert.That((await traffic.GetUserUsageAsync(ghostTwin.Id, TrafficRange.All)).Count).IsEqualTo(0);
            await Assert.That((await admin.GetUserAsync("ghosttwin"))!.BytesUsed).IsEqualTo(0L);
            var ghostDelivery = await onlineConfig.LookupAsync(ghostTwin.DeliverySecret, [], [], [], []);
            await Assert.That(ghostDelivery.User!.BytesUsed).IsEqualTo(0L);

            // AdminDatabase, GroupDatabase, OwnedResourceDatabase, OnlineConfigDatabase, BotDatabase checks for freshpersona.
            await Assert.That((await admin.GetUserAsync("freshpersona"))!.BytesUsed).IsEqualTo(expectedBytes);
            var groupMember = (await groups.ListMembersAsync("hybrid-group")).Single();
            await Assert.That(groupMember.UserName).IsEqualTo("freshpersona");
            await Assert.That(groupMember.BytesUsed).IsEqualTo(expectedBytes);
            var customLimits = await groups.GetCustomDataLimitsAsync("hybrid-group");
            await Assert.That(customLimits.Single().UserName).IsEqualTo("freshpersona");

            var ownedDetails = await owned.GetGroupMembersAsync(ownerId, hybridGroupId);
            await Assert.That(ownedDetails!.Members.Single().UserName).IsEqualTo("freshpersona");
            await Assert.That(ownedDetails.Members.Single().BytesUsed).IsEqualTo(expectedBytes);

            var freshDelivery = await onlineConfig.LookupAsync(freshUser.DeliverySecret, [], [], [], []);
            await Assert.That(freshDelivery.UserName).IsEqualTo("freshpersona");
            await Assert.That(freshDelivery.User!.BytesUsed).IsEqualTo(expectedBytes);
            await Assert.That(freshDelivery.User.BytesRemaining).IsEqualTo(100_000L - expectedBytes);

            var botDb = new BotDatabase(store.Options);
            var botLimits = await botDb.GetGroupLimitsAsync("hybrid-group");
            await Assert.That(botLimits!.CustomLimits.Single().Name).IsEqualTo("freshpersona");

            // Telegram Bot output verification (/get_user_data_usage, /get_group_data_usage, /get_group_data_limit, /report).
            await new TelegramStore(store.Options).LinkByUserIdAsync(7001, freshUser.Id);
            await new TelegramStore(store.Options).LinkByUserIdAsync(7002, ghostTwin.Id);
            var sentTexts = new List<string>();
            using var botHttp = new HttpClient(new BotCaptureHandler(sentTexts));
            var botClient = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), botHttp);
            var botConfig = new BotConfig
            {
                BotToken = "123456:placeholder",
                UsersCanSeeAllUsers = true,
                UsersCanSeeAllGroups = true,
                UsersCanSeeGroupDataUsage = true,
                UsersCanSeeGroupDataLimit = true,
            };
            var handler = new UpdateHandler("examplebot", NullLogger.Instance, botClient, store.Options, new StaticOptionsMonitor<BotConfig>(botConfig));
            var updates = Channel.CreateUnbounded<Update>();
            void EnqueueBot(long senderId, string text) => updates.Writer.TryWrite(new Update
            {
                Message = new Message
                {
                    Id = 1,
                    Chat = new Chat { Id = senderId, Type = ChatType.Private },
                    From = new User { Id = senderId, FirstName = "Tester" },
                    Text = text,
                },
            });
            EnqueueBot(7001, "/get_user_data_usage");
            EnqueueBot(7001, "/get_group_data_usage hybrid-group");
            EnqueueBot(7001, "/get_group_data_limit hybrid-group");
            EnqueueBot(7001, "/report");
            EnqueueBot(7002, "/get_user_data_usage");
            EnqueueBot(7002, "/get_group_data_usage orphan-group");
            updates.Writer.Complete();
            await handler.RunAsync(updates.Reader);

            await Assert.That(sentTexts.Count).IsEqualTo(6);
            for (int i = 0; i < 4; i++)
            {
                await Assert.That(sentTexts[i]).Contains("freshpersona");
                await Assert.That(sentTexts[i]).DoesNotContain("legacyhandle01");
            }
            await Assert.That(sentTexts[4]).Contains("Lifetime used: *0 B*");
            await Assert.That(sentTexts[5]).Contains("ghosttwin (unlinked)");

            // End-to-end CLI verification across report (+ CSV export), user, group, and traffic subcommands.
            store.Dispose();
            var csvDir = Path.Combine(directory, "csv");
            string[][] cliInvocations =
            [
                ["report", "--csv-outdir", csvDir],
                ["user", "get-data-usage", "freshpersona"],
                ["user", "get-data-usage", "ghosttwin"],
                ["group", "get-data-usage", "hybrid-group"],
                ["group", "get-data-usage", "orphan-group"],
                ["group", "get-data-limit", "hybrid-group"],
                ["group", "get-ssm-traffic", "hybrid-group"],
                ["user", "get-ssm-traffic", "freshpersona"],
            ];
            var combinedCliOutput = new StringBuilder();
            foreach (var args in cliInvocations)
            {
                var (exitCode, output) = await RunCliAsync(directory, args);
                await Assert.That(exitCode).IsEqualTo(0);
                combinedCliOutput.AppendLine(output);
            }
            string allCliText = combinedCliOutput.ToString();
            await Assert.That(allCliText).Contains("freshpersona");
            await Assert.That(allCliText).DoesNotContain("legacyhandle01");
            await Assert.That(allCliText).Contains("ghosttwin (unlinked)");

            string userCsv = await File.ReadAllTextAsync(Path.Combine(csvDir, "data-usage-by-user.csv"));
            await Assert.That(userCsv).Contains("freshpersona,16000,84000");
            await Assert.That(userCsv).Contains("ghosttwin,,");
            await Assert.That(userCsv).DoesNotContain("legacyhandle01");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Cancels the operation when the server is about to stop answering, and otherwise lets the request fail.</summary>
    private static StubAction Interrupt(StubAction interruption, CancellationTokenSource cancellation)
    {
        if (interruption == StubAction.Hang)
            cancellation.Cancel();
        return interruption;
    }

    private static async Task<(int ExitCode, string Output)> RunCliAsync(string directory, params string[] arguments)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(dll);
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"ss-uri-gen {string.Join(' ', arguments)} did not exit in time.{Environment.NewLine}{await stdout}{await stderr}");
        }
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>An in-memory database with every storage API a test needs.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection connection;

        private Fixture(SqliteConnection connection, StorageDatabase store)
        {
            this.connection = connection;
            Store = store;
            Admin = new(store.Options);
            Groups = new(store.Options);
            Owned = new(store.Options);
            Sync = new(store.Options);
            Traffic = new(store.Options);
        }

        public StorageDatabase Store { get; }
        public AdminDatabase Admin { get; }
        public GroupDatabase Groups { get; }
        public OwnedResourceDatabase Owned { get; }
        public GroupSyncDatabase Sync { get; }
        public TrafficDatabase Traffic { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
            await connection.OpenAsync();
            var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
            await store.InitializeAsync();
            return new(connection, store);
        }

        public async Task<int> UserIdAsync(string userName) => (await Store.FindUserAsync(userName))!.Id;

        public async Task<string> RemoteNameAsync(string userName, string group) => (await Store.FindMembershipAsync(userName, group))!.RemoteUserName;

        public async Task<string> PasswordAsync(string userName, string group) => (await Store.FindMembershipAsync(userName, group))!.Password;

        public async Task<string[]> CachedKeyIdsAsync(string group)
        {
            int groupId = (await Store.FindGroupAsync(group))!.Id;
            return await Store.ReadAsync(db => db.OutlineKeys.Where(x => x.GroupId == groupId).Select(x => x.Id).ToArrayAsync());
        }

        public async Task AssociateAsync(string group, OutlineStub outline, bool isPublic, string? defaultUser = null)
        {
            await Groups.AddAsync([group], null, isPublic, null, null);
            var result = await Sync.AssociateOutlineServerAsync(group, outline.ApiKey, applyDefaultUser: defaultUser is not null, defaultUser, applyDataLimit: false);
            await Assert.That(result.Status).IsEqualTo(OutlineAssociationStatus.Success).Because(result.Detail ?? "");
        }

        public Task DeployAsync(string group) => SyncAsync(group, pull: false);

        public Task PullAsync(string group) => SyncAsync(group, pull: true);

        public async Task ExpectInterruptedDeployAsync(string group, StubAction interruption, CancellationToken cancellationToken)
        {
            var deploy = Sync.SyncAsync([group], pull: false, cancellationToken);
            if (interruption == StubAction.Hang)
                await Assert.That(async () => await deploy).Throws<OperationCanceledException>();
            else
                await Assert.That((await deploy).FailedGroups).IsEquivalentTo([group]);
        }

        public async ValueTask DisposeAsync()
        {
            Store.Dispose();
            await connection.DisposeAsync();
        }

        private async Task SyncAsync(string group, bool pull)
        {
            var report = await Sync.SyncAsync([group], pull);
            await Assert.That(report.FailedGroups).IsEmpty().Because(string.Join("; ", report.Errors?.Values ?? []));
        }
    }

    private sealed class BotCaptureHandler(List<string> sentTexts) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (doc.RootElement.TryGetProperty("text", out var textProp))
                sentTexts.Add(textProp.GetString()!);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":1,"date":0,"chat":{"id":1,"type":"private"}}}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
