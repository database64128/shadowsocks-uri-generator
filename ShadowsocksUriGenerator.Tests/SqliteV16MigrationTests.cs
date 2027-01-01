using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Tests;

public sealed class SqliteV16MigrationTests
{
    private const string ConnectionString = "Data Source=:memory:;Foreign Keys=True";
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset Time = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string SchemaSql = "SELECT json_array(type, name, tbl_name, sql) FROM sqlite_schema ORDER BY type, name";
    private const string OldTablesSql = "SELECT json_array(type, name, rootpage, CASE WHEN name != 'Nodes' THEN sql END) FROM sqlite_schema WHERE tbl_name NOT LIKE 'Probe%' AND tbl_name NOT LIKE 'TagRule%' ORDER BY type, name";
    private const string DataSql = """
        SELECT json_array(Id, Name, DeliverySecret) FROM Users
        UNION ALL SELECT json_array(UserId, GroupId, RemoteUserName, Method, Password) FROM Memberships
        UNION ALL SELECT json_array(Id, GroupId, Name, Uuid, Host, Port, EndpointVersion) FROM Nodes
        UNION ALL SELECT json_array(NodeId, IsIdentityPsk, Position, Value) FROM NodeValues
        """;

    private static async Task<StorageDatabase> CreateAsync(SqliteConnection connection, params IInterceptor[] interceptors)
    {
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).AddInterceptors(interceptors).Options);
        await store.InitializeAsync();
        await store.WriteAsync(async db =>
        {
            db.Users.AddRange(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "a" }, new UserRecord { Id = 2, Name = "bob", DeliverySecret = "b" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha" });
            db.Memberships.Add(new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "pw" });
            db.Nodes.AddRange(
                new NodeRecord { Id = 1, GroupId = 1, Name = "one", Uuid = Guid.CreateVersion7(), Host = "192.0.2.1", Port = 1, Values = { new NodeValueRecord { Value = "tag" } } },
                new NodeRecord { Id = 2, GroupId = 1, Name = "two", Uuid = Guid.CreateVersion7(), Host = "192.0.2.2", Port = 2 });
            await db.Revisions.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Revision, 42L));
        });
        return store;
    }

    private static Task RewindToV15Async(SqliteConnection connection, string extraSql = "") =>
        ExecuteAsync(connection, TestDatabase.DropProbeTablesSql + "ALTER TABLE Nodes DROP COLUMN TcpFastOpen; UPDATE Revisions SET SchemaVersion = 15;" + extraSql);

    private static async Task ExecuteAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> ReadAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(reader.GetString(0));
        return [.. rows];
    }

    private static Task<string[]> CountProbeRowsAsync(SqliteConnection connection) => ReadAsync(connection, """
        SELECT json_array((SELECT COUNT(*) FROM Probes), (SELECT COUNT(*) FROM ProbeRuns),
            (SELECT COUNT(*) FROM ProbeResults), (SELECT COUNT(*) FROM ProbeNodeStates))
        """);

    [Test]
    public async Task UpgradeAddsEmptyProbeTablesAndMatchesFreshSchema()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        var commands = new CommandRecorder();
        using var store = await CreateAsync(connection, commands);
        var fresh = await TestDatabase.ReadSchemaAsync(connection);
        await RewindToV15Async(connection);
        var oldTables = await ReadAsync(connection, OldTablesSql);
        var data = await ReadAsync(connection, DataSql);
        commands.Texts.Clear();

        await store.UpgradeAsync();

        await Assert.That((await TestDatabase.ReadSchemaAsync(connection)).SequenceEqual(fresh)).IsTrue();
        // Unchanged root pages prove that no existing table or index was rebuilt.
        await Assert.That((await ReadAsync(connection, OldTablesSql)).SequenceEqual(oldTables)).IsTrue();
        await Assert.That((await ReadAsync(connection, DataSql)).SequenceEqual(data)).IsTrue();
        await Assert.That(commands.Texts.Any(x => x.Contains("VACUUM", StringComparison.OrdinalIgnoreCase))).IsFalse();
        await Assert.That((await CountProbeRowsAsync(connection)).Single()).IsEqualTo("[0,0,0,0]");
        await Assert.That(await ReadAsync(connection, "SELECT name FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEmpty();
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        await Assert.That(await store.GetRevisionAsync()).IsEqualTo(42L);
    }

    [Test]
    public async Task UpgradeFromV16MigratesOnlyTfoTagsAndKeepsProbeHistory()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        var fresh = await TestDatabase.ReadSchemaAsync(connection);
        await ExecuteAsync(connection, $"""
            DROP TABLE TagRuleConditions;
            DROP TABLE TagRules;
            ALTER TABLE Nodes DROP COLUMN TcpFastOpen;
            UPDATE Revisions SET SchemaVersion = 16;
            INSERT INTO NodeValues VALUES (1, 0, 1, 'tFo'), (1, 0, 2, 'other'), (1, 0, 3, 'TFO'),
                (2, 1, 0, 'TFO'), (2, 0, 1, 'TFO2');
            INSERT INTO Probes (Id, OwnerUserId, Name, TokenHash, CreatedAt) VALUES (1, 1, 'probe', '{Hash}', 0);
            INSERT INTO ProbeRuns VALUES (1, 1, 100, 100, 1, 0);
            INSERT INTO ProbeResults VALUES (1, 1, 0, 42, 1, NULL);
            INSERT INTO ProbeNodeStates VALUES (1, 1, 0, '{Hash}', 0, 100, 100, 0, 42, 1, NULL);
            """);
        var oldTables = await ReadAsync(connection, OldTablesSql);

        await store.UpgradeAsync();

        await Assert.That((await TestDatabase.ReadSchemaAsync(connection)).SequenceEqual(fresh)).IsTrue();
        await Assert.That((await ReadAsync(connection, OldTablesSql)).SequenceEqual(oldTables)).IsTrue();
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        var nodes = await store.ReadAsync(db => db.Nodes.OrderBy(x => x.Id).ToArrayAsync());
        await Assert.That((nodes[0].TcpFastOpen, nodes[0].EndpointVersion)).IsEqualTo((true, 1L));
        await Assert.That((nodes[1].TcpFastOpen, nodes[1].EndpointVersion)).IsEqualTo((false, 0L));
        var list = await new NodeDatabase(store.Options).ListAsync(null);
        await Assert.That(list[0].Tags.SequenceEqual(["tag", "other"])).IsTrue();
        await Assert.That(list[1].Tags.Single()).IsEqualTo("TFO2");
        await Assert.That(list[1].IdentityPsks.Single()).IsEqualTo("TFO");
        await Assert.That((await CountProbeRowsAsync(connection)).Single()).IsEqualTo("[1,1,1,1]");
        await Assert.That(await store.ReadAsync(db => db.ProbeResults.Select(x => x.TcpLatencyMs).SingleAsync())).IsEqualTo(42);
        await Assert.That(await store.ReadAsync(db => db.ProbeNodeStates.Select(x => x.EndpointVersion).SingleAsync())).IsEqualTo(0L);
        await Assert.That(await ReadAsync(connection, "PRAGMA foreign_key_check")).IsEmpty();
    }

    [Test]
    public async Task LateFailureRollsBackV17ColumnAndTagChanges()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await ExecuteAsync(connection, """
            DROP TABLE TagRuleConditions;
            DROP TABLE TagRules;
            ALTER TABLE Nodes DROP COLUMN TcpFastOpen;
            UPDATE Revisions SET SchemaVersion = 16;
            UPDATE NodeValues SET Value = 'tfo';
            CREATE TRIGGER FailUpgrade BEFORE UPDATE OF SchemaVersion ON Revisions WHEN NEW.SchemaVersion = 17
            BEGIN SELECT RAISE(ABORT, 'late migration failure'); END;
            """);
        var schema = await ReadAsync(connection, SchemaSql);
        var data = await ReadAsync(connection, DataSql);

        await Assert.That(() => store.UpgradeAsync()).Throws<SqliteException>();

        await Assert.That((await ReadAsync(connection, SchemaSql)).SequenceEqual(schema)).IsTrue();
        await Assert.That((await ReadAsync(connection, DataSql)).SequenceEqual(data)).IsTrue();
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(16);
    }

    [Test]
    public async Task LateFailureLeavesV15SchemaAndDataIntact()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await RewindToV15Async(connection, """
            CREATE TRIGGER FailUpgrade BEFORE UPDATE OF SchemaVersion ON Revisions WHEN NEW.SchemaVersion = 16
            BEGIN SELECT RAISE(ABORT, 'late migration failure'); END;
            """);
        var schema = await ReadAsync(connection, SchemaSql);
        var data = await ReadAsync(connection, DataSql);

        var error = await Assert.That(() => store.UpgradeAsync()).Throws<SqliteException>();

        await Assert.That(error!.Message).Contains("late migration failure");
        await Assert.That((await ReadAsync(connection, SchemaSql)).SequenceEqual(schema)).IsTrue();
        await Assert.That((await ReadAsync(connection, DataSql)).SequenceEqual(data)).IsTrue();
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(15);
    }

    [Test]
    public async Task ConcurrentOpenersUpgradeV15Once()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, ApplicationDatabase.DefaultFileName);
            await using (var connection = new SqliteConnection($"Data Source={path};Foreign Keys=True;Pooling=False"))
            {
                using var initial = await CreateAsync(connection);
                await RewindToV15Async(connection);
            }

            var stores = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ApplicationDatabase.OpenAsync(directory.FullName))));

            foreach (var store in stores)
                await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            await Assert.That(await stores[0].ReadAsync(db => db.Nodes.CountAsync())).IsEqualTo(2);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    [Arguments("DROP INDEX IX_Probes_Name; CREATE INDEX IX_Probes_Name ON Probes (Name);")]
    [Arguments("DROP INDEX IX_Probes_Name; CREATE UNIQUE INDEX IX_Probes_Name ON Probes (Name COLLATE NOCASE);")]
    [Arguments("DROP INDEX IX_Probes_TokenHash;")]
    [Arguments("DROP INDEX IX_ProbeRuns_ProbeId_StartedAt; CREATE INDEX IX_ProbeRuns_ProbeId_StartedAt ON ProbeRuns (StartedAt, ProbeId);")]
    [Arguments("DROP INDEX IX_ProbeResults_NodeId_RunId; CREATE INDEX IX_ProbeResults_NodeId_RunId ON ProbeResults (NodeId);")]
    [Arguments("ALTER TABLE ProbeNodeStates RENAME COLUMN LastSuccessAt TO LastUpAt;")]
    [Arguments("ALTER TABLE Probes ADD COLUMN ExpectedIntervalSeconds INTEGER NOT NULL DEFAULT 0;")]
    [Arguments("DROP TABLE ProbeResults; CREATE TABLE ProbeResults (RunId INTEGER NOT NULL, NodeId INTEGER NOT NULL, TcpOutcome INTEGER NOT NULL, TcpLatencyMs INTEGER NULL, UdpOutcome INTEGER NOT NULL, UdpLatencyMs INTEGER NULL, PRIMARY KEY (RunId, NodeId)); CREATE INDEX IX_ProbeResults_NodeId_RunId ON ProbeResults (NodeId, RunId);")]
    public async Task RejectsUnexpectedProbeSchema(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await ExecuteAsync(connection, sql);
        await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("0, 0", true)]
    [Arguments("0, 15", true)]
    [Arguments("0, NULL", false)]
    [Arguments("0, -1", false)]
    [Arguments("0, 2147483647", true)]
    [Arguments("0, 2147483648", false)]
    [Arguments("0, 'abc'", false)]
    [Arguments("0, 1.5", false)]
    [Arguments("0, X'00'", false)]
    [Arguments("'abc', NULL", false)]
    [Arguments("1.5, NULL", false)]
    [Arguments("X'01', NULL", false)]
    [Arguments("1, NULL", true)]
    [Arguments("5, NULL", true)]
    [Arguments("1, 0", false)]
    [Arguments("4, 20", false)]
    [Arguments("6, NULL", false)]
    [Arguments("-1, NULL", false)]
    [Arguments("NULL, NULL", false)]
    public async Task LatencyIsStoredExactlyWhenTheTestSucceeded(string values, bool valid)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await ExecuteAsync(connection, $"""
            INSERT INTO Probes (Id, OwnerUserId, Name, TokenHash, CreatedAt) VALUES (1, 1, 'probe', '{Hash}', 0);
            INSERT INTO ProbeRuns VALUES (1, 1, 100, NULL, 1, 0);
            """);
        string[] inserts =
        [
            $"INSERT INTO ProbeResults VALUES (1, 1, {values}, 1, NULL)",
            $"INSERT INTO ProbeResults VALUES (1, 2, 1, NULL, {values})",
            $"INSERT INTO ProbeNodeStates VALUES (1, 1, 0, '{Hash}', 0, 100, NULL, {values}, 1, NULL)",
            $"INSERT INTO ProbeNodeStates VALUES (1, 2, 0, '{Hash}', 0, 100, NULL, 1, NULL, {values})",
        ];
        foreach (string insert in inserts)
        {
            if (valid)
                await ExecuteAsync(connection, insert);
            else
                await Assert.That(() => ExecuteAsync(connection, insert)).Throws<SqliteException>();
        }
    }

    [Test]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'two', 'ABCDEF6789abcdef0123456789abcdef0123456789abcdef0123456789abcdef', 3, 0)")]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'two', 'abc', 3, 0)")]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'two', '1' || substr('" + Hash + "', 2), 0, 0)")]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'two', '1' || substr('" + Hash + "', 2), 101, 0)")]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'probe', '1' || substr('" + Hash + "', 2), 3, 0)")]
    [Arguments("INSERT INTO Probes VALUES (2, 1, 'two', '" + Hash + "', 3, 0)")]
    [Arguments("INSERT INTO ProbeRuns VALUES (2, 1, 100, 99, 1, 1)")]
    [Arguments("INSERT INTO ProbeRuns VALUES (2, 1, 100, NULL, 0, 0)")]
    [Arguments("INSERT INTO ProbeRuns VALUES (2, 1, 100, NULL, 2, 1)")]
    [Arguments("INSERT INTO ProbeRuns VALUES (2, 1, 100, NULL, 1, 2)")]
    [Arguments("INSERT INTO ProbeNodeStates VALUES (1, 1, -1, '" + Hash + "', 0, 100, NULL, 1, NULL, 1, NULL)")]
    [Arguments("INSERT INTO ProbeNodeStates VALUES (1, 1, 0, '" + Hash + "', -1, 100, NULL, 1, NULL, 1, NULL)")]
    [Arguments("INSERT INTO ProbeNodeStates VALUES (1, 1, 0, '', 0, 100, NULL, 1, NULL, 1, NULL)")]
    public async Task RejectsInvalidProbeRows(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await ExecuteAsync(connection, $"""
            INSERT INTO Probes (Id, OwnerUserId, Name, TokenHash, CreatedAt) VALUES (1, 1, 'probe', '{Hash}', 0);
            INSERT INTO ProbeRuns VALUES (1, 1, 100, 100, 1, 0);
            """);
        var error = await Assert.That(() => ExecuteAsync(connection, sql)).Throws<SqliteException>();
        await Assert.That(error!.SqliteErrorCode).IsEqualTo(19);
    }

    [Test]
    [Arguments("Probes", "DownConsecutiveFailures")]
    [Arguments("Probes", "CreatedAt")]
    [Arguments("ProbeRuns", "StartedAt")]
    [Arguments("ProbeRuns", "CompletedAt")]
    [Arguments("ProbeNodeStates", "EndpointVersion")]
    [Arguments("ProbeNodeStates", "ConsecutiveFailures")]
    [Arguments("ProbeNodeStates", "LastObservedAt")]
    [Arguments("ProbeNodeStates", "LastSuccessAt")]
    public async Task NumbersAndTimesRejectOtherStorageClassesAndRanges(string table, string column)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await SeedProbeRowsAsync(connection);
        // Every column but EndpointVersion, which is a 64-bit integer in C#, has a smaller maximum than a 64-bit integer.
        string[] invalid = column == "EndpointVersion" ? ["-1"] : ["-1", "9223372036854775807"];
        foreach (string value in invalid.Concat(["'abc'", "1.5", "X'00'"]))
            await ExpectConstraintFailureAsync(connection, $"UPDATE {table} SET {column} = {value}");
        if (column == "ConsecutiveFailures")
        {
            await ExecuteAsync(connection, "UPDATE ProbeNodeStates SET ConsecutiveFailures = 2147483647");
            await ExpectConstraintFailureAsync(connection, "UPDATE ProbeNodeStates SET ConsecutiveFailures = 2147483648");
        }
    }

    [Test]
    [Arguments("Probes", "TokenHash")]
    [Arguments("ProbeNodeStates", "CredentialHash")]
    public async Task HashesRejectHiddenBytesAndOtherStorageClasses(string table, string column)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await SeedProbeRowsAsync(connection);
        // SQLite reports a length of 64 for the first value, which has 66 bytes.
        await Assert.That((await ReadAsync(connection, $"SELECT json_array(length('{Hash}' || char(0) || 'x'))")).Single()).IsEqualTo("[64]");
        foreach (string value in new[] { $"'{Hash}' || char(0) || 'x'", $"CAST('{Hash}' AS BLOB)", $"upper('{Hash}')", $"substr('{Hash}', 2)", "1", "''" })
            await ExpectConstraintFailureAsync(connection, $"UPDATE {table} SET {column} = {value}");
    }

    [Test]
    [Arguments("ProbeResults", "TcpLatencyMs BETWEEN 0 AND 2147483647", "TcpLatencyMs >= 0")]
    [Arguments("ProbeResults", "CHECK (typeof(UdpOutcome)", "CHECK (1 OR typeof(UdpOutcome)")]
    [Arguments("ProbeRuns", "AND (IPv4 = 1 OR IPv6 = 1)", "")]
    [Arguments("ProbeRuns", "PRIMARY KEY", "PRIMARY KEY AUTOINCREMENT")]
    [Arguments("TagRules", "PRIMARY KEY", "PRIMARY KEY AUTOINCREMENT")]
    [Arguments("TagRules", "BETWEEN 1 AND 512", "BETWEEN 0 AND 512")]
    [Arguments("TagRuleConditions", "Kind IN (0, 1, 2, 3)", "Kind >= 0")]
    [Arguments("TagRuleConditions", "ON DELETE RESTRICT", "ON DELETE CASCADE")]
    [Arguments("Probes", "AND length(CAST(TokenHash AS BLOB)) = 64", "")]
    [Arguments("Probes", "INTEGER NOT NULL DEFAULT 3", "INTEGER NOT NULL")]
    [Arguments("ProbeNodeStates", "CONSTRAINT \"CK_ProbeNodeStates_EndpointVersion\"", "CHECK (1), -- CONSTRAINT \"CK_ProbeNodeStates_EndpointVersion\"")]
    public async Task RejectsWeakenedConstraintsWithTheExpectedNames(string table, string original, string replacement)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        string sql = (await ReadAsync(connection, $"SELECT sql FROM sqlite_schema WHERE name = '{table}'")).Single();
        var indexes = await ReadAsync(connection, $"SELECT sql FROM sqlite_schema WHERE type = 'index' AND tbl_name = '{table}' AND sql IS NOT NULL");
        await Assert.That(sql).Contains(original);

        // Recreating the unchanged table is accepted even with different line breaks, so only the replacement matters.
        await ExecuteAsync(connection, $"PRAGMA foreign_keys = OFF; DROP TABLE {table}; {sql.ReplaceLineEndings("\n\n")}; {string.Join(';', indexes)}");
        await store.UpgradeAsync();
        await ExecuteAsync(connection, $"DROP TABLE {table}; {sql.Replace(original, replacement)}; {string.Join(';', indexes)}");
        await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();
    }

    private static Task SeedProbeRowsAsync(SqliteConnection connection) => ExecuteAsync(connection, $"""
        INSERT INTO Probes (Id, OwnerUserId, Name, TokenHash, CreatedAt) VALUES (1, 1, 'probe', '{Hash}', 0);
        INSERT INTO ProbeRuns (Id, ProbeId, StartedAt, IPv4, IPv6) VALUES (1, 1, 100, 1, 0);
        INSERT INTO ProbeNodeStates VALUES (1, 1, 0, '{Hash}', 0, 100, NULL, 1, NULL, 1, NULL);
        """);

    private static async Task ExpectConstraintFailureAsync(SqliteConnection connection, string sql)
    {
        var error = await Assert.That(() => ExecuteAsync(connection, sql)).Throws<SqliteException>().Because(sql);
        await Assert.That(error!.Message).Contains("CHECK constraint failed");
    }

    [Test]
    [Arguments("DELETE FROM ProbeRuns WHERE Id = 1", "[2,1,1,2]")]
    [Arguments("DELETE FROM Nodes WHERE Id = 1", "[2,2,1,1]")]
    [Arguments("DELETE FROM Probes WHERE Id = 1", "[1,1,1,0]")]
    [Arguments("DELETE FROM Users WHERE Id = 1", "[1,1,1,0]")]
    [Arguments("DELETE FROM Groups WHERE Id = 1", "[2,2,0,0]")]
    public async Task DeletesCascadeToProbeData(string sql, string remaining)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await store.WriteAsync(async db =>
        {
            db.Probes.AddRange(
                new ProbeRecord { Id = 1, OwnerUserId = 1, Name = "one", TokenHash = Hash, CreatedAt = Time },
                new ProbeRecord { Id = 2, OwnerUserId = 2, Name = "two", TokenHash = new string('a', 64), DownConsecutiveFailures = 5, CreatedAt = Time });
            db.ProbeRuns.AddRange(
                new ProbeRunRecord { Id = 1, ProbeId = 1, StartedAt = Time, IPv4 = true },
                new ProbeRunRecord { Id = 2, ProbeId = 2, StartedAt = Time, IPv6 = true });
            await db.SaveChangesAsync();
            db.ProbeResults.AddRange(
                new ProbeResultRecord { RunId = 1, NodeId = 1, TcpLatencyMs = 0, UdpLatencyMs = 1 },
                new ProbeResultRecord { RunId = 2, NodeId = 2, TcpLatencyMs = 0, UdpOutcome = ProbeOutcome.Timeout });
            db.ProbeNodeStates.AddRange(
                new ProbeNodeStateRecord { ProbeId = 1, NodeId = 1, CredentialHash = Hash, LastObservedAt = Time, LastTcpLatencyMs = 0, LastUdpLatencyMs = 1 },
                new ProbeNodeStateRecord { ProbeId = 1, NodeId = 2, CredentialHash = Hash, LastObservedAt = Time, LastTcpLatencyMs = 0, LastUdpLatencyMs = 1 });
        });
        await Assert.That((await ReadAsync(connection, "SELECT json_array(DownConsecutiveFailures) FROM Probes ORDER BY Id")).SequenceEqual(["[3]", "[5]"])).IsTrue();

        await ExecuteAsync(connection, sql);

        await Assert.That((await CountProbeRowsAsync(connection)).Single()).IsEqualTo(remaining);
        await Assert.That(await ReadAsync(connection, "SELECT \"table\" FROM pragma_foreign_key_check")).IsEmpty();
    }

    [Test]
    public async Task EfCoreDoesNotReplaceAnInvalidThresholdWithTheDefault()
    {
        await using var connection = new SqliteConnection(ConnectionString);
        using var store = await CreateAsync(connection);
        await Assert.That(() => store.WriteAsync(db =>
        {
            db.Probes.Add(new ProbeRecord { OwnerUserId = 1, Name = "probe", TokenHash = Hash, DownConsecutiveFailures = 0, CreatedAt = Time });
            return Task.CompletedTask;
        })).Throws<DbUpdateException>();
    }

    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Texts.Add(command.CommandText);
            return new(result);
        }
    }
}
