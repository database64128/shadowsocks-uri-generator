using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class GroupVisibilityStorageTests
{
    [Test]
    public async Task SavingAPublicGroupMaterializesMembershipsForAllUsers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.UserDict.Add("alice", new User { DeliverySecret = "alice-id" });
            snapshot.Nodes.AddGroup("public");
            snapshot.Nodes.Groups["public"].IsPublic = true;
            await store.SaveAsync(snapshot);
        }

        using (var snapshot = await store.LoadAsync())
        {
            await Assert.That(snapshot.Users.UserDict["alice"].Memberships.ContainsKey("public")).IsTrue();
            await Assert.That(snapshot.Users.UserDict["alice"].Memberships["public"].HasCredential).IsFalse();
            snapshot.Users.UserDict.Add("bob", new User { DeliverySecret = "bob-id" });
            await store.SaveAsync(snapshot);
        }

        using (var snapshot = await store.LoadAsync())
        {
            await Assert.That(snapshot.Nodes.Groups["public"].IsPublic).IsTrue();
            await Assert.That(snapshot.Users.UserDict["bob"].Memberships.ContainsKey("public")).IsTrue();
        }
    }

    [Test]
    public async Task RedeemingRegistrationAddsNewUserToPublicGroups()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Nodes.AddGroup("public");
            snapshot.Nodes.Groups["public"].IsPublic = true;
            await store.SaveAsync(snapshot);
        }

        var registrations = new RegistrationTokenStore(store.Options);
        var issued = await registrations.IssueRegistrationAsync();
        var result = await registrations.RedeemRegistrationAsync(issued.Token, "new-user");
        await Assert.That(result.Status).IsEqualTo(RegistrationTokenStatus.Success);

        using (var snapshot = await store.LoadAsync())
        {
            await Assert.That(snapshot.Users.UserDict["new-user"].Memberships.ContainsKey("public")).IsTrue();
            await Assert.That(snapshot.Users.UserDict["new-user"].Memberships["public"].HasCredential).IsFalse();
        }
    }

    [Test]
    public async Task SchemaUpgradeInfersLegacyVisibilityFromExistingMemberships()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.UserDict.Add("alice", new User { DeliverySecret = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new User { DeliverySecret = "bob-id" });
            snapshot.Nodes.AddGroup("legacy-public");
            snapshot.Nodes.AddGroup("legacy-private");
            snapshot.Users.UserDict["alice"].Memberships.Add("legacy-public", new MemberInfo("aes-256-gcm", "password"));
            snapshot.Users.UserDict["bob"].Memberships.Add("legacy-public", new MemberInfo());
            snapshot.Users.UserDict["alice"].Memberships.Add("legacy-private", new MemberInfo());
            await store.SaveAsync(snapshot);
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                ALTER TABLE Groups DROP COLUMN IsPublic;
                UPDATE Revisions SET SchemaVersion = 5 WHERE Id = 1;
                """;
            await command.ExecuteNonQueryAsync();
        }

        await store.InitializeAsync();

        using (var snapshot = await store.LoadAsync())
        {
            await Assert.That(snapshot.Nodes.Groups["legacy-public"].IsPublic).IsTrue();
            await Assert.That(snapshot.Nodes.Groups["legacy-private"].IsPublic).IsFalse();
            await Assert.That(snapshot.Users.UserDict["alice"].Memberships["legacy-public"].Password).IsEqualTo("password");
        }

        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id = 1";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(SnapshotStore.CurrentSchemaVersion);
        }
    }
}
