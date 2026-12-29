using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class SqliteV2ToV5MigrationIntegrationTests
{
    private const string AliceSecret = "legacy-alice-delivery-secret";
    private const string BobSecret = "legacy-bob-delivery-secret";

    [Test]
    public async Task UpgradePreservesLegacySecretsOwnershipTokensAndAssociations()
    {
        await using var database = await V2Database.CreateAsync();
        var store = await ApplicationDatabase.OpenAsync(database.DirectoryPath);
        await AssertV5DroppedStaticSettingsAsync(database.DatabasePath);

        var alice = await store.FindUserAsync("alice");
        var bob = await store.FindUserAsync("bob");
        await Assert.That(alice!.Id).IsEqualTo(1);
        await Assert.That(alice.DeliverySecret).IsEqualTo(AliceSecret);
        await Assert.That(bob!.Id).IsEqualTo(2);
        await Assert.That(bob.DeliverySecret).IsEqualTo(BobSecret);
        var lookup = await new OnlineConfigDatabase(store.Options).LookupAsync(AliceSecret, [], [], [], []);
        await Assert.That(lookup.Status).IsEqualTo(OnlineConfigLookupStatus.Success);
        await Assert.That(lookup.UserName).IsEqualTo("alice");
        var legacyDelivery = lookup.Servers!.Single(x => x.Host == "legacy.example.test");
        await Assert.That(legacyDelivery.Host).IsEqualTo("legacy.example.test");
        await Assert.That(legacyDelivery.Owner).IsEqualTo("bob");
        var migratedGroup = await store.FindGroupAsync("alpha");
        await Assert.That(migratedGroup!.OwnerUserId).IsEqualTo(1);
        await Assert.That(migratedGroup.OutlineServerId).IsNull();
        var migratedNode = await store.FindNodeAsync("alpha", "node");
        await Assert.That(migratedNode!.OwnerUserId).IsEqualTo(2);
        await Assert.That(migratedNode.Uuid.Version).IsEqualTo(7);
        await Assert.That(migratedNode.EndpointVersion).IsEqualTo(0L);
        var tag = await store.ReadAsync(db => db.NodeValues.SingleAsync(v => v.NodeId == migratedNode.Id));
        await Assert.That(tag.Value).IsEqualTo("legacy-tag");
        await Assert.That(legacyDelivery.Tags.Single()).IsEqualTo("legacy-tag");
        await Assert.That((await store.FindNodeAsync("alpha", "empty-node"))!.Uuid.Version).IsEqualTo(7);
        var lowerNode = (await store.FindNodeAsync("alpha", "lower-node"))!;
        var lowerUuid = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
        await Assert.That(lowerNode.Uuid).IsEqualTo(lowerUuid);
        await Assert.That(await store.ReadAsync(db => db.Nodes.AsNoTracking().AnyAsync(x => x.Uuid == lowerUuid))).IsTrue();
        await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 4242))).UserId).IsEqualTo(1);

        var owner = await new OwnedResourceDatabase(store.Options).ResolveBearerAsync(database.ManagementTokenHash);
        await Assert.That(owner).IsNotNull();
        await Assert.That(owner!.Name).IsEqualTo("alice");
        var linked = await new TelegramStore(store.Options).GetLinkedUserAsync(4242);
        await Assert.That(linked.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(linked.Value!.DeliverySecret).IsEqualTo(AliceSecret);

        var registrations = new RegistrationTokenStore(store.Options);
        var firstNewUser = await RegisterAsync(registrations, "carol");
        await Assert.That(firstNewUser).IsEqualTo(3);
        await new AdminDatabase(store.Options).RemoveUsersAsync(["carol"]);
        var nextNewUser = await RegisterAsync(registrations, "dave");
        await Assert.That(nextNewUser).IsEqualTo(3);

        var rotated = await registrations.RotateDeliverySecretAuthorizedAsync(database.ManagementBearer);
        await Assert.That(rotated.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(rotated.DeliverySecret).IsNotEqualTo(AliceSecret);
        alice = await store.FindUserAsync("alice");
        await Assert.That(alice!.Id).IsEqualTo(1);
        await Assert.That(alice.DeliverySecret).IsEqualTo(rotated.DeliverySecret);
        await Assert.That(await store.ReadAsync(db => db.Users.AsNoTracking().AnyAsync(x => x.DeliverySecret == AliceSecret))).IsFalse();
        await Assert.That(await store.ReadAsync(db => db.Users.AsNoTracking().SingleAsync(x => x.DeliverySecret == rotated.DeliverySecret))).IsNotNull();
        await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(1);
        await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 4242))).UserId).IsEqualTo(1);
        var stillLinked = await new TelegramStore(store.Options).GetLinkedUserAsync(4242);
        await Assert.That(stillLinked.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(stillLinked.Value!.DeliverySecret).IsEqualTo(rotated.DeliverySecret);
    }

    [Test]
    public async Task ReopeningCurrentSchemaRepairsLowercaseGuidText()
    {
        await using var database = await V2Database.CreateAsync();
        _ = await ApplicationDatabase.OpenAsync(database.DirectoryPath);
        var expected = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
        await using (var connection = new SqliteConnection($"Data Source={database.DatabasePath};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Nodes SET Uuid = @uuid WHERE Name = 'lower-node'";
            command.Parameters.AddWithValue("@uuid", expected.ToString());
            await command.ExecuteNonQueryAsync();
        }

        var reopened = await ApplicationDatabase.OpenAsync(database.DirectoryPath);
        await Assert.That(await reopened.ReadAsync(db => db.Nodes.AsNoTracking().AnyAsync(x => x.Uuid == expected))).IsTrue();
        SqliteConnection.ClearAllPools();
    }

    [Test]
    public async Task DuplicateAndOrphanLegacyReferencesAreRejectedWithoutPartialMigration()
    {
        foreach (var scenario in new[] { "duplicate", "orphan" })
        {
            string sharedOrMissing = scenario == "duplicate" ? "shared-legacy-secret" : "missing-legacy-secret";
            string aliceSecret = scenario == "duplicate" ? sharedOrMissing : AliceSecret;
            string bobSecret = scenario == "duplicate" ? sharedOrMissing : BobSecret;
            await using var database = await V2Database.CreateAsync(
                aliceSecret: aliceSecret,
                bobSecret: bobSecret,
                groupOwnerSecret: sharedOrMissing);

            await Assert.That(() => ApplicationDatabase.OpenAsync(database.DirectoryPath)).Throws<InvalidDataException>();
            await AssertV2DatabaseUnchanged(database.DatabasePath);
        }
    }

    private static async Task<int> RegisterAsync(RegistrationTokenStore registrations, string username)
    {
        var issued = await registrations.IssueRegistrationAsync();
        var result = await registrations.RedeemRegistrationAsync(issued.Token, username);
        await Assert.That(result.Status).IsEqualTo(RegistrationTokenStatus.Success);
        return result.UserId!.Value;
    }

    private static async Task AssertV5DroppedStaticSettingsAsync(string databasePath)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id = 1";
            await Assert.That(await command.ExecuteScalarAsync()).IsEqualTo((long)StorageDatabase.CurrentSchemaVersion);
        }
        await Assert.That(await TableExistsAsync(connection, "TelegramApprovals")).IsFalse();
        await Assert.That(await TableExistsAsync(connection, "BotSettings")).IsFalse();
        foreach (var column in new[]
        {
            "OnlineConfigSortByName", "OnlineConfigDeliverByGroup", "OnlineConfigCleanOnUserRemoval", "OnlineConfigOutputDirectory",
            "OnlineConfigDeliveryRootUri", "ServiceGenerateOnlineConfig", "ServiceRegenerateOnlineConfig",
        })
            await Assert.That(await HasColumnAsync(connection, "Settings", column)).IsFalse();
    }

    private static async Task AssertV2DatabaseUnchanged(string databasePath)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id = 1";
            await Assert.That(await command.ExecuteScalarAsync()).IsEqualTo(2L);
        }
        await Assert.That(await HasColumnAsync(connection, "Users", "Id")).IsFalse();
        await Assert.That(await HasColumnAsync(connection, "Users", "DeliverySecret")).IsFalse();
        await Assert.That(await HasColumnAsync(connection, "Revisions", "NextUserId")).IsFalse();
        await Assert.That(await TableExistsAsync(connection, "bearer_tokens")).IsFalse();
        await Assert.That(await CountAsync(connection, "BotAssociations")).IsEqualTo(1L);
        await Assert.That(await CountAsync(connection, "TelegramApprovals")).IsEqualTo(1L);
        await Assert.That(await CountAsync(connection, "ManagementTokens")).IsEqualTo(1L);
    }

    private static async Task<bool> HasColumnAsync(SqliteConnection connection, string table, string column)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name)";
        command.Parameters.AddWithValue("$name", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync()) != 0;
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private sealed class V2Database : IAsyncDisposable
    {
        public string DirectoryPath { get; }
        public string DatabasePath => Path.Combine(DirectoryPath, ApplicationDatabase.DefaultFileName);
        public string ManagementBearer { get; }
        public string ManagementTokenHash { get; }

        private V2Database(string directoryPath, string managementBearer, string managementTokenHash)
        {
            DirectoryPath = directoryPath;
            ManagementBearer = managementBearer;
            ManagementTokenHash = managementTokenHash;
        }

        public static async Task<V2Database> CreateAsync(
            string aliceSecret = AliceSecret,
            string bobSecret = BobSecret,
            string? groupOwnerSecret = null)
        {
            var directory = Path.Combine(Environment.CurrentDirectory, $"sqlite-v2-v4-{Guid.NewGuid():N}");
            Directory.CreateDirectory(directory);
            var (managementBearer, managementTokenHash) = ManagementToken.Generate();
            var database = new V2Database(directory, managementBearer, managementTokenHash);
            try
            {
                await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = database.DatabasePath,
                    ForeignKeys = true,
                    Pooling = false,
                }.ToString());
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = V2Schema;
                await command.ExecuteNonQueryAsync();
                await InsertV2DataAsync(connection, aliceSecret, bobSecret, groupOwnerSecret ?? aliceSecret, managementTokenHash);
                return database;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(DirectoryPath))
                TestDirectory.Delete(DirectoryPath, recursive: true);
            return ValueTask.CompletedTask;
        }

        // This is the committed v2 StorageContext/DatabaseRecords layout, including the v1-to-v2 token tables;
        // it intentionally avoids EnsureCreated so the fixture cannot accidentally use the current model.
        private const string V2Schema = """
            CREATE TABLE Revisions (
                Id INTEGER NOT NULL CONSTRAINT PK_Revisions PRIMARY KEY,
                SchemaVersion INTEGER NOT NULL,
                Revision INTEGER NOT NULL
            );
            CREATE TABLE Users (
                Name TEXT NOT NULL CONSTRAINT PK_Users PRIMARY KEY,
                Uuid TEXT NOT NULL,
                DataLimitInBytes TEXT NOT NULL,
                PerGroupDataLimitInBytes TEXT NOT NULL,
                BytesUsed TEXT NOT NULL
            );
            CREATE INDEX IX_Users_Uuid ON Users (Uuid);
            CREATE TABLE Memberships (
                UserName TEXT NOT NULL,
                GroupName TEXT NOT NULL,
                Method TEXT NOT NULL,
                Password TEXT NOT NULL,
                DataLimitInBytes TEXT NOT NULL,
                BytesUsed TEXT NOT NULL,
                BytesRemaining TEXT NOT NULL,
                CONSTRAINT PK_Memberships PRIMARY KEY (UserName, GroupName),
                CONSTRAINT FK_Memberships_Users_UserName FOREIGN KEY (UserName) REFERENCES Users (Name) ON DELETE CASCADE
            );
            CREATE INDEX IX_Memberships_GroupName ON Memberships (GroupName);
            CREATE TABLE Groups (
                Name TEXT NOT NULL CONSTRAINT PK_Groups PRIMARY KEY,
                OwnerUuid TEXT NULL,
                DataLimitInBytes TEXT NOT NULL,
                PerUserDataLimitInBytes TEXT NOT NULL,
                BytesUsed TEXT NOT NULL,
                OutlineApiUrl TEXT NULL,
                OutlineCertSha256 TEXT NULL,
                HasOutlineServerInfo INTEGER NOT NULL,
                OutlineName TEXT NULL,
                OutlineServerId TEXT NULL,
                OutlineMetricsEnabled INTEGER NOT NULL,
                OutlineCreatedTimestamp TEXT NOT NULL,
                OutlineVersion TEXT NULL,
                OutlineAccessKeyDataLimit TEXT NULL,
                OutlinePortForNewAccessKeys INTEGER NOT NULL,
                OutlineHostnameForAccessKeys TEXT NULL,
                HasOutlineAccessKeys INTEGER NOT NULL,
                HasOutlineDataUsage INTEGER NOT NULL,
                SsmBaseUri TEXT NULL,
                SsmServerMethod TEXT NULL,
                SsmServerName TEXT NULL,
                SsmApiVersion TEXT NULL
            );
            CREATE INDEX IX_Groups_OwnerUuid ON Groups (OwnerUuid);
            CREATE TABLE Nodes (
                GroupName TEXT NOT NULL,
                Name TEXT NOT NULL,
                Uuid TEXT NOT NULL,
                Host TEXT NOT NULL,
                Port INTEGER NOT NULL,
                Plugin TEXT NULL,
                PluginVersion TEXT NULL,
                PluginOpts TEXT NULL,
                PluginArguments TEXT NULL,
                Deactivated INTEGER NOT NULL,
                OwnerUuid TEXT NULL,
                CONSTRAINT PK_Nodes PRIMARY KEY (GroupName, Name),
                CONSTRAINT FK_Nodes_Groups_GroupName FOREIGN KEY (GroupName) REFERENCES Groups (Name) ON DELETE CASCADE
            );
            CREATE INDEX IX_Nodes_Uuid ON Nodes (Uuid);
            CREATE INDEX IX_Nodes_OwnerUuid ON Nodes (OwnerUuid);
            CREATE TABLE NodeValues (
                GroupName TEXT NOT NULL,
                NodeName TEXT NOT NULL,
                IsIdentityPsk INTEGER NOT NULL,
                Position INTEGER NOT NULL,
                Value TEXT NOT NULL,
                CONSTRAINT PK_NodeValues PRIMARY KEY (GroupName, NodeName, IsIdentityPsk, Position),
                CONSTRAINT FK_NodeValues_Nodes_GroupName_NodeName FOREIGN KEY (GroupName, NodeName) REFERENCES Nodes (GroupName, Name) ON DELETE CASCADE
            );
            CREATE TABLE OutlineKeys (
                GroupName TEXT NOT NULL,
                Position INTEGER NOT NULL,
                Id TEXT NOT NULL,
                Name TEXT NOT NULL,
                Password TEXT NOT NULL,
                Port INTEGER NOT NULL,
                Method TEXT NOT NULL,
                DataLimit TEXT NULL,
                AccessUrl TEXT NOT NULL,
                CONSTRAINT PK_OutlineKeys PRIMARY KEY (GroupName, Position),
                CONSTRAINT FK_OutlineKeys_Groups_GroupName FOREIGN KEY (GroupName) REFERENCES Groups (Name) ON DELETE CASCADE
            );
            CREATE TABLE OutlineUsage (
                GroupName TEXT NOT NULL,
                KeyId INTEGER NOT NULL,
                Bytes TEXT NOT NULL,
                CONSTRAINT PK_OutlineUsage PRIMARY KEY (GroupName, KeyId),
                CONSTRAINT FK_OutlineUsage_Groups_GroupName FOREIGN KEY (GroupName) REFERENCES Groups (Name) ON DELETE CASCADE
            );
            CREATE TABLE SsmStats (
                GroupName TEXT NOT NULL,
                Position INTEGER NOT NULL,
                Date TEXT NOT NULL,
                DownlinkPackets TEXT NOT NULL,
                DownlinkBytes TEXT NOT NULL,
                UplinkPackets TEXT NOT NULL,
                UplinkBytes TEXT NOT NULL,
                TcpSessions TEXT NOT NULL,
                UdpSessions TEXT NOT NULL,
                CONSTRAINT PK_SsmStats PRIMARY KEY (GroupName, Position),
                CONSTRAINT FK_SsmStats_Groups_GroupName FOREIGN KEY (GroupName) REFERENCES Groups (Name) ON DELETE CASCADE
            );
            CREATE TABLE SsmUserStats (
                GroupName TEXT NOT NULL,
                Position INTEGER NOT NULL,
                UserName TEXT NOT NULL,
                DownlinkPackets TEXT NOT NULL,
                DownlinkBytes TEXT NOT NULL,
                UplinkPackets TEXT NOT NULL,
                UplinkBytes TEXT NOT NULL,
                TcpSessions TEXT NOT NULL,
                UdpSessions TEXT NOT NULL,
                CONSTRAINT PK_SsmUserStats PRIMARY KEY (GroupName, Position, UserName),
                CONSTRAINT FK_SsmUserStats_SsmStats_GroupName_Position FOREIGN KEY (GroupName, Position) REFERENCES SsmStats (GroupName, Position) ON DELETE CASCADE
            );
            CREATE TABLE Settings (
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
            CREATE TABLE BotSettings (
                Id INTEGER NOT NULL CONSTRAINT PK_BotSettings PRIMARY KEY,
                BotToken TEXT NOT NULL,
                ServiceName TEXT NOT NULL,
                UsersCanSeeAllUsers INTEGER NOT NULL,
                UsersCanSeeAllGroups INTEGER NOT NULL,
                UsersCanSeeGroupDataUsage INTEGER NOT NULL,
                UsersCanSeeGroupDataLimit INTEGER NOT NULL,
                AllowChatAssociation INTEGER NOT NULL
            );
            CREATE TABLE BotAssociations (
                TelegramUserId INTEGER NOT NULL CONSTRAINT PK_BotAssociations PRIMARY KEY,
                UserUuid TEXT NOT NULL
            );
            CREATE INDEX IX_BotAssociations_UserUuid ON BotAssociations (UserUuid);
            CREATE TABLE ManagementTokens (
                UserUuid TEXT NOT NULL,
                Name TEXT NOT NULL,
                Hash TEXT NOT NULL,
                CONSTRAINT PK_ManagementTokens PRIMARY KEY (UserUuid, Name),
                CONSTRAINT CK_ManagementTokens_Hash CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*')
            );
            CREATE UNIQUE INDEX IX_ManagementTokens_Hash ON ManagementTokens (Hash);
            CREATE TABLE TelegramApprovals (
                TelegramUserId INTEGER NOT NULL CONSTRAINT PK_TelegramApprovals PRIMARY KEY,
                UserUuid TEXT NOT NULL
            );
            """;

        private static async Task InsertV2DataAsync(SqliteConnection connection, string aliceSecret, string bobSecret, string groupOwnerSecret, string managementTokenHash)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Revisions (Id, SchemaVersion, Revision) VALUES (1, 2, 0);
                INSERT INTO Users (Name, Uuid, DataLimitInBytes, PerGroupDataLimitInBytes, BytesUsed)
                    VALUES ('alice', $aliceSecret, '0', '0', '0'), ('bob', $bobSecret, '0', '0', '0');
                INSERT INTO Memberships (UserName, GroupName, Method, Password, DataLimitInBytes, BytesUsed, BytesRemaining)
                    VALUES ('alice', 'alpha', 'aes-256-gcm', 'legacy-password', '0', '0', '0');
                INSERT INTO Groups (Name, OwnerUuid, DataLimitInBytes, PerUserDataLimitInBytes, BytesUsed,
                    OutlineApiUrl, OutlineCertSha256, HasOutlineServerInfo, OutlineName, OutlineServerId, OutlineMetricsEnabled,
                    OutlineCreatedTimestamp, OutlineVersion, OutlineAccessKeyDataLimit, OutlinePortForNewAccessKeys,
                    OutlineHostnameForAccessKeys, HasOutlineAccessKeys, HasOutlineDataUsage, SsmBaseUri, SsmServerMethod,
                    SsmServerName, SsmApiVersion)
                    VALUES ('alpha', $groupOwnerSecret, '0', '0', '0', NULL, NULL, 0, NULL, 'legacy-outline-id', 0,
                    '0001-01-01 00:00:00+00:00', NULL, NULL, 0, NULL, 0, 0, NULL, NULL, NULL, NULL);
                INSERT INTO Nodes (GroupName, Name, Uuid, Host, Port, Plugin, PluginVersion, PluginOpts, PluginArguments, Deactivated, OwnerUuid)
                    VALUES ('alpha', 'node', 'legacy-node-id', 'legacy.example.test', 8388, NULL, NULL, NULL, NULL, 0, $bobSecret),
                           ('alpha', 'empty-node', '', 'empty.example.test', 8389, NULL, NULL, NULL, NULL, 0, $bobSecret),
                           ('alpha', 'lower-node', '00112233-4455-4677-8899-aabbccddeeff', 'lower.example.test', 8390, NULL, NULL, NULL, NULL, 0, $bobSecret);
                INSERT INTO NodeValues VALUES ('alpha', 'node', 0, 0, 'legacy-tag');
                INSERT INTO Settings (Id, UserDataUsageDefaultSortBy, GroupDataUsageDefaultSortBy, OnlineConfigSortByName,
                    OnlineConfigDeliverByGroup, OnlineConfigCleanOnUserRemoval, OnlineConfigOutputDirectory,
                    OnlineConfigDeliveryRootUri, OutlineServerApplyDefaultUserOnAssociation,
                    OutlineServerApplyDataLimitOnAssociation, OutlineServerGlobalDefaultUser, ApiRequestConcurrency,
                    ApiServerBaseUrl, ApiServerSecretPath, ServiceRunIntervalSecs, ServicePullFromServers,
                    ServiceDeployToServers, ServiceGenerateOnlineConfig, ServiceRegenerateOnlineConfig)
                    VALUES (1, 0, 0, 0, 0, 0, '', '', 0, 0, '', 1, '', '', 3600, 0, 0, 0, 0);
                INSERT INTO BotSettings (Id, BotToken, ServiceName, UsersCanSeeAllUsers, UsersCanSeeAllGroups,
                    UsersCanSeeGroupDataUsage, UsersCanSeeGroupDataLimit, AllowChatAssociation)
                    VALUES (1, 'fixture-bot-token', 'fixture-bot', 0, 0, 0, 0, 1);
                INSERT INTO BotAssociations (TelegramUserId, UserUuid) VALUES (4242, $aliceSecret);
                INSERT INTO TelegramApprovals (TelegramUserId, UserUuid) VALUES (4242, $aliceSecret);
                INSERT INTO ManagementTokens (UserUuid, Name, Hash) VALUES ($aliceSecret, 'legacy', $managementTokenHash);
                """;
            command.Parameters.AddWithValue("$aliceSecret", aliceSecret);
            command.Parameters.AddWithValue("$bobSecret", bobSecret);
            command.Parameters.AddWithValue("$groupOwnerSecret", groupOwnerSecret);
            command.Parameters.AddWithValue("$managementTokenHash", managementTokenHash);
            await command.ExecuteNonQueryAsync();
        }
    }
}
