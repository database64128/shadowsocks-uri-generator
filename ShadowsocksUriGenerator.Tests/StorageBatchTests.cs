using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class StorageBatchTests
{
    [Test]
    public async Task UserAddRejectsDuplicateNamesWithinOneBatch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        var results = await new AdminDatabase(store.Options).AddUsersAsync(["beta", "beta"]);

        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Changed).IsTrue();
        await Assert.That(results[1].Changed).IsFalse();
        await Assert.That(results[1].Error).IsEqualTo("already exists");
        await Assert.That(await store.ReadAsync(db => db.Users.AsNoTracking().CountAsync(x => x.Name == "beta"))).IsEqualTo(1);
    }

    [Test]
    public async Task PublicGroupMembershipMaterializedForAdminAddedUser()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var groups = new GroupDatabase(store.Options);
        await groups.AddAsync(["public"], null, true, null, null);

        var results = await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);

        await Assert.That(results.Single().Changed).IsTrue();
        var alice = await store.FindUserAsync("alice");
        await Assert.That(await store.ReadAsync(db => db.Memberships.AsNoTracking()
            .CountAsync(x => x.UserId == alice!.Id && x.GroupId == 1))).IsEqualTo(1);
    }

    [Test]
    public async Task GroupAddRejectsDuplicateNamesWithinOneBatch()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        var results = await new GroupDatabase(store.Options).AddAsync(["blue", "blue"], null, null, null, null);

        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Added).IsTrue();
        await Assert.That(results[1].Added).IsFalse();
        await Assert.That(await store.ReadAsync(db => db.Groups.AsNoTracking().CountAsync(x => x.Name == "blue"))).IsEqualTo(1);
    }
}
