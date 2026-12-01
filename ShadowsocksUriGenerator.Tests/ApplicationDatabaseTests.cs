using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class ApplicationDatabaseTests
{
    [Test]
    public async Task RefusesToStartEmptyDatabaseWhenAnyLegacyDataExists()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var name in new[] { "Users.json", "Nodes.json", "Settings.json", "TelegramBotConfig.json" })
            {
                var path = Path.Combine(root, name);
                await File.WriteAllTextAsync(path, "{}");
                await Assert.That(() => ApplicationDatabase.OpenAsync(root)).Throws<InvalidOperationException>();
                await Assert.That(File.Exists(Path.Combine(root, ApplicationDatabase.DefaultFileName))).IsFalse();
                await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo("{}");
                File.Delete(path);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task CreatesFreshDatabaseAndReopensWithoutTouchingLegacyBackups()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(root);
            await store.ExecuteWriteAsync((snapshot, _) =>
            {
                snapshot.Users.AddUser("alice");
                return Task.FromResult(true);
            });
            await File.WriteAllTextAsync(Path.Combine(root, "Users.json"), "legacy backup");
            var reopened = await ApplicationDatabase.OpenAsync(root);
            using var snapshot = await reopened.LoadAsync();
            await Assert.That(snapshot.Users.UserDict.ContainsKey("alice")).IsTrue();
            await Assert.That(snapshot.Revision).IsEqualTo(1);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(root, "Users.json"))).IsEqualTo("legacy backup");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task RejectsExistingInvalidDatabaseWithoutInitializingIt()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var database = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await File.WriteAllTextAsync(database, "not a database");
            await Assert.That(() => ApplicationDatabase.OpenAsync(root)).Throws<SqliteException>();
            await Assert.That(await File.ReadAllTextAsync(database)).IsEqualTo("not a database");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task FailedImportNeverPublishesInitializedDatabase()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Users.json"), "{}");
            var database = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await Assert.That(() => NewDatabase.CreateAsync(database, async (store, token) =>
            {
                using var snapshot = await store.LoadAsync(token);
                snapshot.Users.Version = -1;
                await store.SaveAsync(snapshot, token);
            })).Throws<InvalidDataException>();
            await Assert.That(File.Exists(database)).IsFalse();
            await Assert.That(Directory.GetFiles(root).Length).IsEqualTo(1);
            await Assert.That(() => ApplicationDatabase.OpenAsync(root)).Throws<InvalidOperationException>();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
