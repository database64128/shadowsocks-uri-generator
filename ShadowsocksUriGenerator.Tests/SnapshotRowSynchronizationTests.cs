using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class SnapshotRowSynchronizationTests
{
    [Test]
    public async Task UpdatingOneUserDoesNotRewriteUnchangedRows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var initial = await store.LoadAsync())
        {
            initial.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
            initial.Users.UserDict.Add("bob", new User { Uuid = "bob-id" });
            initial.Users.UserDict["bob"].Memberships.Add("group", new MemberInfo("method", "password"));
            initial.Nodes.AddGroup("group");
            initial.Nodes.Groups["group"].NodeDict.Add("node", new Node { Host = "example.com", Port = 8388, Tags = ["tag"] });
            await store.SaveAsync(initial);
        }
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER protect_bob_delete BEFORE DELETE ON Users WHEN OLD.Name = 'bob' BEGIN SELECT RAISE(FAIL, 'bob deleted'); END;
                CREATE TRIGGER protect_bob_update BEFORE UPDATE ON Users WHEN OLD.Name = 'bob' BEGIN SELECT RAISE(FAIL, 'bob updated'); END;
                CREATE TRIGGER protect_group_delete BEFORE DELETE ON Groups BEGIN SELECT RAISE(FAIL, 'group deleted'); END;
                CREATE TRIGGER protect_node_update BEFORE UPDATE ON Nodes BEGIN SELECT RAISE(FAIL, 'node updated'); END;
                CREATE TRIGGER protect_membership_delete BEFORE DELETE ON Memberships BEGIN SELECT RAISE(FAIL, 'membership deleted'); END;
                CREATE TRIGGER protect_value_delete BEFORE DELETE ON NodeValues BEGIN SELECT RAISE(FAIL, 'node value deleted'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }
        using (var changed = await store.LoadAsync())
        {
            changed.Users.UserDict["alice"].AddBytesUsed(7);
            await store.SaveAsync(changed);
        }
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Users.UserDict["alice"].BytesUsed).IsEqualTo(7UL);
        await Assert.That(loaded.Users.UserDict["bob"].Memberships["group"].Password).IsEqualTo("password");
        await Assert.That(loaded.Nodes.Groups["group"].NodeDict["node"].Tags).IsEquivalentTo(new[] { "tag" });
    }

    [Test]
    public async Task RenamesAndDeletesWithDependentRecordsRemainAtomic()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var initial = await store.LoadAsync())
        {
            initial.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
            initial.Users.UserDict["alice"].Memberships.Add("old", new MemberInfo("method", "password"));
            initial.Nodes.AddGroup("old", "alice-id");
            initial.Nodes.Groups["old"].NodeDict.Add("node", new Node { OwnerUuid = "alice-id", Host = "example.com", Port = 8388, Tags = ["tag"], IdentityPSKs = ["psk"] });
            await store.SaveAsync(initial);
        }
        using (var changed = await store.LoadAsync())
        {
            var manager = new OwnedResourceManager(changed.Users, changed.Nodes);
            await Assert.That(manager.RenameGroup("alice-id", "old", "new")).IsEqualTo(OwnedResourceResult.Success);
            await store.SaveAsync(changed);
        }
        using (var renamed = await store.LoadAsync())
        {
            await Assert.That(renamed.Nodes.Groups.ContainsKey("old")).IsFalse();
            await Assert.That(renamed.Nodes.Groups["new"].NodeDict["node"].IdentityPSKs).IsEquivalentTo(new[] { "psk" });
            await Assert.That(renamed.Users.UserDict["alice"].Memberships["new"].Password).IsEqualTo("password");
            await Assert.That(new OwnedResourceManager(renamed.Users, renamed.Nodes).DeleteGroup("alice-id", "new")).IsEqualTo(OwnedResourceResult.Success);
            await store.SaveAsync(renamed);
        }
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Nodes.Groups.Count).IsEqualTo(0);
        await Assert.That(loaded.Users.UserDict["alice"].Memberships.Count).IsEqualTo(0);
        await using var db = new StorageContext(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await Assert.That(await db.NodeValues.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Nodes.CountAsync()).IsEqualTo(0);
    }
}
