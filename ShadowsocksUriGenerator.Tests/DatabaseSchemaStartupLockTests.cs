using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class DatabaseSchemaStartupLockTests
{
    private static string NewDirectory()
    {
        var root = Path.Combine(Environment.CurrentDirectory, $"schema-startup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ConnectionString(string path) => new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
        ForeignKeys = true,
        DefaultTimeout = 5,
    }.ToString();

    private static StorageDatabase Store(string path) => new(new DbContextOptionsBuilder<StorageContext>().UseSqlite(ConnectionString(path)).Options);

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CreateLegacyAsync(string path, int version)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False;Foreign Keys=True");
        await connection.OpenAsync();
        await ExecuteAsync(connection, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE Revisions (Id INTEGER PRIMARY KEY, SchemaVersion INTEGER NOT NULL, Revision INTEGER NOT NULL);
            INSERT INTO Revisions VALUES (1, 2, 0);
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
            INSERT INTO BotAssociations VALUES (42, 'legacy-secret');
            CREATE TABLE TelegramApprovals (TelegramUserId INTEGER PRIMARY KEY, UserUuid TEXT NOT NULL);
            CREATE TABLE ManagementTokens (UserUuid TEXT NOT NULL, Name TEXT NOT NULL, Hash TEXT NOT NULL, PRIMARY KEY(UserUuid, Name));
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
            """);
        if (version == 1)
            await ExecuteAsync(connection, "DROP TABLE ManagementTokens; DROP TABLE TelegramApprovals; UPDATE Revisions SET SchemaVersion=1;");
    }

    private static async Task CreateV3Async(string root)
    {
        var store = await ApplicationDatabase.OpenAsync(root);
        await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
        await store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.ApiServerBaseUrl, "https://example.test")));
        await new RegistrationTokenStore(store.Options).IssueRegistrationAsync();
        await using var connection = new SqliteConnection(ConnectionString(Path.Combine(root, ApplicationDatabase.DefaultFileName)));
        await connection.OpenAsync();
        await ExecuteAsync(connection, $"""
            {TestDatabase.RecreateV14NodesSql}
            DROP TRIGGER IF EXISTS TR_Users_PreserveTrafficUserName;
            DROP TABLE SsmUserTrafficSamples;
            DROP TABLE SsmTrafficSamples;
            CREATE TABLE Settings_v3 (
                Id INTEGER NOT NULL CONSTRAINT PK_Settings PRIMARY KEY,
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
            INSERT INTO Settings_v3
                SELECT Id, 0, 0, 1, 1, 1, 'old', 'https://old.example',
                    1, 1, '',
                    ApiRequestConcurrency, ApiServerBaseUrl, 'secret', 123, 1,
                    0, 1, 1 FROM Settings;
            DROP TABLE Settings;
            ALTER TABLE Settings_v3 RENAME TO Settings;
            ALTER TABLE Groups DROP COLUMN IsPublic;
            UPDATE Revisions SET SchemaVersion=3 WHERE Id=1;
            """);
    }

    [Test]
    public async Task CurrentDatabaseOpensWhileAnotherConnectionIsWriting()
    {
        var root = NewDirectory();
        try
        {
            await ApplicationDatabase.OpenAsync(root);
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await using var writer = new SqliteConnection(ConnectionString(path));
            await writer.OpenAsync();
            await using var transaction = writer.BeginTransaction();
            await ExecuteAsync(writer, "UPDATE Revisions SET Revision=42 WHERE Id=1", transaction);
            var opening = Task.Run(() => ApplicationDatabase.OpenAsync(root));
            using var timeout = new CancellationTokenSource();
            var completed = await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(2), timeout.Token)) == opening;
            timeout.Cancel();
            await transaction.RollbackAsync();
            var opened = await opening;
            await Assert.That(completed).IsTrue();
            await Assert.That(await opened.GetRevisionAsync()).IsEqualTo(0);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task ConcurrentLegacyUpgradesRecheckVersionAfterWriterLock(int version)
    {
        var root = NewDirectory();
        try
        {
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await CreateLegacyAsync(path, version);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var upgrades = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                await Store(path).UpgradeAsync();
            })).ToArray();
            gate.SetResult();
            await Task.WhenAll(upgrades);
            await using var connection = new SqliteConnection(ConnectionString(path));
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            command.CommandText = "SELECT UserId FROM BotAssociations WHERE TelegramUserId=42";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
            command.CommandText = "SELECT DeliverySecret FROM Users WHERE Name='alice'";
            await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo("legacy-secret");
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='bearer_tokens'";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task V3DatabaseMigratesAndPreservesApplicationAndBearerData()
    {
        var root = NewDirectory();
        try
        {
            await CreateV3Async(root);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var openings = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                return await ApplicationDatabase.OpenAsync(root);
            })).ToArray();
            gate.SetResult();
            var stores = await Task.WhenAll(openings);
            await Assert.That(await stores[0].FindUserAsync("alice")).IsNotNull();
            await Assert.That(await stores[0].GetRevisionAsync()).IsEqualTo(1);
            var settings = await stores[0].GetSettingsAsync();
            await Assert.That(settings.ApiServerBaseUrl).IsEqualTo("https://example.test/secret");
            await using var connection = new SqliteConnection(ConnectionString(Path.Combine(root, ApplicationDatabase.DefaultFileName)));
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            command.CommandText = "SELECT count(*) FROM bearer_tokens";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
            command.CommandText = """
                SELECT count(*) FROM pragma_table_info('Settings') WHERE name IN
                ('OnlineConfigSortByName', 'OnlineConfigDeliverByGroup', 'OnlineConfigCleanOnUserRemoval',
                 'OnlineConfigOutputDirectory', 'OnlineConfigDeliveryRootUri', 'ServiceGenerateOnlineConfig', 'ServiceRegenerateOnlineConfig',
                 'UserDataUsageDefaultSortBy', 'GroupDataUsageDefaultSortBy', 'ApiServerSecretPath',
                 'ServiceRunIntervalSecs', 'ServicePullFromServers', 'ServiceDeployToServers',
                 'OutlineServerApplyDefaultUserOnAssociation', 'OutlineServerApplyDataLimitOnAssociation', 'OutlineServerGlobalDefaultUser')
                """;
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(0);
            var reopened = await ApplicationDatabase.OpenAsync(root);
            await Assert.That((await reopened.GetSettingsAsync()).ApiServerBaseUrl).IsEqualTo("https://example.test/secret");
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task FailedV4MigrationRollsBackAllEarlierChanges(int version)
    {
        var root = NewDirectory();
        try
        {
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            if (version == 2)
                await CreateLegacyAsync(path, version);
            else
                await CreateV3Async(root);
            await using var connection = new SqliteConnection(ConnectionString(path));
            await connection.OpenAsync();
            await ExecuteAsync(connection, "ALTER TABLE Settings DROP COLUMN ServiceRegenerateOnlineConfig");
            await Assert.That(() => Store(path).UpgradeAsync()).Throws<SqliteException>();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(version);
            command.CommandText = "SELECT count(*) FROM pragma_table_info('Settings') WHERE name IN ('OnlineConfigSortByName', 'OnlineConfigDeliverByGroup', 'OnlineConfigCleanOnUserRemoval', 'OnlineConfigOutputDirectory', 'OnlineConfigDeliveryRootUri', 'ServiceGenerateOnlineConfig')";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(6);
            command.CommandText = "SELECT count(*) FROM pragma_table_info('Users') WHERE name='Uuid'";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(version == 2 ? 1 : 0);
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='bearer_tokens'";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(version == 2 ? 0 : 1);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task MissingBearerTableIsCreatedWithoutLosingExistingData()
    {
        var root = NewDirectory();
        try
        {
            var store = await ApplicationDatabase.OpenAsync(root);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await using var connection = new SqliteConnection(ConnectionString(path));
            await connection.OpenAsync();
            await ExecuteAsync(connection, "DROP TABLE bearer_tokens");
            var reopened = await ApplicationDatabase.OpenAsync(root);
            await Assert.That(await reopened.FindUserAsync("alice")).IsNotNull();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='bearer_tokens'";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task RechecksSchemaAfterWaitingForWriter()
    {
        var root = NewDirectory();
        try
        {
            await ApplicationDatabase.OpenAsync(root);
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await using var connection = new SqliteConnection(ConnectionString(path));
            await connection.OpenAsync();
            await ExecuteAsync(connection, "DROP TABLE bearer_tokens");
            await using var transaction = connection.BeginTransaction();
            await ExecuteAsync(connection, "UPDATE Revisions SET SchemaVersion=999 WHERE Id=1", transaction);
            var upgrade = Task.Run(() => Store(path).UpgradeAsync());
            using var timeout = new CancellationTokenSource();
            var completedBeforeCommit = await Task.WhenAny(upgrade, Task.Delay(500, timeout.Token)) == upgrade;
            timeout.Cancel();
            await transaction.CommitAsync();
            await Assert.That(() => upgrade).Throws<InvalidDataException>();
            await Assert.That(completedBeforeCommit).IsFalse();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE name='bearer_tokens'";
            await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(0);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    [Arguments("DELETE FROM Revisions")]
    [Arguments("DROP TABLE Revisions")]
    [Arguments("UPDATE Revisions SET SchemaVersion=0")]
    [Arguments("UPDATE Revisions SET SchemaVersion=999")]
    [Arguments("DROP TABLE bearer_tokens; CREATE VIEW bearer_tokens AS SELECT 1")]
    [Arguments("DROP TABLE bearer_tokens; CREATE TABLE bearer_tokens (wrong TEXT)")]
    public async Task CorruptSchemaIsRejectedWithoutRepair(string sql)
    {
        var root = NewDirectory();
        try
        {
            await ApplicationDatabase.OpenAsync(root);
            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await using var connection = new SqliteConnection(ConnectionString(path));
            await connection.OpenAsync();
            await ExecuteAsync(connection, sql);
            try
            {
                await ApplicationDatabase.OpenAsync(root);
                throw new Exception("Expected the invalid schema to be rejected.");
            }
            catch (Exception ex) when (ex is InvalidDataException or SqliteException) { }
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM Revisions WHERE SchemaVersion=999";
            if (sql.Contains("999"))
                await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task ConcurrentFirstStartupPublishesOneUsableDatabase()
    {
        var root = NewDirectory();
        try
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starts = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                return await ApplicationDatabase.OpenAsync(root);
            })).ToArray();
            gate.SetResult();
            var stores = await Task.WhenAll(starts);
            foreach (var store in stores)
                await Assert.That(await store.GetRevisionAsync()).IsEqualTo(0);
            await Assert.That(Directory.GetFiles(root, "*.tmp").Length).IsEqualTo(0);
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }

    [Test]
    public async Task ConcurrentV13UpgradesBackfillRemoteUserNameUnderWriterLock()
    {
        var root = NewDirectory();
        try
        {
            var initial = await ApplicationDatabase.OpenAsync(root);
            await new AdminDatabase(initial.Options).AddUsersAsync(["alice", "bob"]);
            await new GroupDatabase(initial.Options).AddAsync(["alpha"], "alice", isPublic: false, null, null);
            await new GroupDatabase(initial.Options).SetCredentialAsync("alpha", "aes-256-gcm", "secret", ["alice", "bob"], allUsers: false, generate: false, overwrite: true);
            initial.Dispose();

            var path = Path.Combine(root, ApplicationDatabase.DefaultFileName);
            await using (var downgrade = new SqliteConnection(ConnectionString(path)))
            {
                await downgrade.OpenAsync();
                await ExecuteAsync(downgrade, $"""
                    {TestDatabase.RecreateV14NodesSql}
                    CREATE TABLE "Memberships_v13" (
                        "UserId" INTEGER NOT NULL,
                        "GroupId" INTEGER NOT NULL,
                        "Method" TEXT NOT NULL,
                        "Password" TEXT NOT NULL,
                        "DataLimitInBytes" INTEGER NOT NULL,
                        CONSTRAINT "PK_Memberships" PRIMARY KEY ("UserId", "GroupId"),
                        CONSTRAINT "CK_Memberships_NonNegative" CHECK (DataLimitInBytes >= 0),
                        CONSTRAINT "FK_Memberships_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
                        CONSTRAINT "FK_Memberships_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
                    );
                    INSERT INTO "Memberships_v13" ("UserId", "GroupId", "Method", "Password", "DataLimitInBytes")
                    SELECT "UserId", "GroupId", "Method", "Password", "DataLimitInBytes" FROM "Memberships";
                    DROP TABLE "Memberships";
                    ALTER TABLE "Memberships_v13" RENAME TO "Memberships";
                    CREATE INDEX "IX_Memberships_GroupId" ON "Memberships" ("GroupId");
                    UPDATE "Revisions" SET "SchemaVersion" = 13 WHERE "Id" = 1;
                    """);
            }

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var openings = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                await gate.Task;
                return await ApplicationDatabase.OpenAsync(root);
            })).ToArray();
            gate.SetResult();
            var stores = await Task.WhenAll(openings);

            try
            {
                await Assert.That((await stores[0].FindMembershipAsync("alice", "alpha"))!.RemoteUserName).IsEqualTo("alice");
                await Assert.That((await stores[0].FindMembershipAsync("bob", "alpha"))!.RemoteUserName).IsEqualTo("bob");
                await using var verify = new SqliteConnection(ConnectionString(path));
                await verify.OpenAsync();
                await using var cmd = verify.CreateCommand();
                cmd.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id = 1";
                await Assert.That(Convert.ToInt32(await cmd.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            }
            finally
            {
                foreach (var store in stores)
                    store.Dispose();
            }
        }
        finally { TestDirectory.Delete(root, recursive: true); }
    }
}
