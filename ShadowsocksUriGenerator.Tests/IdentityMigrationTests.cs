using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;
using System.Buffers.Text;

namespace ShadowsocksUriGenerator.Tests;

public class IdentityMigrationTests
{
    private static async Task CreateV2Async(SqliteConnection connection, string secondSecret = "second-secret", string owner = "legacy-secret")
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE Revisions (Id INTEGER PRIMARY KEY, SchemaVersion INTEGER NOT NULL, Revision INTEGER NOT NULL);
            INSERT INTO Revisions VALUES (1, 2, 0);
            CREATE TABLE Settings (
                Id INTEGER NOT NULL PRIMARY KEY,
                UserDataUsageDefaultSortBy INTEGER NOT NULL,
                GroupDataUsageDefaultSortBy INTEGER NOT NULL,
                OnlineConfigSortByName INTEGER NOT NULL,
                OnlineConfigDeliverByGroup INTEGER NOT NULL,
                OnlineConfigCleanOnUserRemoval INTEGER NOT NULL,
                OnlineConfigOutputDirectory TEXT NOT NULL,
                OnlineConfigDeliveryRootUri TEXT NOT NULL,
                OutlineServerApplyDefaultUserOnAssociation INTEGER NOT NULL,
                OutlineServerApplyDataLimitOnAssociation INTEGER NOT NULL,
                OutlineServerGlobalDefaultUser TEXT NOT NULL,
                ApiRequestConcurrency INTEGER NOT NULL,
                ApiServerBaseUrl TEXT NOT NULL,
                ApiServerSecretPath TEXT NOT NULL,
                ServiceRunIntervalSecs INTEGER NOT NULL,
                ServicePullFromServers INTEGER NOT NULL,
                ServiceDeployToServers INTEGER NOT NULL,
                ServiceGenerateOnlineConfig INTEGER NOT NULL,
                ServiceRegenerateOnlineConfig INTEGER NOT NULL
            );
            INSERT INTO Settings VALUES (1, 0, 0, 0, 1, 1, 'legacy-static', 'https://legacy.example', 1, 1, '', 32, 'https://api.example', 'secret', 900, 1, 0, 1, 0);
            CREATE TABLE Users (Name TEXT PRIMARY KEY NOT NULL, Uuid TEXT NOT NULL, DataLimitInBytes TEXT NOT NULL, PerGroupDataLimitInBytes TEXT NOT NULL, BytesUsed TEXT NOT NULL);
            CREATE INDEX IX_Users_Uuid ON Users(Uuid);
            INSERT INTO Users VALUES ('alice', 'legacy-secret', '0', '0', '0');
            CREATE TABLE Memberships (UserName TEXT NOT NULL, GroupName TEXT NOT NULL, Method TEXT NOT NULL, Password TEXT NOT NULL, DataLimitInBytes TEXT NOT NULL, BytesUsed TEXT NOT NULL, BytesRemaining TEXT NOT NULL, PRIMARY KEY(UserName, GroupName));
            CREATE TABLE Groups (
                Name TEXT PRIMARY KEY,
                OwnerUuid TEXT,
                DataLimitInBytes TEXT NOT NULL DEFAULT '0',
                PerUserDataLimitInBytes TEXT NOT NULL DEFAULT '0',
                BytesUsed TEXT NOT NULL DEFAULT '0',
                OutlineApiUrl TEXT NULL,
                OutlineCertSha256 TEXT NULL,
                HasOutlineServerInfo INTEGER NOT NULL DEFAULT 0,
                OutlineName TEXT NULL,
                OutlineServerId TEXT NULL,
                OutlineMetricsEnabled INTEGER NOT NULL DEFAULT 0,
                OutlineCreatedTimestamp TEXT NOT NULL DEFAULT '',
                OutlineVersion TEXT NULL,
                OutlineAccessKeyDataLimit TEXT NULL,
                OutlinePortForNewAccessKeys INTEGER NOT NULL DEFAULT 0,
                OutlineHostnameForAccessKeys TEXT NULL,
                HasOutlineAccessKeys INTEGER NOT NULL DEFAULT 0,
                HasOutlineDataUsage INTEGER NOT NULL DEFAULT 0,
                SsmBaseUri TEXT NULL,
                SsmServerMethod TEXT NULL,
                SsmServerName TEXT NULL,
                SsmApiVersion TEXT NULL
            );
            CREATE TABLE Nodes (
                GroupName TEXT NOT NULL,
                Name TEXT NOT NULL,
                Uuid TEXT NOT NULL DEFAULT '',
                Host TEXT NOT NULL DEFAULT '',
                Port INTEGER NOT NULL DEFAULT 0,
                Plugin TEXT NULL,
                PluginVersion TEXT NULL,
                PluginOpts TEXT NULL,
                PluginArguments TEXT NULL,
                Deactivated INTEGER NOT NULL DEFAULT 0,
                OwnerUuid TEXT NULL,
                PRIMARY KEY(GroupName, Name)
            );
            CREATE TABLE BotAssociations (TelegramUserId INTEGER PRIMARY KEY, UserUuid TEXT NOT NULL);
            CREATE TABLE TelegramApprovals (TelegramUserId INTEGER PRIMARY KEY, UserUuid TEXT NOT NULL);
            CREATE TABLE ManagementTokens (UserUuid TEXT NOT NULL, Name TEXT NOT NULL, Hash TEXT NOT NULL, PRIMARY KEY(UserUuid, Name));
            INSERT INTO BotAssociations VALUES (42, 'legacy-secret');
            INSERT INTO TelegramApprovals VALUES (42, 'legacy-secret');
            INSERT INTO ManagementTokens VALUES ('legacy-secret', 'phone', 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa');
            """;
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO Users VALUES ('bob', $secret, '0', '0', '0'); INSERT INTO Groups (Name, OwnerUuid) VALUES ('alpha', $owner); INSERT INTO Nodes (GroupName, Name, OwnerUuid) VALUES ('alpha', 'node', $owner);";
        command.Parameters.AddWithValue("$secret", secondSecret);
        command.Parameters.AddWithValue("$owner", owner);
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    public async Task UpgradePreservesSecretsAndReferencesAndAllowsNewUsers()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await CreateV2Async(connection);
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.UpgradeAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DeliverySecret FROM Users WHERE Name='alice'";
        await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo("legacy-secret");
        command.CommandText = "SELECT OwnerUserId FROM Groups WHERE Name='alpha'";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        command.CommandText = "SELECT OwnerUserId FROM Nodes WHERE Name='node'";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        command.CommandText = "SELECT ApiRequestConcurrency, ApiServerBaseUrl FROM Settings WHERE Id=1";
        await using (var settings = await command.ExecuteReaderAsync())
        {
            await settings.ReadAsync();
            await Assert.That(settings.GetInt32(0)).IsEqualTo(32);
            await Assert.That(settings.GetString(1)).IsEqualTo("https://api.example/secret");
        }
        foreach (var column in new[]
        {
            "OnlineConfigSortByName", "OnlineConfigDeliverByGroup", "OnlineConfigCleanOnUserRemoval", "OnlineConfigOutputDirectory",
            "OnlineConfigDeliveryRootUri", "ServiceGenerateOnlineConfig", "ServiceRegenerateOnlineConfig",
        })
        {
            command.CommandText = "PRAGMA table_info(Settings)";
            await using var columns = await command.ExecuteReaderAsync();
            bool found = false;
            while (await columns.ReadAsync())
                found |= string.Equals(columns.GetString(1), column, StringComparison.OrdinalIgnoreCase);
            await Assert.That(found).IsFalse();
        }
        foreach (var table in new[] { "BotAssociations", "ManagementTokens" })
        {
            command.CommandText = $"SELECT UserId FROM {table}";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        }
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='TelegramApprovals'";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(0);
        command.CommandText = "INSERT INTO Users (Name, Id, DeliverySecret, DataLimitInBytes, PerGroupDataLimitInBytes) VALUES ('new', 3, 'new-secret', 0, 0)";
        await command.ExecuteNonQueryAsync();
    }

    [Test]
    [Arguments("legacy-secret", "legacy-secret")]
    [Arguments("second-secret", "missing-secret")]
    public async Task UpgradeRejectsAmbiguousOrOrphanedReferencesWithoutExposingSecrets(string secondSecret, string owner)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await CreateV2Async(connection, secondSecret, owner);
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        try
        {
            await store.UpgradeAsync();
            throw new Exception("Expected migration to fail.");
        }
        catch (InvalidDataException ex)
        {
            await Assert.That(ex.Message.Contains("legacy-secret", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(ex.Message.Contains("missing-secret", StringComparison.OrdinalIgnoreCase)).IsFalse();
        }
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(2);
    }

    [Test]
    public async Task UpgradeAllowsUnreferencedCaseDistinctSecrets()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await CreateV2Async(connection, "LEGACY-SECRET");
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Groups SET OwnerUuid=NULL; UPDATE Nodes SET OwnerUuid=NULL; DELETE FROM BotAssociations; DELETE FROM TelegramApprovals; DELETE FROM ManagementTokens";
            await command.ExecuteNonQueryAsync();
        }
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.UpgradeAsync();
        await using var verify = connection.CreateCommand();
        verify.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await verify.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        verify.CommandText = "SELECT COUNT(DISTINCT Id) FROM Users WHERE DeliverySecret IN ('legacy-secret', 'LEGACY-SECRET')";
        await Assert.That(Convert.ToInt32(await verify.ExecuteScalarAsync())).IsEqualTo(2);
    }

    [Test]
    public async Task NewSecretsRemainDistinctAndDeletedUserIdsCanBeReused()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var admin = new AdminDatabase(store.Options);
        await admin.AddUsersAsync(["alice", "bob"]);
        var beforeAlice = await store.FindUserAsync("alice");
        var beforeBob = await store.FindUserAsync("bob");
        string secret = beforeAlice!.DeliverySecret;
        await Assert.That(secret.Length).IsEqualTo(43);
        await Assert.That(Base64Url.DecodeFromChars(secret).Length).IsEqualTo(32);
        await Assert.That(secret).IsNotEqualTo(beforeBob!.DeliverySecret);
        await admin.RemoveUsersAsync(["bob"]);
        await admin.AddUsersAsync(["charlie"]);
        var afterAlice = await store.FindUserAsync("alice");
        var charlie = await store.FindUserAsync("charlie");
        await Assert.That(afterAlice!.Id).IsEqualTo(beforeAlice.Id);
        await Assert.That(afterAlice.DeliverySecret).IsEqualTo(secret);
        await Assert.That(charlie!.Id).IsEqualTo(beforeBob.Id);
        await Assert.That(charlie.DeliverySecret).IsNotEqualTo(beforeBob.DeliverySecret);
    }

    [Test]
    public async Task RotationInvalidatesOldSecretWithoutChangingOwnership()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var admin = new AdminDatabase(store.Options);
        await admin.AddUsersAsync(["alice"]);
        var before = await store.FindUserAsync("alice");
        await store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Name = "alpha", OwnerUserId = before!.Id });
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = before.Id });
            return Task.CompletedTask;
        });
        string oldSecret = before!.DeliverySecret;
        string replacement = Guid.NewGuid().ToString("N");
        await store.ExecuteAsync(db => db.Users.Where(x => x.Name == "alice")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeliverySecret, replacement)));
        await Assert.That(replacement).IsNotEqualTo(oldSecret);
        var after = await store.FindUserAsync("alice");
        await Assert.That(after!.Id).IsEqualTo(before.Id);
        await Assert.That(after.DeliverySecret).IsEqualTo(replacement);
        await Assert.That(await store.ReadAsync(db => db.Users.AsNoTracking().AnyAsync(x => x.DeliverySecret == oldSecret))).IsFalse();
        await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(before.Id);
        await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 42))).UserId).IsEqualTo(before.Id);
    }

    [Test]
    public async Task VersionOneUpgradesThroughCurrentSchema()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        await CreateV2Async(connection);
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "DROP TABLE ManagementTokens; DROP TABLE TelegramApprovals; UPDATE Revisions SET SchemaVersion=1";
            await command.ExecuteNonQueryAsync();
        }
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.UpgradeAsync();
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await read.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        read.CommandText = "SELECT UserId FROM BotAssociations WHERE TelegramUserId=42";
        await Assert.That(Convert.ToInt32(await read.ExecuteScalarAsync())).IsEqualTo(1);
    }
}
