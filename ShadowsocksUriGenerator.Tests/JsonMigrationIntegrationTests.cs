using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class JsonMigrationIntegrationTests
{
    [Test]
    public async Task MigratesLegacyDocumentsWithoutOverwritingSourceOrDestination()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var usersJson = """{"Version":2,"Users":{"alice":{"Uuid":"user-id","Credentials":{"alpha":{"Method":"aes-256-gcm","Password":"test-password","BytesUsed":18446744073709551615}}}}}""";
        var nodesJson = """{"Version":1,"Groups":{"alpha":{"OwnerUuid":"user-id","Nodes":{"node":{"Uuid":"node-id","Host":"example.com","Port":8388,"Plugin":"","PluginOpts":""}}}}}""";
        var botJson = """{"Version":1,"BotToken":"test-token","ChatAssociations":{"123":"user-id"}}""";
        var settingsJson = """{"Version":1,"OnlineConfigSortByName":false,"OnlineConfigDeliverByGroup":true,"OnlineConfigCleanOnUserRemoval":false,"OnlineConfigOutputDirectory":"legacy-output","OnlineConfigDeliveryRootUri":"https://legacy.example","ServiceRunIntervalSecs":123,"ServiceGenerateOnlineConfig":true,"ServiceRegenerateOnlineConfig":true,"ApiServerBaseUrl":"https://api.example/","ApiServerSecretPath":"/secret-prefix/"}""";
        var database = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), usersJson);
            await File.WriteAllTextAsync(Path.Combine(directory, "Nodes.json"), nodesJson);
            await File.WriteAllTextAsync(Path.Combine(directory, "Settings.json"), settingsJson);
            await File.WriteAllTextAsync(Path.Combine(directory, "TelegramBotConfig.json"), botJson);
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsEqualTo(0);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(directory, "Users.json"))).IsEqualTo(usersJson);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(directory, "Nodes.json"))).IsEqualTo(nodesJson);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(directory, "Settings.json"))).IsEqualTo(settingsJson);
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(directory, "TelegramBotConfig.json"))).IsEqualTo(botJson);

            var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite($"Data Source={database};Pooling=False").Options;
            var store = await ApplicationDatabase.OpenAsync(directory);
            var alice = await store.FindUserAsync("alice");
            var membership = await store.FindMembershipAsync("alice", "alpha");
            var node = await store.FindNodeAsync("alpha", "node");
            var group = await store.FindGroupAsync("alpha");
            var settings = await store.GetSettingsAsync();
            await Assert.That(alice!.DeliverySecret).IsEqualTo("user-id");
            await Assert.That(membership!.Password).IsEqualTo("test-password");
            await Assert.That(membership.RemoteUserName).IsEqualTo("alice");
            await Assert.That(node!.Plugin).IsNull();
            await Assert.That(group!.OwnerUserId).IsEqualTo(1);
            await Assert.That(settings.ApiServerBaseUrl).IsEqualTo("https://api.example/secret-prefix");
            await Assert.That(settings.ApiRequestConcurrency).IsEqualTo(32);
            await Assert.That(settings.SsmTrafficRetentionDays).IsEqualTo(0);
            await using (var context = new StorageContext(options))
            {
                await Assert.That((await context.Revisions.SingleAsync()).SchemaVersion).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
                await Assert.That((await context.BotAssociations.SingleAsync()).UserId).IsEqualTo((await context.Users.SingleAsync()).Id);
            }
            await Assert.That(output).Contains("appsettings.json");
            await Assert.That(output).Contains("ServiceRunIntervalSecs=123");
            await Assert.That(output).Contains("ScheduledTasks");
            await Assert.That(output.Contains("test-token", StringComparison.Ordinal)).IsFalse();
            var second = await RunMigration(directory, database);
            await Assert.That(second.exitCode).IsNotEqualTo(0);
            await Assert.That(await store.GetRevisionAsync()).IsEqualTo(1);
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.Password).IsEqualTo("test-password");

            var telegram = new TelegramStore(store.Options);
            var linked = await telegram.GetLinkedUserAsync(123);
            await Assert.That(linked.Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That(linked.Value!.DeliverySecret).IsEqualTo("user-id");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RescueKeepsTheFirstNodeUuidInGroupIdAndBinaryNameOrder()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string json = """
                {"Version":2,"Groups":{
                  "z":{"Nodes":{
                    "a":{"Uuid":"00112233-4455-4677-8899-AABBCCDDEEFF","Host":"lower.example","Port":1002},
                    "A":{"Uuid":"00112233-4455-4677-8899-aabbccddeeff","Host":"upper.example","Port":1001,
                         "Tags":["one","TfO","two","TFO"],"IdentityPSKs":["first","tfo"]},
                    "empty":{"Uuid":"","Host":"empty.example","Port":1003},
                    "zero":{"Uuid":"00000000-0000-0000-0000-000000000000","Host":"zero.example","Port":1004}
                  }},
                  "a":{"Nodes":{"A":{"Uuid":"00112233445546778899aabbccddeeff","Host":"other.example","Port":2001}}}
                }}
                """;
            await File.WriteAllTextAsync(Path.Combine(directory, "Nodes.json"), json);
            var (exitCode, _) = await RunMigration(directory, Path.Combine(directory, ApplicationDatabase.DefaultFileName));
            await Assert.That(exitCode).IsEqualTo(0);
            using var store = await ApplicationDatabase.OpenAsync(directory);
            var nodes = await store.ReadAsync(db => db.Nodes.OrderBy(x => x.Id).ToArrayAsync());
            await Assert.That(nodes.Select(x => x.Port).SequenceEqual([1001, 1002, 1003, 1004, 2001])).IsTrue();
            await Assert.That(nodes[0].Uuid).IsEqualTo(Guid.Parse("00112233-4455-4677-8899-aabbccddeeff"));
            await Assert.That(nodes.Skip(1).All(x => x.Uuid.Version == 7)).IsTrue();
            await Assert.That(nodes.Select(x => x.Uuid).Distinct().Count()).IsEqualTo(5);
            await Assert.That(nodes.All(x => x.EndpointVersion == 0)).IsTrue();
            var node = await new NodeDatabase(store.Options).GetAsync("z", "A");
            await Assert.That(node!.Tags.SequenceEqual(["one", "two"])).IsTrue();
            await Assert.That(node.IdentityPsks.SequenceEqual(["first", "tfo"])).IsTrue();
            await Assert.That(nodes.Where(x => x.TcpFastOpen).Single().Name).IsEqualTo("A");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ImportCreatesEmptyProbeAndTagRuleTablesThatTheServerAccepts()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":4,"Users":{"alice":{"Uuid":"alice-id"}}}""");
            await File.WriteAllTextAsync(Path.Combine(directory, "Nodes.json"), """{"Version":2,"Groups":{"alpha":{"Nodes":{"node":{"Host":"example.com","Port":8388,"Tags":["one","TFO","two"],"IdentityPSKs":["TFO","key"]}}}}}""");
            var (exitCode, _) = await RunMigration(directory, Path.Combine(directory, "data.db"));
            await Assert.That(exitCode).IsEqualTo(0);

            // Inspect the imported file itself, before anything that could upgrade it opens the database.
            await using (var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "data.db")};Mode=ReadOnly;Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT json_array((SELECT SchemaVersion FROM Revisions),
                        (SELECT COUNT(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('Probes', 'ProbeRuns', 'ProbeResults', 'ProbeNodeStates', 'TagRules', 'TagRuleConditions')),
                        (SELECT COUNT(*) FROM Probes), (SELECT COUNT(*) FROM ProbeRuns), (SELECT COUNT(*) FROM ProbeResults), (SELECT COUNT(*) FROM ProbeNodeStates),
                        (SELECT COUNT(*) FROM TagRules), (SELECT COUNT(*) FROM TagRuleConditions), (SELECT TcpFastOpen FROM Nodes))
                    """;
                await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo("[18,6,0,0,0,0,0,0,1]");
            }

            await using (var server = await ServerProcess.StartAsync(directory))
            using (var response = await server.Client.GetAsync("/openapi/v1.json"))
                await Assert.That(response.IsSuccessStatusCode).IsTrue();

            using var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That(await store.ReadAsync(db => db.Revisions.Select(x => x.SchemaVersion).SingleAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
            await Assert.That(await store.ReadAsync(async db => await db.Probes.CountAsync() + await db.ProbeRuns.CountAsync()
                + await db.ProbeResults.CountAsync() + await db.ProbeNodeStates.CountAsync())).IsEqualTo(0);
            var node = await new NodeDatabase(store.Options).GetAsync("alpha", "node");
            await Assert.That(node!.Host).IsEqualTo("example.com");
            await Assert.That(node.Tags.SequenceEqual(["one", "two"])).IsTrue();
            await Assert.That(node.IdentityPsks.SequenceEqual(["TFO", "key"])).IsTrue();
            await Assert.That(node.TcpFastOpen).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task OwnerReferenceErrorIdentifiesTheMigrationStageAndResource()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":4,"Users":{"alice":{"Uuid":"alice-id"}}}""");
            await File.WriteAllTextAsync(Path.Combine(directory, "Nodes.json"), """{"Version":2,"Groups":{"alpha":{"OwnerUuid":"missing-user"}}}""");
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsEqualTo(1);
            await Assert.That(output).Contains("Migration failed during resolving owner references");
            await Assert.That(output).Contains("Nodes.json group \"alpha\" owner reference");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task SkipsTelegramAssociationsForUsersMissingFromLegacyUsersJson()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":4,"Users":{"alice":{"Uuid":"alice-id"}}}""");
            await File.WriteAllTextAsync(Path.Combine(directory, "TelegramBotConfig.json"), """{"Version":1,"BotToken":"test-token","ChatAssociations":{"123":"alice-id","999":"deleted-user-id"}}""");
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsEqualTo(0);
            await Assert.That(output).Contains("Telegram user 999");
            await Assert.That(output).Contains("missing from Users.json");
            var store = await ApplicationDatabase.OpenAsync(directory);
            var associations = await store.ReadAsync(db => db.BotAssociations.AsNoTracking().ToArrayAsync());
            await Assert.That(associations.Length).IsEqualTo(1);
            await Assert.That(associations.Single().TelegramUserId).IsEqualTo(123);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RejectsUnreferencedDuplicateDeliverySecretsWithoutExposingThem()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":3,"Users":{"alice":{"Uuid":"private-secret"},"bob":{"Uuid":"private-secret"}}}""");
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsNotEqualTo(0);
            await Assert.That(output.Contains("private-secret", StringComparison.Ordinal)).IsFalse();
            await Assert.That(File.Exists(database)).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RejectsFutureVersionsWithoutCreatingDestination()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"ss-uri-gen-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":999,"Users":{}}""");
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsNotEqualTo(0);
            await Assert.That(output).Contains("Unsupported users version 999");
            await Assert.That(File.Exists(database)).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int exitCode, string output)> RunMigration(string directory, string database)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        info.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Rescue.CLI", configuration, "ss-uri-gen-rescue.dll")));
        info.ArgumentList.Add("migrate-json");
        info.ArgumentList.Add("--source-dir");
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add("--database");
        info.ArgumentList.Add(database);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start rescue CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }
}
