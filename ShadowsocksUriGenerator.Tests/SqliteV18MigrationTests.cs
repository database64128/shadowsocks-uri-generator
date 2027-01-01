using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class SqliteV18MigrationTests
{
    private const string Rewind = TestDatabase.DropRuleTablesSql + "UPDATE Revisions SET SchemaVersion = 17;";

    [Test]
    public async Task UpgradePreservesTheV17DataAndCreatesExactlyTheFreshSchema()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync();
        await fixture.Nodes.AddAsync("alpha", "node", "192.0.2.1", 80, null, null, null, null, "alice",
            ["third", "TFO", "first"], ["third", "TFO"], tcpFastOpen: true);
        var (_, hash) = await fixture.AddProbeAsync();
        await fixture.ProbeAsync(hash, ProbeOutcome.Success, ProbeOutcome.Timeout);
        var store = fixture.Store;
        await using var db = new StorageContext(store.Options);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var fresh = await TestDatabase.ReadSchemaAsync(connection);
        await db.Database.ExecuteSqlRawAsync(Rewind);
        // The only difference from v17 is the two new tables. Include every old column and the physical order of values.
        async Task<string[]> SnapshotAsync()
        {
            var result = new List<string>();
            foreach (string name in new[] { "Users", "Groups", "Memberships", "Nodes", "NodeValues", "Probes", "ProbeRuns", "ProbeResults", "ProbeNodeStates" })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM {name} ORDER BY rowid";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    result.Add(name + string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue)));
            }
            return [.. result];
        }
        var before = await SnapshotAsync();
        long revision = await store.GetRevisionAsync();
        await store.UpgradeAsync();
        await Assert.That((await TestDatabase.ReadSchemaAsync(connection)).SequenceEqual(fresh)).IsTrue();
        await Assert.That((await SnapshotAsync()).SequenceEqual(before)).IsTrue();
        await Assert.That(await store.GetRevisionAsync()).IsEqualTo(revision);
        await Assert.That((await db.Revisions.SingleAsync()).SchemaVersion).IsEqualTo(18);
        await Assert.That(await db.TagRules.CountAsync() + await db.TagRuleConditions.CountAsync()).IsEqualTo(0);
        await db.Database.ExecuteSqlRawAsync("PRAGMA query_only=ON");
        await store.UpgradeAsync();
    }

    [Test]
    public async Task LateFailureRollsBackTheWholeMigrationAndAllowsRetry()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await using var db = new StorageContext(fixture.Store.Options);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await db.Database.ExecuteSqlRawAsync(Rewind + """
            CREATE TRIGGER FailUpgrade BEFORE UPDATE OF SchemaVersion ON Revisions WHEN NEW.SchemaVersion = 18
            BEGIN SELECT RAISE(ABORT, 'late migration failure'); END;
            """);
        var schema = await TestDatabase.ReadSchemaAsync(connection);
        var error = await Assert.That(() => fixture.Store.UpgradeAsync()).Throws<SqliteException>();
        await Assert.That(error!.Message).Contains("late migration failure");
        await Assert.That((await TestDatabase.ReadSchemaAsync(connection)).SequenceEqual(schema)).IsTrue();
        await Assert.That(await db.Revisions.Select(x => x.SchemaVersion).SingleAsync()).IsEqualTo(17);
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER FailUpgrade");
        await fixture.Store.UpgradeAsync();
        await Assert.That(await db.Revisions.Select(x => x.SchemaVersion).SingleAsync()).IsEqualTo(18);
    }

    [Test]
    public async Task ConcurrentConnectionsUpgradeOnce()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync(Rewind + """
                CREATE TABLE Upgrades (Version INTEGER);
                CREATE TRIGGER CountUpgrade AFTER UPDATE OF SchemaVersion ON Revisions
                BEGIN INSERT INTO Upgrades VALUES (NEW.SchemaVersion); END;
                """));
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => fixture.Store.UpgradeAsync())));
            await using var db = new StorageContext(fixture.Store.Options);
            await Assert.That(await db.Database.SqlQueryRaw<int>("SELECT Version AS Value FROM Upgrades").SingleAsync()).IsEqualTo(18);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    [Arguments("DROP INDEX IX_TagRules_Tag")]
    [Arguments("CREATE UNIQUE INDEX OneRulePerTag ON TagRules(Tag)")]
    [Arguments("CREATE UNIQUE INDEX OneKindPerRule ON TagRuleConditions(RuleId, Kind)")]
    [Arguments("DROP INDEX IX_TagRules_Tag; CREATE INDEX IX_TagRules_Tag ON TagRules(Tag COLLATE NOCASE)")]
    [Arguments("DROP INDEX IX_TagRuleConditions_ProbeId; CREATE INDEX IX_TagRuleConditions_ProbeId ON TagRuleConditions(Kind)")]
    [Arguments("ALTER TABLE TagRules ADD COLUMN Extra TEXT")]
    [Arguments("ALTER TABLE TagRuleConditions RENAME COLUMN RuleId TO OtherId")]
    public async Task RejectsSchemaDrift(string sql)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync(sql));
        await Assert.That(() => fixture.Store.UpgradeAsync()).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("'   '")]
    [Arguments("'a' || char(0)")]
    [Arguments("X'313233'")]
    public async Task RejectsInvalidRuleTags(string value)
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await using var db = new StorageContext(fixture.Store.Options);
        string sql = $"INSERT INTO TagRules(Tag) VALUES ({value})";
        var error = await Assert.That(() => db.Database.ExecuteSqlRawAsync(sql)).Throws<SqliteException>();
        await Assert.That(error!.Message).Contains("CK_TagRules_Tag");
    }

    [Test]
    public async Task TagCheckRejectsRawIntegersButTextAffinityConvertsNumericInput()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await using var db = new StorageContext(fixture.Store.Options);
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TagRuleRecord))!;
        string check = entity.GetCheckConstraints().Single(x => x.Name == "CK_TagRules_Tag").Sql;
        string sql = $"SELECT ({check}) AS Value FROM (SELECT 123 AS Tag)";
        await Assert.That(await db.Database.SqlQueryRaw<int>(sql).SingleAsync()).IsEqualTo(0);

        // SQLite applies TEXT affinity before checking a value inserted into the v18 table.
        await db.Database.ExecuteSqlRawAsync("INSERT INTO TagRules(Tag) VALUES (123)");
        await Assert.That(await db.Database.SqlQueryRaw<string>("SELECT typeof(Tag) AS Value FROM TagRules").SingleAsync()).IsEqualTo("text");
        await Assert.That(await db.TagRules.Select(x => x.Tag).SingleAsync()).IsEqualTo("123");
    }

    [Test]
    public async Task EnforcesTagKindKeysAndDeleteActions()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddProbeAsync();
        await using var db = new StorageContext(fixture.Store.Options);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO TagRules VALUES (1, 'tag');
            INSERT INTO TagRuleConditions VALUES (1, 0, 1), (1, 1, 1), (1, 2, 1), (1, 3, 1);
            """);
        foreach (string sql in new[]
        {
            "INSERT INTO TagRules(Tag) VALUES ('')",
            "INSERT INTO TagRules(Tag) VALUES (printf('%0513d', 1))",
            "INSERT INTO TagRuleConditions VALUES (1, 4, 1)",
            "INSERT INTO TagRuleConditions VALUES (1, 1, 1)",
            "INSERT INTO TagRuleConditions VALUES (2, 0, 1)",
            "INSERT INTO TagRuleConditions VALUES (1, 0, 2)",
            "DELETE FROM Probes",
            "DELETE FROM Users",
        })
        {
            var error = await Assert.That(() => db.Database.ExecuteSqlRawAsync(sql)).Throws<SqliteException>();
            await Assert.That(error!.SqliteErrorCode).IsEqualTo(19);
        }
        await db.TagRules.ExecuteDeleteAsync();
        await Assert.That(await db.TagRuleConditions.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Probes.ExecuteDeleteAsync()).IsEqualTo(1);
    }
}
