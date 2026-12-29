using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Globalization;

namespace ShadowsocksUriGenerator.Tests;

public sealed class SqliteV12SchemaAndMigrationTests
{
    [Test]
    public async Task FreshV12SchemaUsesNativeIntegerStorageNoAutoincrementAndNoSqliteSequence()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v12-fresh-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var collectedAt = new DateTimeOffset(2026, 6, 1, 12, 34, 56, TimeSpan.Zero);
            var outlineCreatedAt = new DateTimeOffset(2025, 1, 15, 8, 0, 0, TimeSpan.Zero);

            await store.WriteAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", DeliverySecret = "alice-secret", DataLimitInBytes = 1000, PerGroupDataLimitInBytes = 500 });
                db.Groups.AddRange(
                    new GroupRecord
                    {
                        Name = "outline-group",
                        DataLimitInBytes = 2000,
                        PerUserDataLimitInBytes = 300,
                        HasOutlineServerInfo = true,
                        OutlineCreatedTimestamp = outlineCreatedAt,
                        OutlineAccessKeyDataLimit = 400,
                    },
                    new GroupRecord { Name = "plain-group" });
                return Task.CompletedTask;
            });

            var alice = (await store.FindUserAsync("alice"))!;
            var outlineGroup = (await store.FindGroupAsync("outline-group"))!;
            await store.WriteAsync(db =>
            {
                db.Memberships.Add(new MembershipRecord { UserId = alice.Id, GroupId = outlineGroup.Id, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "pw", DataLimitInBytes = 250 });
                db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = outlineGroup.Id, Position = 0, Id = "0", Name = "alice", Password = "pw", Port = 8388, Method = "chacha20-ietf-poly1305", DataLimit = 250, AccessUrl = "ss://0" });
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = outlineGroup.Id, KeyId = 0, Bytes = 123 });
                var sample = new SsmTrafficSampleRecord
                {
                    GroupId = outlineGroup.Id,
                    CollectedAt = collectedAt,
                    DownlinkPackets = 10,
                    DownlinkBytes = 1000,
                    UplinkPackets = 5,
                    UplinkBytes = 500,
                    TcpSessions = 2,
                    UdpSessions = 1,
                };
                sample.Users.Add(new SsmUserTrafficSampleRecord
                {
                    UserId = alice.Id,
                    DownlinkPackets = 10,
                    DownlinkBytes = 1000,
                    UplinkPackets = 5,
                    UplinkBytes = 500,
                    TcpSessions = 2,
                    UdpSessions = 1,
                });
                db.SsmTrafficSamples.Add(sample);
                return Task.CompletedTask;
            });

            var issued = await new RegistrationTokenStore(store.Options).IssueRegistrationAsync(TimeSpan.FromHours(2));

            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await using var connection = OpenRawConnection(dbPath);
            await connection.OpenAsync();

            // No AUTOINCREMENT anywhere and no sqlite_sequence table.
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE sql LIKE '%AUTOINCREMENT%'")).IsEqualTo(0L);
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEqualTo(0L);

            // Users.Id is PK, Revisions has no NextUserId/NextGroupId, Memberships uses UserId, OutlineKeys.Id is NOT NULL.
            var userCols = await ReadTableInfoAsync(connection, "Users");
            await Assert.That(userCols.Single(x => x.Name == "Id").Pk).IsEqualTo(1);
            await Assert.That(userCols.Single(x => x.Name == "DataLimitInBytes").Type).IsEqualTo("INTEGER");
            await Assert.That(userCols.Single(x => x.Name == "PerGroupDataLimitInBytes").Type).IsEqualTo("INTEGER");

            var revisionCols = await ReadTableInfoAsync(connection, "Revisions");
            await Assert.That(revisionCols.Any(x => x.Name is "NextUserId" or "NextGroupId")).IsFalse();

            var membershipCols = await ReadTableInfoAsync(connection, "Memberships");
            await Assert.That(membershipCols.Any(x => x.Name == "UserId")).IsTrue();
            await Assert.That(membershipCols.Any(x => x.Name == "UserName")).IsFalse();
            await Assert.That(membershipCols.Single(x => x.Name == "RemoteUserName").NotNull).IsTrue();
            await Assert.That(membershipCols.Single(x => x.Name == "DataLimitInBytes").Type).IsEqualTo("INTEGER");

            var outlineKeyCols = await ReadTableInfoAsync(connection, "OutlineKeys");
            await Assert.That(outlineKeyCols.Single(x => x.Name == "Id").NotNull).IsTrue();
            await Assert.That(outlineKeyCols.Single(x => x.Name == "DataLimit").Type).IsEqualTo("INTEGER");

            var sampleCols = await ReadTableInfoAsync(connection, "SsmTrafficSamples");
            await Assert.That(sampleCols.Single(x => x.Name == "CollectedAt").Type).IsEqualTo("INTEGER");
            await Assert.That(sampleCols.Single(x => x.Name == "DownlinkBytes").Type).IsEqualTo("INTEGER");

            // Runtime storage types are native integers (not text).
            await Assert.That(await ScalarStringAsync(connection, "SELECT typeof(DataLimitInBytes) FROM Users WHERE Name = 'alice'")).IsEqualTo("integer");
            await Assert.That(await ScalarStringAsync(connection, "SELECT typeof(DownlinkBytes) FROM SsmTrafficSamples")).IsEqualTo("integer");
            await Assert.That(await ScalarStringAsync(connection, "SELECT typeof(DownlinkBytes) FROM SsmUserTrafficSamples")).IsEqualTo("integer");
            await Assert.That(await ScalarStringAsync(connection, "SELECT typeof(Bytes) FROM OutlineUsage")).IsEqualTo("integer");

            // Unix-second timestamps work natively with SQLite's builtin datetime(..., 'unixepoch').
            await Assert.That(await ScalarStringAsync(connection, "SELECT datetime(CollectedAt, 'unixepoch') FROM SsmTrafficSamples"))
                .IsEqualTo("2026-06-01 12:34:56");
            await Assert.That(await ScalarStringAsync(connection, "SELECT datetime(OutlineCreatedTimestamp, 'unixepoch') FROM Groups WHERE Name = 'outline-group'"))
                .IsEqualTo("2025-01-15 08:00:00");
            await Assert.That(await ScalarObjectAsync(connection, "SELECT OutlineCreatedTimestamp FROM Groups WHERE Name = 'plain-group'"))
                .IsEqualTo(DBNull.Value);
            await Assert.That(await ScalarStringAsync(connection, "SELECT datetime(expires_at, 'unixepoch') FROM bearer_tokens"))
                .IsEqualTo(issued.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

            // Expected indexes and trigger exist, obsolete index is gone.
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_Users_Name'")).IsEqualTo(1L);
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_SsmUserTrafficSamples_SampleId'")).IsEqualTo(1L);
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_SsmUserTrafficSamples_SampleId_UserName'")).IsEqualTo(0L);
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_bearer_tokens_owner_user_id'")).IsEqualTo(1L);
            await Assert.That(await ScalarLongAsync(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'trigger' AND name = 'TR_Users_PreserveTrafficUserName'")).IsEqualTo(1L);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UpgradeFromV11MigratesDataEliminatesSqliteSequenceAndMatchesFreshCurrentSchema()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v11-to-v12-{Guid.NewGuid():N}");
        var freshDirectory = Path.Combine(Path.GetTempPath(), $"ss-v12-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(freshDirectory);
        try
        {
            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            var (bearer, bearerHashHex) = ManagementToken.Generate();
            var expiresAt = new DateTimeOffset(2099, 1, 2, 3, 4, 5, TimeSpan.Zero);

            await CreateV11DatabaseAsync(dbPath, Convert.FromHexString(bearerHashHex), expiresAt.ToUnixTimeMilliseconds());

            // Pre-upgrade: sqlite_sequence exists because v11 used AUTOINCREMENT.
            await using (var beforeConn = OpenRawConnection(dbPath))
            {
                await beforeConn.OpenAsync();
                await Assert.That(await ScalarLongAsync(beforeConn, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEqualTo(1L);
            }

            // Upgrade v11 -> v12.
            var store = await ApplicationDatabase.OpenAsync(directory);
            await ApplicationDatabase.OpenAsync(freshDirectory);

            // Post-upgrade: schema version is 12 and sqlite_sequence is completely removed.
            await using (var afterConn = OpenRawConnection(dbPath))
            {
                await afterConn.OpenAsync();
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT SchemaVersion FROM Revisions WHERE Id = 1")).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEqualTo(0L);
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT COUNT(*) FROM sqlite_schema WHERE sql LIKE '%AUTOINCREMENT%'")).IsEqualTo(0L);

                // Verify converted timestamps and integer storage types.
                await Assert.That(await ScalarStringAsync(afterConn, "SELECT datetime(CollectedAt, 'unixepoch') FROM SsmTrafficSamples WHERE Id = 1"))
                    .IsEqualTo("2026-06-01 12:34:56");
                await Assert.That(await ScalarStringAsync(afterConn, "SELECT datetime(OutlineCreatedTimestamp, 'unixepoch') FROM Groups WHERE Name = 'alpha'"))
                    .IsEqualTo("2024-03-10 09:15:30");
                await Assert.That(await ScalarObjectAsync(afterConn, "SELECT OutlineCreatedTimestamp FROM Groups WHERE Name = 'plain'"))
                    .IsEqualTo(DBNull.Value);
                await Assert.That(await ScalarStringAsync(afterConn, "SELECT datetime(expires_at, 'unixepoch') FROM bearer_tokens"))
                    .IsEqualTo("2099-01-02 03:04:05");

                // Linked user sample has UserName = NULL; unlinked user sample preserves UserName.
                await Assert.That(await ScalarObjectAsync(afterConn, "SELECT UserName FROM SsmUserTrafficSamples WHERE UserId = 1"))
                    .IsEqualTo(DBNull.Value);
                await Assert.That(await ScalarStringAsync(afterConn, "SELECT UserName FROM SsmUserTrafficSamples WHERE UserId IS NULL"))
                    .IsEqualTo("ghost-user");

                // Schema parity: upgraded v11 -> v12 schema matches freshly initialized v12 schema.
                var upgradedSchema = await ReadNormalizedSchemaAsync(afterConn);
                await using var freshConn = OpenRawConnection(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName));
                await freshConn.OpenAsync();
                var freshSchema = await ReadNormalizedSchemaAsync(freshConn);
                await Assert.That(upgradedSchema).IsEquivalentTo(freshSchema);
            }

            var migratedSettings = await store.GetSettingsAsync();
            await Assert.That(migratedSettings.ApiServerBaseUrl).IsEqualTo("https://api.example/secret");
            await Assert.That(migratedSettings.SsmTrafficRetentionDays).IsEqualTo(90);
            await Assert.That(migratedSettings.ApiRequestConcurrency).IsEqualTo(32);

            // Verify high-level storage queries read migrated data seamlessly.
            var alice = (await store.FindUserAsync("alice"))!;
            await Assert.That(alice.DataLimitInBytes).IsEqualTo(10_000L);
            await Assert.That(alice.PerGroupDataLimitInBytes).IsEqualTo(5_000L);

            var membership = (await store.FindMembershipAsync("alice", "alpha"))!;
            await Assert.That(membership.UserId).IsEqualTo(alice.Id);
            await Assert.That(membership.RemoteUserName).IsEqualTo("alice");
            await Assert.That(membership.DataLimitInBytes).IsEqualTo(2_500L);

            var traffic = new TrafficDatabase(store.Options);
            var groupReport = await traffic.GetSsmGroupAsync("alpha", TrafficRange.All);
            await Assert.That(groupReport).IsNotNull();
            await Assert.That(groupReport!.Totals.DownlinkBytes).IsEqualTo(1234L);
            await Assert.That(groupReport.Users.Single(x => x.UserId == alice.Id).UserName).IsEqualTo("alice");
            await Assert.That(groupReport.Users.Single(x => x.UserId is null).UserName).IsEqualTo("ghost-user");

            // Migrated bearer token is still redeemable!
            var redeemed = await new RegistrationTokenStore(store.Options).RedeemRegistrationAsync(bearer, "bob");
            await Assert.That(redeemed.Status).IsEqualTo(RegistrationTokenStatus.Success);
            await Assert.That(redeemed.UserId).IsEqualTo(2);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
            TestDirectory.Delete(freshDirectory, recursive: true);
        }
    }

    [Test]
    [Arguments("9223372036854775808")]
    [Arguments("-1")]
    [Arguments("not-a-number")]
    public async Task UpgradeFromV11RejectsInvalidCounterValuesAndRollsBack(string invalidValue)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v11-bad-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await CreateV11DatabaseAsync(dbPath, null, 0, userDataLimit: invalidValue);

            await Assert.That(() => ApplicationDatabase.OpenAsync(directory)).Throws<InvalidDataException>();

            await using var conn = OpenRawConnection(dbPath);
            await conn.OpenAsync();
            await Assert.That(await ScalarLongAsync(conn, "SELECT SchemaVersion FROM Revisions WHERE Id = 1")).IsEqualTo(11L);
            await Assert.That(await ScalarLongAsync(conn, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEqualTo(1L);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UserAndGroupDeletionPreserveTrafficHistoryAndAllowCleanIdReuse()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        var admin = new AdminDatabase(store.Options);
        var groups = new GroupDatabase(store.Options);
        var traffic = new TrafficDatabase(store.Options);

        await admin.AddUsersAsync(["alice", "bob"]);
        await groups.AddAsync(["alpha", "beta"], null, false, null, null);
        var bob = (await store.FindUserAsync("bob"))!;
        var alpha = (await store.FindGroupAsync("alpha"))!;
        var beta = (await store.FindGroupAsync("beta"))!;
        await Assert.That(bob.Id).IsEqualTo(2);
        await Assert.That(beta.Id).IsEqualTo(2);

        await admin.JoinGroupAsync("bob", "alpha");
        await store.WriteAsync(db =>
        {
            var sample = new SsmTrafficSampleRecord { GroupId = alpha.Id, CollectedAt = DateTimeOffset.UtcNow, DownlinkBytes = 700, UplinkBytes = 300 };
            sample.Users.Add(new SsmUserTrafficSampleRecord { UserId = bob.Id, DownlinkBytes = 700, UplinkBytes = 300 });
            db.SsmTrafficSamples.Add(sample);
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 999, UserId = bob.Id });
            return Task.CompletedTask;
        });

        // Renaming bob -> bobby keeps membership and traffic linked without touching SsmUserTrafficSamples.UserName.
        await Assert.That((await admin.RenameUserAsync("bob", "bobby")).Changed).IsTrue();
        await Assert.That(await store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking().SingleAsync())).IsNotNull();
        await Assert.That((await store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking().SingleAsync())).UserName).IsNull();
        var afterRenameReport = await traffic.GetSsmGroupAsync("alpha", TrafficRange.All);
        await Assert.That(afterRenameReport!.Users.Single().UserName).IsEqualTo("bobby");

        // Deleting bobby fires TR_Users_PreserveTrafficUserName before ON DELETE SET NULL.
        await admin.RemoveUsersAsync(["bobby"]);
        var preserved = await store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking().SingleAsync());
        await Assert.That(preserved.UserId).IsNull();
        await Assert.That(preserved.UserName).IsEqualTo("bobby");
        await Assert.That(await store.ReadAsync(db => db.Memberships.CountAsync())).IsEqualTo(0);
        await Assert.That(await store.ReadAsync(db => db.BotAssociations.CountAsync())).IsEqualTo(0);

        // Adding charlie reuses user ID 2 cleanly without inheriting bobby's traffic stats.
        await admin.AddUsersAsync(["charlie"]);
        var charlie = (await store.FindUserAsync("charlie"))!;
        await Assert.That(charlie.Id).IsEqualTo(2);
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(charlie.Id, charlie.Name)).IsEqualTo(0L);
        var afterDeleteReport = await traffic.GetSsmGroupAsync("alpha", TrafficRange.All);
        await Assert.That(afterDeleteReport!.Users.Single().UserName).IsEqualTo("bobby");
        await Assert.That(afterDeleteReport.Users.Single().UserId).IsNull();

        // Deleting beta and adding gamma reuses group ID 2 cleanly.
        await groups.RemoveAsync(["beta"]);
        await groups.AddAsync(["gamma"], null, false, null, null);
        await Assert.That((await store.FindGroupAsync("gamma"))!.Id).IsEqualTo(2);
    }

    [Test]
    public async Task NegativeCountersAndLimitsAreRejectedByDomainApisAndSqliteCheckConstraints()
    {
        // C# domain range checks.
        await Assert.That(() => new SSMv1Stats { DownlinkPackets = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new SSMv1Stats { DownlinkBytes = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new SSMv1Stats { UplinkPackets = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new SSMv1Stats { UplinkBytes = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new SSMv1Stats { TcpSessions = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new SSMv1Stats { UdpSessions = -1 }).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new OutlineDataLimit(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(InteractionHelper.TryParseDataLimitString("-10G", out _)).IsFalse();
        await Assert.That(() => InteractionHelper.HumanReadableDataString1024(-1)).Throws<ArgumentOutOfRangeException>();

        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        var admin = new AdminDatabase(store.Options);
        var groups = new GroupDatabase(store.Options);
        await admin.AddUsersAsync(["alice"]);
        await groups.AddAsync(["alpha"], null, false, null, null);

        await Assert.That(() => admin.SetUserDataLimitAsync("alice", -1, null, [])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => admin.SetUserDataLimitAsync("alice", null, -1, [])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => groups.SetDataLimitAsync(["alpha"], -1, null, [])).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => groups.SetDataLimitAsync(["alpha"], null, -1, [])).Throws<ArgumentOutOfRangeException>();

        // SQLite CHECK constraints reject negative values and identity-less user traffic rows.
        string[] invalidInserts =
        [
            "INSERT INTO Users (Name, DeliverySecret, DataLimitInBytes, PerGroupDataLimitInBytes) VALUES ('bad', 'sec', -1, 0);",
            "INSERT INTO Groups (Name, IsPublic, DataLimitInBytes, PerUserDataLimitInBytes, HasOutlineServerInfo, OutlineMetricsEnabled, OutlinePortForNewAccessKeys, HasOutlineAccessKeys, HasOutlineDataUsage, SsmEndpointExempt) VALUES ('bad', 0, -1, 0, 0, 0, 0, 0, 0, 0);",
            "INSERT INTO Memberships (UserId, GroupId, RemoteUserName, Method, Password, DataLimitInBytes) VALUES (1, 1, 'alice', '', '', -1);",
            "INSERT INTO Memberships (UserId, GroupId, RemoteUserName, Method, Password, DataLimitInBytes) VALUES (1, 1, '', '', '', 0);",
            "INSERT INTO OutlineKeys (GroupId, Position, Id, Name, Password, Port, Method, DataLimit, AccessUrl) VALUES (1, 0, '0', 'alice', 'pw', 8388, 'aes-256-gcm', -1, 'ss://0');",
            "INSERT INTO OutlineUsage (GroupId, KeyId, Bytes) VALUES (1, 0, -1);",
            "INSERT INTO SsmTrafficSamples (GroupId, CollectedAt, DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions) VALUES (1, 1000, 0, -1, 0, 0, 0, 0);",
        ];

        foreach (string sql in invalidInserts)
            await Assert.That(() => ExecuteNonQueryAsync(connection, sql)).Throws<SqliteException>();

        await ExecuteNonQueryAsync(connection, "INSERT INTO SsmTrafficSamples (GroupId, CollectedAt, DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions) VALUES (1, 1000, 0, 0, 0, 0, 0, 0);");
        await Assert.That(() => ExecuteNonQueryAsync(connection, "INSERT INTO SsmUserTrafficSamples (SampleId, UserId, UserName, DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions) VALUES (1, 1, NULL, 0, -1, 0, 0, 0, 0);")).Throws<SqliteException>();
        await Assert.That(() => ExecuteNonQueryAsync(connection, "INSERT INTO SsmUserTrafficSamples (SampleId, UserId, UserName, DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions) VALUES (1, NULL, NULL, 0, 0, 0, 0, 0, 0);")).Throws<SqliteException>();
        await Assert.That(() => ExecuteNonQueryAsync(connection, "UPDATE Settings SET ApiRequestConcurrency = 0 WHERE Id = 1;")).Throws<SqliteException>();
    }

    [Test]
    [Arguments("https://api.example/", "/secret/", 16, "https://api.example/secret", 16)]
    [Arguments("https://api.example/subpath/", "", 0, "https://api.example/subpath", 32)]
    [Arguments("", "orphan-secret", -5, "", 32)]
    public async Task UpgradeFromV12MergesApiServerBaseUrlNormalizesConcurrencyAndMatchesFreshCurrentSchema(
        string v12BaseUrl,
        string v12SecretPath,
        int v12Concurrency,
        string expectedBaseUrl,
        int expectedConcurrency)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v12-to-v13-{Guid.NewGuid():N}");
        var freshDirectory = Path.Combine(Path.GetTempPath(), $"ss-v13-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(freshDirectory);
        try
        {
            await ApplicationDatabase.OpenAsync(freshDirectory);
            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            File.Copy(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName), dbPath);

            // Downgrade Settings and Memberships tables back to v12 layout and set SchemaVersion = 12.
            await using (var beforeConn = OpenRawConnection(dbPath))
            {
                await beforeConn.OpenAsync();
                await ExecuteNonQueryAsync(beforeConn, $"""
                    DROP TABLE "Settings";
                    CREATE TABLE "Settings" (
                        "Id" INTEGER NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                        "UserDataUsageDefaultSortBy" INTEGER NOT NULL,
                        "GroupDataUsageDefaultSortBy" INTEGER NOT NULL,
                        "OutlineServerApplyDefaultUserOnAssociation" INTEGER NOT NULL,
                        "OutlineServerApplyDataLimitOnAssociation" INTEGER NOT NULL,
                        "OutlineServerGlobalDefaultUser" TEXT NOT NULL,
                        "ApiRequestConcurrency" INTEGER NOT NULL,
                        "SsmTrafficRetentionDays" INTEGER NOT NULL,
                        "ApiServerBaseUrl" TEXT NOT NULL,
                        "ApiServerSecretPath" TEXT NOT NULL,
                        "ServiceRunIntervalSecs" INTEGER NOT NULL,
                        "ServicePullFromServers" INTEGER NOT NULL,
                        "ServiceDeployToServers" INTEGER NOT NULL
                    );
                    {RecreateV13MembershipsSql}
                    UPDATE "Revisions" SET "SchemaVersion" = 12 WHERE "Id" = 1;
                    """);
                await using var insert = beforeConn.CreateCommand();
                insert.CommandText = "INSERT INTO \"Settings\" VALUES (1, 0, 0, 1, 1, 'alice', $concurrency, 45, $baseUrl, $secretPath, 900, 1, 0);";
                insert.Parameters.AddWithValue("$concurrency", v12Concurrency);
                insert.Parameters.AddWithValue("$baseUrl", v12BaseUrl);
                insert.Parameters.AddWithValue("$secretPath", v12SecretPath);
                await insert.ExecuteNonQueryAsync();
            }

            var store = await ApplicationDatabase.OpenAsync(directory);
            var settings = await store.GetSettingsAsync();
            await Assert.That(settings.ApiServerBaseUrl).IsEqualTo(expectedBaseUrl);
            await Assert.That(settings.ApiRequestConcurrency).IsEqualTo(expectedConcurrency);
            await Assert.That(settings.SsmTrafficRetentionDays).IsEqualTo(45);

            await using var afterConn = OpenRawConnection(dbPath);
            await afterConn.OpenAsync();
            await Assert.That(await ScalarLongAsync(afterConn, "SELECT SchemaVersion FROM Revisions WHERE Id = 1")).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            var upgradedSchema = await ReadNormalizedSchemaAsync(afterConn);
            var upgradedVerbatimSchema = await ReadVerbatimSchemaAsync(afterConn);
            await using var freshConn = OpenRawConnection(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName));
            await freshConn.OpenAsync();
            var freshSchema = await ReadNormalizedSchemaAsync(freshConn);
            var freshVerbatimSchema = await ReadVerbatimSchemaAsync(freshConn);
            await Assert.That(upgradedSchema).IsEquivalentTo(freshSchema);
            await Assert.That(upgradedVerbatimSchema).IsEquivalentTo(freshVerbatimSchema);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
            TestDirectory.Delete(freshDirectory, recursive: true);
        }
    }

    [Test]
    public async Task UpgradeFromV13BackfillsRemoteUserNameMatchesVerbatimV14SchemaAndRejectsUnsupportedVersions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v13-to-v14-{Guid.NewGuid():N}");
        var freshDirectory = Path.Combine(Path.GetTempPath(), $"ss-v14-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(freshDirectory);
        try
        {
            var freshStore = await ApplicationDatabase.OpenAsync(freshDirectory);
            await new RegistrationTokenStore(freshStore.Options).IssueRegistrationAsync(TimeSpan.FromHours(1));
            freshStore.Dispose();

            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            File.Copy(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName), dbPath);

            // Clear bearer_tokens in freshDirectory so both databases have identical schema objects.
            await using (var cleanFreshConn = OpenRawConnection(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName)))
            {
                await cleanFreshConn.OpenAsync();
                await ExecuteNonQueryAsync(cleanFreshConn, "DELETE FROM bearer_tokens;");
            }

            // Downgrade dbPath to exact v13 layout with populated Users, Groups, and Memberships.
            await using (var v13Conn = OpenRawConnection(dbPath))
            {
                await v13Conn.OpenAsync();
                await ExecuteNonQueryAsync(v13Conn, $"""
                    DELETE FROM bearer_tokens;
                    INSERT INTO "Users" ("Id", "Name", "DeliverySecret", "DataLimitInBytes", "PerGroupDataLimitInBytes")
                    VALUES (1, 'Alice', 'sec-1', 1000, 500), (2, 'alice', 'sec-2', 2000, 0);
                    INSERT INTO "Groups" ("Id", "Name", "OwnerUserId", "IsPublic", "DataLimitInBytes", "PerUserDataLimitInBytes",
                        "HasOutlineServerInfo", "OutlineMetricsEnabled", "OutlinePortForNewAccessKeys",
                        "HasOutlineAccessKeys", "HasOutlineDataUsage", "SsmEndpointExempt")
                    VALUES (1, 'alpha', 1, 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    {RecreateV13MembershipsSql}
                    INSERT INTO "Memberships" ("UserId", "GroupId", "Method", "Password", "DataLimitInBytes")
                    VALUES (1, 1, 'aes-256-gcm', 'pw-upper', 128), (2, 1, 'aes-256-gcm', 'pw-lower', 256);
                    UPDATE "Revisions" SET "SchemaVersion" = 13 WHERE "Id" = 1;
                    """);
            }

            var upgradedStore = await ApplicationDatabase.OpenAsync(directory);
            var upper = (await upgradedStore.FindMembershipAsync("Alice", "alpha"))!;
            var lower = (await upgradedStore.FindMembershipAsync("alice", "alpha"))!;
            await Assert.That(upper.RemoteUserName).IsEqualTo("Alice");
            await Assert.That(upper.Password).IsEqualTo("pw-upper");
            await Assert.That(upper.DataLimitInBytes).IsEqualTo(128L);
            await Assert.That(lower.RemoteUserName).IsEqualTo("alice");
            await Assert.That(lower.Password).IsEqualTo("pw-lower");
            await Assert.That(lower.DataLimitInBytes).IsEqualTo(256L);

            await using (var afterConn = OpenRawConnection(dbPath))
            {
                await afterConn.OpenAsync();
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT SchemaVersion FROM Revisions WHERE Id = 1"))
                    .IsEqualTo(14L);
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_Memberships_GroupId'"))
                    .IsEqualTo(0L);
                await Assert.That(await ScalarLongAsync(afterConn, "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'IX_Memberships_GroupId_RemoteUserName'"))
                    .IsEqualTo(1L);

                var upgradedVerbatim = await ReadVerbatimSchemaAsync(afterConn);
                await using var freshConn = OpenRawConnection(Path.Combine(freshDirectory, ApplicationDatabase.DefaultFileName));
                await freshConn.OpenAsync();
                var freshVerbatim = await ReadVerbatimSchemaAsync(freshConn);
                await Assert.That(upgradedVerbatim).IsEquivalentTo(freshVerbatim);

                // Duplicate (GroupId, RemoteUserName) in the same group is rejected by the unique index.
                await ExecuteNonQueryAsync(afterConn, "INSERT INTO Users (Id, Name, DeliverySecret, DataLimitInBytes, PerGroupDataLimitInBytes) VALUES (3, 'bob', 'sec-3', 0, 0);");
                await Assert.That(() => ExecuteNonQueryAsync(afterConn, "INSERT INTO Memberships (UserId, GroupId, RemoteUserName, Method, Password, DataLimitInBytes) VALUES (3, 1, 'alice', '', '', 0);"))
                    .Throws<SqliteException>();

                // Newer schema versions are rejected cleanly (matching how v13 binaries reject v14 databases).
                await ExecuteNonQueryAsync(afterConn, "UPDATE Revisions SET SchemaVersion = 15 WHERE Id = 1;");
            }

            upgradedStore.Dispose();
            var ex = await Assert.That(() => ApplicationDatabase.OpenAsync(directory)).Throws<InvalidDataException>();
            await Assert.That(ex!.Message).Contains("Unsupported SQLite schema version 15; expected 14.");

            // Corrupted v14 database missing the unique RemoteUserName index is also rejected.
            await using (var repairConn = OpenRawConnection(dbPath))
            {
                await repairConn.OpenAsync();
                await ExecuteNonQueryAsync(repairConn, """
                    UPDATE Revisions SET SchemaVersion = 14 WHERE Id = 1;
                    DROP INDEX "IX_Memberships_GroupId_RemoteUserName";
                    """);
            }
            await Assert.That(() => ApplicationDatabase.OpenAsync(directory)).Throws<InvalidDataException>();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
            TestDirectory.Delete(freshDirectory, recursive: true);
        }
    }

    [Test]
    [Arguments("DELETE FROM \"Users\" WHERE \"Id\" = 2;")]
    [Arguments("UPDATE \"Users\" SET \"Name\" = '' WHERE \"Id\" = 2;")]
    public async Task UpgradeFromV13WithAMissingOrUnnamedMemberFailsAndStaysOnV13(string corruptUserSql)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v13-rollback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            (await ApplicationDatabase.OpenAsync(directory)).Dispose();
            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await using (var connection = OpenRawConnection(dbPath))
            {
                await connection.OpenAsync();
                await ExecuteNonQueryAsync(connection, $"""
                    PRAGMA foreign_keys = OFF;
                    {RecreateV13MembershipsSql}
                    INSERT INTO "Users" ("Id", "Name", "DeliverySecret", "DataLimitInBytes", "PerGroupDataLimitInBytes")
                    VALUES (1, 'alice', 'sec-1', 0, 0), (2, 'bob', 'sec-2', 0, 0);
                    INSERT INTO "Groups" ("Id", "Name", "IsPublic", "DataLimitInBytes", "PerUserDataLimitInBytes",
                        "HasOutlineServerInfo", "OutlineMetricsEnabled", "OutlinePortForNewAccessKeys",
                        "HasOutlineAccessKeys", "HasOutlineDataUsage", "SsmEndpointExempt")
                    VALUES (1, 'alpha', 0, 0, 0, 0, 0, 0, 0, 0, 0);
                    INSERT INTO "Memberships" ("UserId", "GroupId", "Method", "Password", "DataLimitInBytes")
                    VALUES (1, 1, 'aes-256-gcm', 'pw-1', 0), (2, 1, 'aes-256-gcm', 'pw-2', 0);
                    {corruptUserSql}
                    UPDATE "Revisions" SET "SchemaVersion" = 13 WHERE "Id" = 1;
                    """);
            }

            await Assert.That(() => ApplicationDatabase.OpenAsync(directory)).Throws<InvalidDataException>();

            await using var verify = OpenRawConnection(dbPath);
            await verify.OpenAsync();
            await Assert.That(await ScalarLongAsync(verify, "SELECT SchemaVersion FROM Revisions WHERE Id = 1")).IsEqualTo(13L);
            await Assert.That(await ScalarStringAsync(verify, "SELECT group_concat(Password, ',') FROM Memberships")).IsEqualTo("pw-1,pw-2");
            await Assert.That((await ReadTableInfoAsync(verify, "Memberships")).Select(x => x.Name))
                .IsEquivalentTo(["UserId", "GroupId", "Method", "Password", "DataLimitInBytes"]);
            await Assert.That(await ScalarLongAsync(verify, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'Memberships_v14'")).IsEqualTo(0L);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("(\"RemoteUserName\", \"GroupId\")")]
    [Arguments("(\"GroupId\", \"RemoteUserName\", \"UserId\")")]
    [Arguments("(\"GroupId\", \"RemoteUserName\" COLLATE NOCASE)")]
    [Arguments("(\"GroupId\", \"RemoteUserName\") WHERE \"Method\" <> ''")]
    public async Task V14DatabaseWithADifferentRemoteUserNameIndexIsRejected(string indexDefinition)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-v14-index-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            (await ApplicationDatabase.OpenAsync(directory)).Dispose();
            await using (var connection = OpenRawConnection(Path.Combine(directory, ApplicationDatabase.DefaultFileName)))
            {
                await connection.OpenAsync();
                await ExecuteNonQueryAsync(connection, $"""
                    DROP INDEX "IX_Memberships_GroupId_RemoteUserName";
                    CREATE UNIQUE INDEX "IX_Memberships_GroupId_RemoteUserName" ON "Memberships" {indexDefinition};
                    """);
            }

            await Assert.That(() => ApplicationDatabase.OpenAsync(directory)).Throws<InvalidDataException>();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    /// <summary>Replaces Memberships with the empty layout used by schema versions 12 and 13.</summary>
    private const string RecreateV13MembershipsSql = """
        DROP TABLE "Memberships";
        CREATE TABLE "Memberships" (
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
        CREATE INDEX "IX_Memberships_GroupId" ON "Memberships" ("GroupId");
        """;

    private static SqliteConnection OpenRawConnection(string dbPath) =>
        new(new SqliteConnectionStringBuilder { DataSource = dbPath, ForeignKeys = true, Pooling = false }.ToString());

    private static async Task ExecuteNonQueryAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarObjectAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql) =>
        Convert.ToInt64(await ScalarObjectAsync(connection, sql), CultureInfo.InvariantCulture);

    private static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql) =>
        Convert.ToString(await ScalarObjectAsync(connection, sql), CultureInfo.InvariantCulture)!;

    private static async Task<List<(string Name, string Type, bool NotNull, int Pk)>> ReadTableInfoAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync();
        var columns = new List<(string, string, bool, int)>();
        while (await reader.ReadAsync())
            columns.Add((reader.GetString(1), reader.GetString(2), reader.GetInt32(3) != 0, reader.GetInt32(5)));
        return columns;
    }

    private static async Task<List<string>> ReadVerbatimSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<string>();
        while (await reader.ReadAsync())
            entries.Add($"{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetString(2)}");
        return entries;
    }

    private static async Task<List<string>> ReadNormalizedSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<string>();
        while (await reader.ReadAsync())
        {
            string normalizedSql = string.Join(' ', reader.GetString(2).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            entries.Add($"{reader.GetString(0)}:{reader.GetString(1)}:{normalizedSql}");
        }
        return entries;
    }

    private static async Task CreateV11DatabaseAsync(
        string dbPath,
        byte[]? bearerTokenHash,
        long bearerExpiresAtMs,
        string userDataLimit = "10000")
    {
        await using var connection = OpenRawConnection(dbPath);
        await connection.OpenAsync();
        await ExecuteNonQueryAsync(connection, """
            CREATE TABLE "Revisions" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Revisions" PRIMARY KEY,
                "SchemaVersion" INTEGER NOT NULL,
                "Revision" INTEGER NOT NULL,
                "NextUserId" INTEGER NOT NULL,
                "NextGroupId" INTEGER NOT NULL
            );
            CREATE TABLE "Settings" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Settings" PRIMARY KEY,
                "UserDataUsageDefaultSortBy" INTEGER NOT NULL,
                "GroupDataUsageDefaultSortBy" INTEGER NOT NULL,
                "OutlineServerApplyDefaultUserOnAssociation" INTEGER NOT NULL,
                "OutlineServerApplyDataLimitOnAssociation" INTEGER NOT NULL,
                "OutlineServerGlobalDefaultUser" TEXT NOT NULL,
                "ApiRequestConcurrency" INTEGER NOT NULL,
                "SsmTrafficRetentionDays" INTEGER NOT NULL,
                "ApiServerBaseUrl" TEXT NOT NULL,
                "ApiServerSecretPath" TEXT NOT NULL,
                "ServiceRunIntervalSecs" INTEGER NOT NULL,
                "ServicePullFromServers" INTEGER NOT NULL,
                "ServiceDeployToServers" INTEGER NOT NULL
            );
            CREATE TABLE "Users" (
                "Name" TEXT NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY,
                "Id" INTEGER NOT NULL,
                "DeliverySecret" TEXT NOT NULL,
                "DataLimitInBytes" TEXT NOT NULL,
                "PerGroupDataLimitInBytes" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX "IX_Users_Id" ON "Users" ("Id");
            CREATE INDEX "IX_Users_DeliverySecret" ON "Users" ("DeliverySecret");
            CREATE TABLE "Groups" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Groups" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "OwnerUserId" INTEGER NULL,
                "IsPublic" INTEGER NOT NULL,
                "DataLimitInBytes" TEXT NOT NULL,
                "PerUserDataLimitInBytes" TEXT NOT NULL,
                "OutlineApiUrl" TEXT NULL,
                "OutlineCertSha256" TEXT NULL,
                "HasOutlineServerInfo" INTEGER NOT NULL,
                "OutlineName" TEXT NULL,
                "OutlineServerId" TEXT NULL,
                "OutlineMetricsEnabled" INTEGER NOT NULL,
                "OutlineCreatedTimestamp" TEXT NOT NULL,
                "OutlineVersion" TEXT NULL,
                "OutlineAccessKeyDataLimit" TEXT NULL,
                "OutlinePortForNewAccessKeys" INTEGER NOT NULL,
                "OutlineHostnameForAccessKeys" TEXT NULL,
                "HasOutlineAccessKeys" INTEGER NOT NULL,
                "HasOutlineDataUsage" INTEGER NOT NULL,
                "SsmBaseUri" TEXT NULL,
                "SsmEndpointExempt" INTEGER NOT NULL,
                "SsmServerMethod" TEXT NULL,
                "SsmServerName" TEXT NULL,
                "SsmApiVersion" TEXT NULL,
                CONSTRAINT "FK_Groups_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
            );
            CREATE UNIQUE INDEX "IX_Groups_Name" ON "Groups" ("Name");
            CREATE INDEX "IX_Groups_OwnerUserId" ON "Groups" ("OwnerUserId");
            CREATE TABLE "Memberships" (
                "UserName" TEXT NOT NULL,
                "GroupId" INTEGER NOT NULL,
                "Method" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "DataLimitInBytes" TEXT NOT NULL,
                CONSTRAINT "PK_Memberships" PRIMARY KEY ("UserName", "GroupId"),
                CONSTRAINT "FK_Memberships_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Memberships_Users_UserName" FOREIGN KEY ("UserName") REFERENCES "Users" ("Name") ON DELETE CASCADE
            );
            CREATE INDEX "IX_Memberships_GroupId" ON "Memberships" ("GroupId");
            CREATE TABLE "Nodes" (
                "GroupId" INTEGER NOT NULL,
                "Name" TEXT NOT NULL,
                "Uuid" TEXT NOT NULL,
                "Host" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "Plugin" TEXT NULL,
                "PluginVersion" TEXT NULL,
                "PluginOpts" TEXT NULL,
                "PluginArguments" TEXT NULL,
                "Deactivated" INTEGER NOT NULL,
                "OwnerUserId" INTEGER NULL,
                CONSTRAINT "PK_Nodes" PRIMARY KEY ("GroupId", "Name"),
                CONSTRAINT "FK_Nodes_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_Nodes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
            );
            CREATE INDEX "IX_Nodes_Uuid" ON "Nodes" ("Uuid");
            CREATE INDEX "IX_Nodes_OwnerUserId" ON "Nodes" ("OwnerUserId");
            CREATE TABLE "NodeValues" (
                "GroupId" INTEGER NOT NULL,
                "NodeName" TEXT NOT NULL,
                "IsIdentityPsk" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Value" TEXT NOT NULL,
                CONSTRAINT "PK_NodeValues" PRIMARY KEY ("GroupId", "NodeName", "IsIdentityPsk", "Position"),
                CONSTRAINT "FK_NodeValues_Nodes_GroupId_NodeName" FOREIGN KEY ("GroupId", "NodeName") REFERENCES "Nodes" ("GroupId", "Name") ON DELETE CASCADE
            );
            CREATE TABLE "OutlineKeys" (
                "GroupId" INTEGER NOT NULL,
                "Position" INTEGER NOT NULL,
                "Id" TEXT NULL,
                "Name" TEXT NOT NULL,
                "Password" TEXT NOT NULL,
                "Port" INTEGER NOT NULL,
                "Method" TEXT NOT NULL,
                "DataLimit" TEXT NULL,
                "AccessUrl" TEXT NOT NULL,
                CONSTRAINT "PK_OutlineKeys" PRIMARY KEY ("GroupId", "Position"),
                CONSTRAINT "FK_OutlineKeys_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE
            );
            CREATE TABLE "OutlineUsage" (
                "GroupId" INTEGER NOT NULL,
                "KeyId" INTEGER NOT NULL,
                "Bytes" TEXT NOT NULL,
                CONSTRAINT "PK_OutlineUsage" PRIMARY KEY ("GroupId", "KeyId"),
                CONSTRAINT "FK_OutlineUsage_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE
            );
            CREATE TABLE "SsmTrafficSamples" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmTrafficSamples" PRIMARY KEY AUTOINCREMENT,
                "GroupId" INTEGER NOT NULL,
                "CollectedAtUnixTimeMilliseconds" INTEGER NOT NULL,
                "DownlinkPackets" TEXT NOT NULL,
                "DownlinkBytes" TEXT NOT NULL,
                "UplinkPackets" TEXT NOT NULL,
                "UplinkBytes" TEXT NOT NULL,
                "TcpSessions" TEXT NOT NULL,
                "UdpSessions" TEXT NOT NULL,
                CONSTRAINT "FK_SsmTrafficSamples_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX "IX_SsmTrafficSamples_GroupId_CollectedAtUnixTimeMilliseconds" ON "SsmTrafficSamples" ("GroupId", "CollectedAtUnixTimeMilliseconds");
            CREATE TABLE "SsmUserTrafficSamples" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_SsmUserTrafficSamples" PRIMARY KEY AUTOINCREMENT,
                "SampleId" INTEGER NOT NULL,
                "UserName" TEXT NOT NULL,
                "UserId" INTEGER NULL,
                "DownlinkPackets" TEXT NOT NULL,
                "DownlinkBytes" TEXT NOT NULL,
                "UplinkPackets" TEXT NOT NULL,
                "UplinkBytes" TEXT NOT NULL,
                "TcpSessions" TEXT NOT NULL,
                "UdpSessions" TEXT NOT NULL,
                CONSTRAINT "FK_SsmUserTrafficSamples_SsmTrafficSamples_SampleId" FOREIGN KEY ("SampleId") REFERENCES "SsmTrafficSamples" ("Id") ON DELETE CASCADE,
                CONSTRAINT "FK_SsmUserTrafficSamples_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
            );
            CREATE INDEX "IX_SsmUserTrafficSamples_SampleId_UserName" ON "SsmUserTrafficSamples" ("SampleId", "UserName");
            CREATE INDEX "IX_SsmUserTrafficSamples_UserId" ON "SsmUserTrafficSamples" ("UserId");
            CREATE TABLE "BotAssociations" (
                "TelegramUserId" INTEGER NOT NULL CONSTRAINT "PK_BotAssociations" PRIMARY KEY,
                "UserId" INTEGER NOT NULL,
                CONSTRAINT "FK_BotAssociations_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX "IX_BotAssociations_UserId" ON "BotAssociations" ("UserId");
            CREATE TABLE "ManagementTokens" (
                "UserId" INTEGER NOT NULL,
                "Name" TEXT NOT NULL,
                "Hash" TEXT NOT NULL,
                CONSTRAINT "PK_ManagementTokens" PRIMARY KEY ("UserId", "Name"),
                CONSTRAINT "CK_ManagementTokens_Hash" CHECK (length(Hash) = 64 AND Hash NOT GLOB '*[^0-9a-f]*'),
                CONSTRAINT "FK_ManagementTokens_Users_UserId" FOREIGN KEY ("UserId") REFERENCES "Users" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX "IX_ManagementTokens_Hash" ON "ManagementTokens" ("Hash");
            CREATE TABLE bearer_tokens (
                token_hash BLOB PRIMARY KEY NOT NULL CHECK(length(token_hash)=32),
                purpose TEXT NOT NULL,
                owner_user_id INTEGER NULL REFERENCES Users(Id) ON DELETE CASCADE,
                expires_at INTEGER NOT NULL,
                CHECK((purpose='registration' AND owner_user_id IS NULL) OR (purpose='bot-link' AND owner_user_id IS NOT NULL))
            );
            """);

        await using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO Revisions (Id, SchemaVersion, Revision, NextUserId, NextGroupId) VALUES (1, 11, 5, 2, 3);
            INSERT INTO Settings VALUES (1, 0, 0, 1, 1, '', 32, 90, 'https://api.example', 'secret', 900, 1, 0);
            INSERT INTO Users (Name, Id, DeliverySecret, DataLimitInBytes, PerGroupDataLimitInBytes)
                VALUES ('alice', 1, 'alice-secret', $userDataLimit, '5000');
            INSERT INTO Groups (Id, Name, OwnerUserId, IsPublic, DataLimitInBytes, PerUserDataLimitInBytes,
                OutlineApiUrl, OutlineCertSha256, HasOutlineServerInfo, OutlineName, OutlineServerId,
                OutlineMetricsEnabled, OutlineCreatedTimestamp, OutlineVersion, OutlineAccessKeyDataLimit,
                OutlinePortForNewAccessKeys, OutlineHostnameForAccessKeys, HasOutlineAccessKeys,
                HasOutlineDataUsage, SsmBaseUri, SsmEndpointExempt, SsmServerMethod, SsmServerName, SsmApiVersion)
                VALUES
                    (1, 'alpha', 1, 0, '20000', '3000', 'https://outline.example', NULL, 1, 'out', '00000000-0000-0000-0000-000000000001',
                     0, '2024-03-10 09:15:30+00:00', '1.0', '4000', 8388, 'example.com', 1, 1, 'https://ssm.example', 0, '2022-blake3-aes-256-gcm', 'ss', '1'),
                    (2, 'plain', NULL, 1, '0', '0', NULL, NULL, 0, NULL, NULL,
                     0, '0001-01-01 00:00:00+00:00', NULL, NULL, 0, NULL, 0, 0, NULL, 0, NULL, NULL, NULL);
            INSERT INTO Memberships (UserName, GroupId, Method, Password, DataLimitInBytes)
                VALUES ('alice', 1, 'aes-256-gcm', 'pw', '2500');
            INSERT INTO OutlineKeys (GroupId, Position, Id, Name, Password, Port, Method, DataLimit, AccessUrl)
                VALUES (1, 0, '0', 'alice', 'pw', 8388, 'chacha20-ietf-poly1305', '1500', 'ss://0');
            INSERT INTO OutlineUsage (GroupId, KeyId, Bytes) VALUES (1, 0, '777');
            INSERT INTO SsmTrafficSamples (Id, GroupId, CollectedAtUnixTimeMilliseconds,
                DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions)
                VALUES (1, 1, 1780317296500, '10', '1234', '5', '567', '2', '1');
            INSERT INTO SsmUserTrafficSamples (Id, SampleId, UserName, UserId,
                DownlinkPackets, DownlinkBytes, UplinkPackets, UplinkBytes, TcpSessions, UdpSessions)
                VALUES
                    (1, 1, 'alice', 1, '6', '800', '3', '300', '1', '1'),
                    (2, 1, 'ghost-user', NULL, '4', '434', '2', '267', '1', '0');
            """;
        insert.Parameters.AddWithValue("$userDataLimit", userDataLimit);
        await insert.ExecuteNonQueryAsync();

        if (bearerTokenHash is not null)
        {
            await using var tokenCmd = connection.CreateCommand();
            tokenCmd.CommandText = "INSERT INTO bearer_tokens (token_hash, purpose, owner_user_id, expires_at) VALUES ($hash, 'registration', NULL, $exp)";
            tokenCmd.Parameters.AddWithValue("$hash", bearerTokenHash);
            tokenCmd.Parameters.AddWithValue("$exp", bearerExpiresAtMs);
            await tokenCmd.ExecuteNonQueryAsync();
        }
    }
}
