using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class OwnedResourcePersistenceTests
{
    [Test]
    public async Task ChangesPersistTogetherAndStaleUpdatesAreRejected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using var initial = await store.LoadAsync();
        initial.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        initial.Users.UserDict.Add("bob", new User { Uuid = "bob-id" });
        initial.Nodes.AddGroup("old", "alice-id");
        initial.Users.UserDict["bob"].Memberships.Add("old", new MemberInfo("method", "password"));
        await store.SaveAsync(initial);

        using var first = await store.LoadAsync();
        using var stale = await store.LoadAsync();
        var manager = new OwnedResourceManager(first.Users, first.Nodes);
        await Assert.That(manager.RenameGroup("alice-id", "old", "new")).IsEqualTo(OwnedResourceResult.Success);
        await store.SaveAsync(first);
        var staleManager = new OwnedResourceManager(stale.Users, stale.Nodes);
        await Assert.That(staleManager.DeleteGroup("alice-id", "old")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(() => store.SaveAsync(stale)).Throws<DbUpdateConcurrencyException>();

        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Nodes.Groups.ContainsKey("new")).IsTrue();
        await Assert.That(loaded.Nodes.Groups.ContainsKey("old")).IsFalse();
        await Assert.That(loaded.Users.UserDict["bob"].Memberships["new"].Password).IsEqualTo("password");
        await Assert.That(loaded.Users.UserDict["bob"].Memberships.ContainsKey("old")).IsFalse();
    }

    [Test]
    public async Task StorePersistsSuccessButDoesNotWriteRejectedChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using var initial = await store.LoadAsync();
        initial.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        initial.Users.UserDict.Add("bob", new User { Uuid = "bob-id" });
        await store.SaveAsync(initial);
        var owned = new OwnedResourceStore(store);
        var details = new OwnedNodeDetails("example.com", 8388, null, null, null, null, false, ["tag"], ["psk"]);

        await Assert.That(await owned.CreateGroupAsync("alice-id", "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.CreateNodeAsync("alice-id", "group", "node", details)).IsEqualTo(OwnedResourceResult.Success);
        using var beforeRejected = await store.LoadAsync();
        await Assert.That(await owned.DeleteNodeAsync("bob-id", "group", "node")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(await owned.RenameGroupAsync("bob-id", "group", "new")).IsEqualTo(OwnedResourceResult.Forbidden);
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Revision).IsEqualTo(beforeRejected.Revision);
        await Assert.That(loaded.Nodes.Groups["group"].OwnerUuid).IsEqualTo("alice-id");
        await Assert.That(loaded.Nodes.Groups["group"].NodeDict["node"].IdentityPSKs).IsEquivalentTo(new[] { "psk" });
    }
}
