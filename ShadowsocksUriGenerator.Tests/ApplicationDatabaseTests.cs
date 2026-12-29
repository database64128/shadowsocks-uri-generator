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
            TestDirectory.Delete(root, recursive: true);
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
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            await File.WriteAllTextAsync(Path.Combine(root, "Users.json"), "legacy backup");
            var reopened = await ApplicationDatabase.OpenAsync(root);
            await Assert.That(await reopened.FindUserAsync("alice")).IsNotNull();
            await Assert.That(await reopened.GetRevisionAsync()).IsEqualTo(1);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(root, "Users.json"))).IsEqualTo("legacy backup");
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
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
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task OpensConfiguredDatabasePathBesideLegacyDataDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-path-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var databaseDirectory = Path.Combine(root, "db");
            Directory.CreateDirectory(databaseDirectory);
            var path = Path.Combine(databaseDirectory, "custom.db");

            var store = await ApplicationDatabase.OpenAsync(path, root);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);

            await Assert.That(File.Exists(path)).IsTrue();
            await Assert.That(await store.FindUserAsync("alice")).IsNotNull();
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task OpenConnectionStringResolvesRelativePathsEnforcesWalAndGuardsLegacyJson()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-connstr-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var subDir = Path.Combine(root, "nested");
            Directory.CreateDirectory(subDir);
            var legacyFile = Path.Combine(subDir, "Users.json");
            await File.WriteAllTextAsync(legacyFile, "{}");

            // Refuses to create a new empty DB when legacy JSON sits in the resolved directory.
            await Assert.That(() => ApplicationDatabase.OpenConnectionStringAsync("Data Source=nested/custom.db", root))
                .Throws<InvalidOperationException>();
            await Assert.That(File.Exists(Path.Combine(subDir, "custom.db"))).IsFalse();
            File.Delete(legacyFile);

            using var store = await ApplicationDatabase.OpenConnectionStringAsync("Data Source=nested/custom.db;Default Timeout=45", root);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            await Assert.That(File.Exists(Path.Combine(subDir, "custom.db"))).IsTrue();
            await Assert.That(await store.FindUserAsync("alice")).IsNotNull();

            // Null or whitespace uses default data.db under contentRoot.
            using var defaultStore = await ApplicationDatabase.OpenConnectionStringAsync(null, root);
            await Assert.That(File.Exists(Path.Combine(root, ApplicationDatabase.DefaultFileName))).IsTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task OpenConnectionStringRejectsLegacyDatabasePathAndHonorsExplicitReadWriteMode()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-mode-guard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            // Legacy Storage:DatabasePath must be rejected even when ConnectionStrings:Storage is also present.
            var exDefault = await Assert.That(() => ApplicationDatabase.OpenConnectionStringAsync(
                null,
                root,
                legacyDatabasePath: "legacy/data.db")).Throws<InvalidOperationException>();
            await Assert.That(exDefault!.Message).Contains("Storage:DatabasePath");
            await Assert.That(exDefault.Message).Contains("ConnectionStrings:Storage");

            var exBoth = await Assert.That(() => ApplicationDatabase.OpenConnectionStringAsync(
                "Data Source=modern.db",
                root,
                legacyDatabasePath: "legacy/data.db")).Throws<InvalidOperationException>();
            await Assert.That(exBoth!.Message).Contains("Storage:DatabasePath");
            await Assert.That(Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length).IsEqualTo(0);

            // Explicit Mode=ReadWrite refuses to create a missing database file.
            var exMissingRw = await Assert.That(() => ApplicationDatabase.OpenConnectionStringAsync(
                "Data Source=missing.db;Mode=ReadWrite",
                root)).Throws<InvalidOperationException>();
            await Assert.That(exMissingRw!.Message).Contains("Mode=ReadWrite");
            await Assert.That(File.Exists(Path.Combine(root, "missing.db"))).IsFalse();

            // Explicit Mode=ReadWriteCreate creates the database; subsequent Mode=ReadWrite opens it cleanly.
            using (var created = await ApplicationDatabase.OpenConnectionStringAsync(
                "Data Source=explicit.db;Mode=ReadWriteCreate",
                root))
            {
                await new AdminDatabase(created.Options).AddUsersAsync(["alice"]);
            }
            SqliteConnection.ClearAllPools();

            using (var reopened = await ApplicationDatabase.OpenConnectionStringAsync(
                "Data Source=explicit.db;Mode=ReadWrite",
                root))
            {
                await Assert.That(await reopened.FindUserAsync("alice")).IsNotNull();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    [Arguments("Pooling=True")]
    [Arguments("Data Source=")]
    [Arguments("Data Source=   ")]
    [Arguments("Data Source=:memory:")]
    [Arguments("Data Source=data.db;Mode=Memory")]
    [Arguments("Data Source=data.db;Mode=ReadOnly")]
    [Arguments("Data Source=file:data.db")]
    [Arguments("Data Source=file::memory:?cache=shared")]
    [Arguments("not a valid connection string")]
    public async Task OpenConnectionStringRejectsUnsupportedOrInvalidConnectionStrings(string invalidConnectionString)
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-bad-cs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await Assert.That(() => ApplicationDatabase.OpenConnectionStringAsync(invalidConnectionString, root))
                .Throws<InvalidOperationException>();
            await Assert.That(Directory.GetFiles(root).Length).IsEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task NewAndExistingDatabasesUseWalAndPreserveData()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-wal-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await NewDatabase.CreateAsync(path, async (store, token) =>
            {
                await new AdminDatabase(store.Options).AddUsersAsync(["imported"], token);
            });
            await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode";
                await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo("wal");
                command.CommandText = "PRAGMA journal_mode=DELETE";
                await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo("delete");
            }
            var reopened = await ApplicationDatabase.OpenAsync(root);
            await Assert.That(await reopened.FindUserAsync("imported")).IsNotNull();
            await using var verify = new SqliteConnection($"Data Source={path};Pooling=False");
            await verify.OpenAsync();
            await using var mode = verify.CreateCommand();
            mode.CommandText = "PRAGMA journal_mode";
            await Assert.That((string)(await mode.ExecuteScalarAsync())!).IsEqualTo("wal");
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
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
            await Assert.That(() => NewDatabase.CreateAsync(database, (_, _) =>
                throw new InvalidDataException("invalid import"))).Throws<InvalidDataException>();
            await Assert.That(File.Exists(database)).IsFalse();
            await Assert.That(Directory.GetFiles(root).Length).IsEqualTo(1);
            await Assert.That(() => ApplicationDatabase.OpenAsync(root)).Throws<InvalidOperationException>();
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task UserRenameUpdatesUsageNamesButKeepsRemoteNames()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(root);
            var admin = new AdminDatabase(store.Options);
            await admin.AddUsersAsync(["alice", "bob"]);
            var alice = await store.FindUserAsync("alice");
            int groupId = 0;
            long sampleId = 0;
            await store.WriteAsync(async db =>
            {
                var group = new GroupRecord { Name = "group", IsPublic = true };
                db.Groups.Add(group);
                await db.SaveChangesAsync();
                groupId = group.Id;
                db.Memberships.Add(new MembershipRecord { UserId = alice!.Id, GroupId = group.Id, RemoteUserName = "alice" });
                db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = group.Id, Position = 0, Name = "alice", Id = "key" });
                var sample = new SsmTrafficSampleRecord { GroupId = group.Id };
                db.SsmTrafficSamples.Add(sample);
                await db.SaveChangesAsync();
                sampleId = sample.Id;
                db.SsmUserTrafficSamples.Add(new SsmUserTrafficSampleRecord
                {
                    SampleId = sample.Id,
                    UserId = alice!.Id,
                });
                db.SsmUserTrafficSamples.Add(new SsmUserTrafficSampleRecord
                {
                    SampleId = sample.Id,
                    UserName = "alice",
                });
            });

            await Assert.That((await admin.RenameUserAsync("alice", "alicia")).Changed).IsTrue();
            var traffic = await new TrafficDatabase(store.Options).GetSsmGroupAsync("group", TrafficRange.All);
            await Assert.That(traffic!.Users.Single(x => x.UserId == alice!.Id).UserName).IsEqualTo("alicia");
            await Assert.That(traffic.Users.Single(x => x.UserId is null).UserName).IsEqualTo("alice");
            await Assert.That(await store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking()
                .Where(x => x.SampleId == sampleId && x.UserId == alice!.Id)
                .Select(x => x.UserName).SingleAsync())).IsNull();
            await Assert.That(await store.ReadAsync(db => db.OutlineKeys.AsNoTracking()
                .Where(x => x.GroupId == groupId).Select(x => x.Name).SingleAsync())).IsEqualTo("alice");
            await Assert.That((await store.FindMembershipAsync("alicia", "group"))!.RemoteUserName).IsEqualTo("alice");
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task OwnedUserRenameKeepsRemoteNamesAndEnforcesValidation()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-owned-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(root);
            var admin = new AdminDatabase(store.Options);
            await admin.AddUsersAsync(["alice", "bob"]);
            var alice = await store.FindUserAsync("alice");
            int groupId = 0;
            await store.WriteAsync(async db =>
            {
                var group = new GroupRecord { Name = "group", OwnerUserId = alice!.Id, IsPublic = true };
                db.Groups.Add(group);
                await db.SaveChangesAsync();
                groupId = group.Id;
                db.Memberships.Add(new MembershipRecord { UserId = alice.Id, GroupId = group.Id, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "secret" });
                db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = group.Id, Position = 0, Name = "alice", Id = "key" });
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 1001, UserId = alice.Id });
                var (_, hash) = ManagementToken.Generate();
                db.ManagementTokens.Add(new ManagementTokenRecord { UserId = alice.Id, Name = "cli", Hash = hash });
                var sample = new SsmTrafficSampleRecord { GroupId = group.Id };
                db.SsmTrafficSamples.Add(sample);
                await db.SaveChangesAsync();
                db.SsmUserTrafficSamples.AddRange(
                    new SsmUserTrafficSampleRecord { SampleId = sample.Id, UserId = alice.Id },
                    new SsmUserTrafficSampleRecord { SampleId = sample.Id, UserName = "alice" });
            });

            var owned = new OwnedResourceDatabase(store.Options);
            long initialRevision = await store.ReadAsync(db => db.Revisions.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Revision).SingleAsync());

            foreach (var invalid in new[] { "", "   ", ".", "..", "a/b", @"a\b", "bad\0name", new string('x', 129) })
                await Assert.That(await owned.RenameUserAsync(alice!.Id, invalid)).IsEqualTo(OwnedResourceResult.InvalidInput);

            await Assert.That(await owned.RenameUserAsync(999_999, "nobody")).IsEqualTo(OwnedResourceResult.UserNotFound);
            await Assert.That(await owned.RenameUserAsync(alice!.Id, "bob")).IsEqualTo(OwnedResourceResult.Conflict);
            await Assert.That(await owned.RenameUserAsync(alice.Id, "alice")).IsEqualTo(OwnedResourceResult.Conflict);
            await Assert.That(await store.ReadAsync(db => db.Revisions.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Revision).SingleAsync())).IsEqualTo(initialRevision);

            await Assert.That(await owned.RenameUserAsync(alice.Id, "alicia")).IsEqualTo(OwnedResourceResult.Success);
            await Assert.That(await store.ReadAsync(db => db.Revisions.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Revision).SingleAsync())).IsEqualTo(initialRevision + 1);
            await Assert.That(await store.FindUserAsync("alice")).IsNull();
            var renamed = await store.FindUserAsync("alicia");
            await Assert.That(renamed).IsNotNull();
            await Assert.That(renamed!.Id).IsEqualTo(alice.Id);
            await Assert.That(renamed.DeliverySecret).IsEqualTo(alice.DeliverySecret);
            await Assert.That((await owned.ResolveTelegramAsync(1001))!.Name).IsEqualTo("alicia");
            await Assert.That((await owned.ListGroupsAsync(alice.Id)).Single().Id).IsEqualTo(groupId);
            var membership = await store.FindMembershipAsync("alicia", "group");
            await Assert.That(membership).IsNotNull();
            await Assert.That(membership!.RemoteUserName).IsEqualTo("alice");
            await Assert.That(await store.ReadAsync(db => db.OutlineKeys.AsNoTracking()
                .Where(x => x.GroupId == groupId).Select(x => x.Name).SingleAsync())).IsEqualTo("alice");

            var traffic = await new TrafficDatabase(store.Options).GetSsmGroupAsync("group", TrafficRange.All);
            await Assert.That(traffic!.Users.Single(x => x.UserId == alice.Id).UserName).IsEqualTo("alicia");
            await Assert.That(traffic.Users.Single(x => x.UserId is null).UserName).IsEqualTo("alice");
        }
        finally
        {
            TestDirectory.Delete(root, recursive: true);
        }
    }
}
