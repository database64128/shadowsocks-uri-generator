using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class TelegramStoreTests
{
    [Test]
    public async Task AssociationsAndOwnershipAreCheckedInsideTheWriteTransaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "Alice-ID" },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "Bob-ID" });
            return Task.CompletedTask;
        });
        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 999)).IsEqualTo(TelegramAssociationResult.UserNotFound);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 2)).IsEqualTo(TelegramAssociationResult.AlreadyLinked);
        await Assert.That(await telegram.LinkByUserIdAsync(2, 2)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That((await telegram.GetLinkedUserAsync(1)).Value!.Name).IsEqualTo("alice");
        await Assert.That((await telegram.ListAssociationsAsync()).Count).IsEqualTo(2);
        await Assert.That(await telegram.UnlinkAsync(1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.UnlinkAsync(1)).IsEqualTo(TelegramAssociationResult.NotLinked);
        await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 2))).UserId).IsEqualTo(2);
        await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().AnyAsync(x => x.TelegramUserId == 1))).IsFalse();
    }
}
