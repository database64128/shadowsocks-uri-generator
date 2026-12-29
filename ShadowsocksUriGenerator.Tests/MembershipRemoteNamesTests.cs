using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Tests;

public sealed class MembershipRemoteNamesTests
{
    [Test]
    public async Task RemoteNameAllocatorDisambiguatesCollisionsDeterministicallyWithin128CharLimit()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);

        await Assert.That(MembershipRemoteNames.Allocate("alice", 1, used)).IsEqualTo("alice");
        await Assert.That(MembershipRemoteNames.Allocate("Alice", 2, used)).IsEqualTo("Alice");
        await Assert.That(MembershipRemoteNames.Allocate("alice", 2, used)).IsEqualTo("alice-2");
        // If "alice-3" was already taken before user 3 ("alice") joins, fallback advances to "alice-3-2".
        await Assert.That(MembershipRemoteNames.Allocate("alice-3", 9, used)).IsEqualTo("alice-3");
        await Assert.That(MembershipRemoteNames.Allocate("alice", 3, used)).IsEqualTo("alice-3-2");

        // Exact 128-character boundary without collision and with multiple collisions.
        string maxName = new('x', ResourceNames.MaxLength);
        string firstMax = MembershipRemoteNames.Allocate(maxName, 10, used);
        await Assert.That(firstMax).IsEqualTo(maxName);
        await Assert.That(firstMax.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(ResourceNames.IsValidName(firstMax)).IsTrue();

        string secondMax = MembershipRemoteNames.Allocate(maxName, 42, used);
        await Assert.That(secondMax.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(secondMax).EndsWith("-42");
        await Assert.That(ResourceNames.IsValidName(secondMax)).IsTrue();

        // Pre-occupy the first collision slot to force multi-level suffix truncation at 128 chars.
        used.Add(string.Concat(maxName.AsSpan(0, ResourceNames.MaxLength - "-77".Length), "-77"));
        string thirdMax = MembershipRemoteNames.Allocate(maxName, 77, used);
        await Assert.That(thirdMax.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(thirdMax).EndsWith("-77-2");
        await Assert.That(ResourceNames.IsValidName(thirdMax)).IsTrue();

        // UTF-16 surrogate pair right across the truncation boundary must never produce an unpaired surrogate.
        // 125 'a' + "🚀" (2 UTF-16 chars at indices 125..126) + 'z' (index 127) = 128 chars.
        // Suffix "-5" (length 2) leaves maxPrefixLength = 126, where index 125 is a high surrogate.
        string emojiBoundaryName = string.Concat(new string('a', 125), "🚀", "z");
        await Assert.That(emojiBoundaryName.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(MembershipRemoteNames.Allocate(emojiBoundaryName, 1, used)).IsEqualTo(emojiBoundaryName);

        string emojiCollision = MembershipRemoteNames.Allocate(emojiBoundaryName, 5, used);
        await Assert.That(emojiCollision).IsEqualTo(string.Concat(new string('a', 125), "-5"));
        await Assert.That(emojiCollision.Length).IsEqualTo(127);
        await Assert.That(ResourceNames.IsValidName(emojiCollision)).IsTrue();
        await Assert.That(emojiCollision.EnumerateRunes().Count()).IsEqualTo(127);
    }

    [Test]
    public async Task RemoteNameAllocatorKeepsLongHistoricalNamesAndShortensOnlyOnCollision()
    {
        // Names imported from old JSON files may exceed the current limit.
        string historicalName = new('h', ResourceNames.MaxLength + 72);
        var used = new HashSet<string>(StringComparer.Ordinal);

        await Assert.That(MembershipRemoteNames.Allocate(historicalName, 1, used)).IsEqualTo(historicalName);

        string shortened = MembershipRemoteNames.Allocate(historicalName, 2, used);
        await Assert.That(shortened.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(shortened).EndsWith("h-2");
    }

    [Test]
    public async Task SameNamedUsersGetDistinctRemoteNamesOnEveryEnrollmentPath()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        using var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var admin = new AdminDatabase(store.Options);
        var groups = new GroupDatabase(store.Options);
        var owned = new OwnedResourceDatabase(store.Options);
        string maxName = new('m', ResourceNames.MaxLength);
        await admin.AddUsersAsync(["owner", "alice", maxName]);
        int ownerId = await UserIdAsync("owner");

        await groups.AddAsync(["pub"], "owner", isPublic: true, null, null);
        await groups.AddAsync(["priv-admin", "priv-toggle", "priv-owned"], "owner", isPublic: false, null, null);
        await admin.JoinGroupAsync("alice", "priv-admin");
        await admin.JoinGroupAsync(maxName, "priv-admin");
        await groups.AddMembersAsync("priv-toggle", ["alice"], allUsers: false);
        await owned.AddMembersAsync(ownerId, "priv-owned", ["alice", maxName]);

        await admin.RenameUserAsync("alice", "alicia");
        await admin.RenameUserAsync(maxName, "max-renamed");
        await admin.AddUsersAsync(["alice", maxName]);
        int newAliceId = await UserIdAsync("alice");
        int newMaxId = await UserIdAsync(maxName);

        // The public group enrolled the new users without touching the renamed members.
        await Assert.That(await RemoteNameAsync("alicia", "pub")).IsEqualTo("alice");
        await Assert.That(await RemoteNameAsync("alice", "pub")).IsEqualTo($"alice-{newAliceId}");
        await Assert.That(await RemoteNameAsync("max-renamed", "pub")).IsEqualTo(maxName);
        string newMaxRemoteName = await RemoteNameAsync(maxName, "pub");
        await Assert.That(newMaxRemoteName.Length).IsEqualTo(ResourceNames.MaxLength);
        await Assert.That(newMaxRemoteName).EndsWith($"-{newMaxId}");

        await admin.JoinGroupAsync("alice", "priv-admin");
        await admin.SetCredentialAsync(maxName, "priv-admin", "aes-256-gcm", "pw");
        await Assert.That(await RemoteNameAsync("alice", "priv-admin")).IsEqualTo($"alice-{newAliceId}");
        await Assert.That(await RemoteNameAsync(maxName, "priv-admin")).IsEqualTo(newMaxRemoteName);

        await Assert.That(await owned.SetVisibilityAsync(ownerId, "priv-toggle", isPublic: true)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await RemoteNameAsync("alicia", "priv-toggle")).IsEqualTo("alice");
        await Assert.That(await RemoteNameAsync("alice", "priv-toggle")).IsEqualTo($"alice-{newAliceId}");

        await Assert.That(await owned.GenerateCredentialsAsync(ownerId, "priv-owned", "aes-256-gcm", ["alice", maxName], allUsers: false, overwriteExisting: true))
            .IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await RemoteNameAsync("alice", "priv-owned")).IsEqualTo($"alice-{newAliceId}");
        await Assert.That(await RemoteNameAsync(maxName, "priv-owned")).IsEqualTo(newMaxRemoteName);
        await Assert.That(await owned.GenerateCredentialsAsync(ownerId, "priv-owned", "aes-256-gcm", ["alice", "nobody"], allUsers: false, overwriteExisting: true))
            .IsEqualTo(OwnedResourceResult.NotFound);
        await Assert.That(await owned.GenerateCredentialsAsync(ownerId, "priv-owned", "aes-256-gcm", null, allUsers: true, overwriteExisting: false))
            .IsEqualTo(OwnedResourceResult.Success);
        await Assert.That((await store.FindMembershipAsync("owner", "priv-owned"))!.Password).IsNotEmpty();

        async Task<int> UserIdAsync(string userName) => (await store.FindUserAsync(userName))!.Id;
        async Task<string> RemoteNameAsync(string userName, string group) => (await store.FindMembershipAsync(userName, group))!.RemoteUserName;
    }
}
