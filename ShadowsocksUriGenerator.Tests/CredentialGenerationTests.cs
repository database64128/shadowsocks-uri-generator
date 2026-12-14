using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class CredentialGenerationTests
{
    [Test]
    public async Task GeneratedCredentialUsesTheSelectedMethodKeySize()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-secret" });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 2));
            return Task.CompletedTask;
        });
        var groups = new GroupDatabase(store.Options);
        _ = await groups.AddAsync(["team"], null, null, null, null);

        var result = await groups.SetCredentialAsync(
            "team",
            "2022-blake3-aes-128-gcm",
            "",
            ["alice"],
            allUsers: false,
            generate: true,
            overwrite: false);

        await Assert.That(result.Status).IsEqualTo(GroupCredentialBatchStatus.Success);
        await Assert.That(result.Users.Single().Status).IsEqualTo(GroupCredentialUserStatus.Applied);
        string password = (await store.ReadAsync(db => db.Memberships.AsNoTracking().SingleAsync(x => x.UserName == "alice"))).Password;
        await Assert.That(Convert.FromBase64String(password).Length).IsEqualTo(16);
    }
}
