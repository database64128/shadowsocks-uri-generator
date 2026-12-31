using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;

namespace ShadowsocksUriGenerator.Tests;

public sealed class SqliteV15MigrationTests
{
    private static readonly Guid OriginalUuid = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");

    private static async Task<StorageDatabase> CreateAsync(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "owner", DeliverySecret = "secret" });
            db.Groups.AddRange(new GroupRecord { Id = 2, Name = "second" }, new GroupRecord { Id = 1, Name = "first" });
            return Task.CompletedTask;
        });
        return store;
    }

    private static async Task SeedV14Async(SqliteConnection connection, string extraSql = "")
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {TestDatabase.RecreateV14NodesSql}
            UPDATE Revisions SET SchemaVersion = 14, Revision = 42;
            INSERT INTO Nodes (GroupId, Name, Uuid, Host, Port, Deactivated, OwnerUserId) VALUES
                (2, 'A', '{OriginalUuid:D}', 'second.example', 2001, 0, NULL),
                (1, 'a', '{OriginalUuid.ToString("D").ToUpperInvariant()}', 'lower.example', 1002, 0, NULL),
                (1, 'A', '{OriginalUuid:D}', 'upper.example', 1001, 1, 1),
                (1, 'b', '', 'empty.example', 1003, 0, NULL),
                (1, 'c', '{Guid.Empty:D}', 'zero.example', 1004, 0, NULL),
                (1, 'd', 'invalid', 'invalid.example', 1005, 0, NULL);
            UPDATE Nodes SET Plugin = 'p', PluginVersion = 'v', PluginOpts = 'o', PluginArguments = 'a' WHERE Port = 1001;
            INSERT INTO NodeValues VALUES
                (1, 'A', 1, 9, 'psk2'), (1, 'A', 0, 3, 'tag'), (1, 'A', 1, 3, 'psk1'),
                (1, 'a', 0, 0, 'lower'), (2, 'A', 0, 0, 'other');
            {extraSql}
            """;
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

    // Include implicit indexes and preserve the exact SQL, including whitespace and identifier quoting.
    private const string SchemaSql = "SELECT json_array(type, name, tbl_name, sql) FROM sqlite_schema ORDER BY type, name";

    [Test]
    public async Task UpgradePreservesValuesRepairsUuidsInBinaryOrderAndMatchesFreshSchema()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var fresh = await TestDatabase.ReadSchemaAsync(connection);
        await SeedV14Async(connection);
        await store.UpgradeAsync();

        await Assert.That((await TestDatabase.ReadSchemaAsync(connection)).SequenceEqual(fresh)).IsTrue();
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        await Assert.That(await store.GetRevisionAsync()).IsEqualTo(42L);
        await Assert.That(await ReadAsync(connection, "PRAGMA foreign_key_check")).IsEmpty();
        await Assert.That(await ReadAsync(connection, "SELECT name FROM sqlite_schema WHERE name = 'sqlite_sequence'")).IsEmpty();

        var nodes = await store.ReadAsync(db => db.Nodes.OrderBy(x => x.Id).ToArrayAsync());
        await Assert.That(nodes.Select(x => x.Id).SequenceEqual([1, 2, 3, 4, 5, 6])).IsTrue();
        await Assert.That(nodes.Select(x => x.Port).SequenceEqual([1001, 1002, 1003, 1004, 1005, 2001])).IsTrue();
        await Assert.That(nodes.All(x => x.EndpointVersion == 0)).IsTrue();
        await Assert.That(nodes[0].Uuid).IsEqualTo(OriginalUuid);
        await Assert.That(nodes.Skip(1).All(x => x.Uuid.Version == 7)).IsTrue();
        await Assert.That(nodes.Select(x => x.Uuid).Distinct().Count()).IsEqualTo(6);
        var uuids = await ReadAsync(connection, "SELECT Uuid FROM Nodes ORDER BY Id");
        await Assert.That(uuids.SequenceEqual(nodes.Select(x => x.Uuid.ToString("D").ToUpperInvariant()))).IsTrue();

        var list = await new NodeDatabase(store.Options).ListAsync(null);
        var first = list.Single(x => x.Group == "first" && x.Name == "A");
        await Assert.That(first.Host).IsEqualTo("upper.example");
        await Assert.That(first.Deactivated).IsTrue();
        await Assert.That(first.Owner).IsEqualTo("owner");
        await Assert.That((first.Plugin, first.PluginVersion, first.PluginOptions, first.PluginArguments)).IsEqualTo(("p", "v", "o", "a"));
        await Assert.That(first.Tags.Single()).IsEqualTo("tag");
        await Assert.That(first.IdentityPsks.SequenceEqual(["psk1", "psk2"])).IsTrue();
        await Assert.That(list.Single(x => x.Name == "a").Tags.Single()).IsEqualTo("lower");
        await Assert.That(list.Single(x => x.Group == "second").Tags.Single()).IsEqualTo("other");
        await store.UpgradeAsync();
        await Assert.That((await ReadAsync(connection, "SELECT Uuid FROM Nodes ORDER BY Id")).SequenceEqual(uuids)).IsTrue();

        await Assert.That(() => store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE Nodes SET Name = 'A' WHERE Id = 2"))).Throws<SqliteException>();
        await Assert.That(() => store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE Nodes SET Uuid = (SELECT Uuid FROM Nodes WHERE Id = 1) WHERE Id = 6"))).Throws<SqliteException>();
        await store.ExecuteAsync(db => db.Groups.Where(x => x.Id == 1).ExecuteDeleteAsync());
        await Assert.That(await store.ReadAsync(db => db.NodeValues.Select(x => x.Value).SingleAsync())).IsEqualTo("other");
    }

    [Test]
    public async Task ReopeningV15RepairsCaseVariantsWithoutCollidingWithTheUniqueIndex()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        await SeedV14Async(connection);
        await store.UpgradeAsync();
        await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
            UPDATE Nodes SET Uuid = lower(Uuid) WHERE Id = 1;
            UPDATE Nodes SET Uuid = (SELECT upper(Uuid) FROM Nodes WHERE Id = 1) WHERE Id = 2;
            """));
        await store.UpgradeAsync();
        var repaired = await store.ReadAsync(db => db.Nodes.SingleAsync(x => x.Uuid == OriginalUuid));
        await Assert.That(repaired.Id).IsEqualTo(1);
        await Assert.That((await store.FindNodeAsync("first", "a"))!.Uuid.Version).IsEqualTo(7);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OrphanOrLateFailureLeavesV14SchemaAndDataIntact(bool orphan)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        await SeedV14Async(connection, orphan ? """
            PRAGMA foreign_keys = OFF;
            INSERT INTO NodeValues VALUES (1, 'missing', 0, 0, 'orphan');
            PRAGMA foreign_keys = ON;
            """ : """
            CREATE TRIGGER FailUpgrade BEFORE UPDATE OF SchemaVersion ON Revisions WHEN NEW.SchemaVersion = 15
            BEGIN SELECT RAISE(ABORT, 'late migration failure'); END;
            """);
        const string nodesSql = """
            SELECT json_array(GroupId, Name, Uuid, Host, Port, Plugin, PluginVersion, PluginOpts, PluginArguments, Deactivated, OwnerUserId)
            FROM Nodes ORDER BY GroupId, Name
            """;
        const string valuesSql = "SELECT json_array(GroupId, NodeName, IsIdentityPsk, Position, Value) FROM NodeValues ORDER BY rowid";
        var schema = await ReadAsync(connection, SchemaSql);
        var nodes = await ReadAsync(connection, nodesSql);
        var values = await ReadAsync(connection, valuesSql);
        if (orphan)
            await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();
        else
        {
            var error = await Assert.That(() => store.UpgradeAsync()).Throws<SqliteException>();
            await Assert.That(error!.Message).Contains("late migration failure");
        }
        await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(14);
        await Assert.That(await store.GetRevisionAsync()).IsEqualTo(42L);
        await Assert.That((await ReadAsync(connection, SchemaSql)).SequenceEqual(schema)).IsTrue();
        await Assert.That((await ReadAsync(connection, nodesSql)).SequenceEqual(nodes)).IsTrue();
        await Assert.That((await ReadAsync(connection, valuesSql)).SequenceEqual(values)).IsTrue();
    }

    [Test]
    [Arguments("IX_Nodes_GroupId_Name", "UNIQUE", "(Name, GroupId)")]
    [Arguments("IX_Nodes_GroupId_Name", "UNIQUE", "(GroupId, Name DESC)")]
    [Arguments("IX_Nodes_GroupId_Name", "UNIQUE", "(GroupId, Name COLLATE NOCASE)")]
    [Arguments("IX_Nodes_GroupId_Name", "UNIQUE", "(GroupId, Name, Id)")]
    [Arguments("IX_Nodes_Uuid", "", "(Uuid)")]
    [Arguments("IX_Nodes_Uuid", "UNIQUE", "(Uuid) WHERE Deactivated = 0")]
    [Arguments("IX_Nodes_Uuid", "UNIQUE", "(lower(Uuid))")]
    [Arguments("IX_Nodes_OwnerUserId", "", "(GroupId)")]
    public async Task RejectsIncorrectNodeIndexes(string name, string unique, string definition)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP INDEX {name}; CREATE {unique} INDEX {name} ON Nodes {definition};";
        await command.ExecuteNonQueryAsync();
        await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();
    }

    [Test]
    public async Task ConcurrentOpenersRecheckV14AfterTakingTheWriterLock()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, ApplicationDatabase.DefaultFileName);
            string connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Pooling = false }.ToString();
            await using (var connection = new SqliteConnection(connectionString))
            {
                using var initial = await CreateAsync(connection);
                await SeedV14Async(connection);
            }

            const int count = 4;
            var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString)
                .AddInterceptors(new WriterGate(count)).Options;
            var snapshots = await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
            {
                using var store = new StorageDatabase(options);
                await store.UpgradeAsync();
                return await store.ReadAsync(db => db.Nodes.OrderBy(x => x.Id).Select(x => x.Uuid).ToArrayAsync());
            })));
            await Assert.That(snapshots[0].Distinct().Count()).IsEqualTo(6);
            await Assert.That(snapshots.All(x => x.SequenceEqual(snapshots[0]))).IsTrue();
            using var reopened = await ApplicationDatabase.OpenAsync(directory.FullName);
            await Assert.That(await reopened.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(5);
            await Assert.That(await reopened.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    // All callers must finish their v14 read before any can acquire the SQLite writer lock.
    private sealed class WriterGate(int remaining) : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref remaining) == 0)
                _ready.SetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            return result;
        }
    }
}
