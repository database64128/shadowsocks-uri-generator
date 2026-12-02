using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class TelegramStoreTests
{
    [Test]
    public async Task AssociationsAndOwnershipAreCheckedInsideTheWriteTransaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.AddUser("alice");
            snapshot.Users.UserDict["alice"].DeliverySecret = "Alice-ID";
            snapshot.Users.AddUser("bob");
            snapshot.Users.UserDict["bob"].DeliverySecret = "Bob-ID";
            await store.SaveAsync(snapshot);
        }
        var telegram = new TelegramStore(store);
        await Assert.That(await telegram.LinkAsync(1, "missing")).IsEqualTo(TelegramAssociationResult.UserNotFound);
        await Assert.That(await telegram.LinkAsync(1, "Alice-ID")).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkAsync(1, "Bob-ID")).IsEqualTo(TelegramAssociationResult.AlreadyLinked);
        await Assert.That(await telegram.LinkAsync(2, "Bob-ID")).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.ApplyOwnedAsync(1, (manager, user) => manager.CreateGroup(user, "alpha"))).IsNull();
        var tokens = new ManagementTokenStore(store);
        await Assert.That(await tokens.SetTelegramApprovalAsync(1, "alice", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.SetTelegramApprovalAsync(2, "bob", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await telegram.ApplyOwnedAsync(1, (manager, user) => manager.CreateGroup(user, "alpha"))).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await telegram.ApplyOwnedAsync(2, (manager, user) => manager.DeleteGroup(user, "alpha"))).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(await telegram.UnlinkAsync(1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.ApplyOwnedAsync(1, (manager, user) => manager.DeleteGroup(user, "alpha"))).IsNull();
        await Assert.That(await telegram.UnlinkAsync(1)).IsEqualTo(TelegramAssociationResult.NotLinked);
        using var saved = await store.LoadAsync();
        await Assert.That(saved.Nodes.Groups["alpha"].OwnerId).IsEqualTo(1);
        await Assert.That(saved.Bot!.ChatAssociations[2]).IsEqualTo(2);
        await Assert.That(saved.Bot.ChatAssociations.ContainsKey(1)).IsFalse();
    }

    [Test]
    public async Task DisabledAssociationsCannotBeChanged()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.AddUser("alice");
            snapshot.Users.UserDict["alice"].DeliverySecret = "alice-id";
            snapshot.Bot = new BotData { AllowChatAssociation = false, ChatAssociations = { [1] = 1 } };
            await store.SaveAsync(snapshot);
        }
        var telegram = new TelegramStore(store);
        await Assert.That(await telegram.LinkAsync(2, "alice-id")).IsEqualTo(TelegramAssociationResult.Disabled);
        await Assert.That(await telegram.UnlinkAsync(1)).IsEqualTo(TelegramAssociationResult.Disabled);
        using var saved = await store.LoadAsync();
        await Assert.That(saved.Bot!.ChatAssociations.Count).IsEqualTo(1);
    }
}
