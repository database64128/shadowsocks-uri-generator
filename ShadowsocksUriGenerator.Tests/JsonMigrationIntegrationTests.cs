using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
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
        var settingsJson = """{"Version":1,"OnlineConfigSortByName":false,"OnlineConfigDeliverByGroup":true,"OnlineConfigCleanOnUserRemoval":false,"OnlineConfigOutputDirectory":"legacy-output","OnlineConfigDeliveryRootUri":"https://legacy.example","ServiceRunIntervalSecs":123,"ServiceGenerateOnlineConfig":true,"ServiceRegenerateOnlineConfig":true,"ApiServerBaseUrl":"https://api.example"}""";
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
            using (var snapshot = await store.LoadAsync())
            {
                await Assert.That(snapshot.Users.UserDict["alice"].DeliverySecret).IsEqualTo("user-id");
                await Assert.That(snapshot.Users.UserDict["alice"].Memberships["alpha"].Password).IsEqualTo("test-password");
                await Assert.That(snapshot.Users.UserDict["alice"].Memberships["alpha"].BytesUsed).IsEqualTo(ulong.MaxValue);
                await Assert.That(snapshot.Nodes.Groups["alpha"].NodeDict["node"].Plugin).IsNull();
                await Assert.That(snapshot.Nodes.Groups["alpha"].OwnerId).IsEqualTo(1);
                await Assert.That(snapshot.Bot!.BotToken).IsEqualTo("test-token");
                await Assert.That(snapshot.Bot.ChatAssociations[123]).IsEqualTo(snapshot.Users.UserDict["alice"].Id);
                await Assert.That(snapshot.Settings.ServiceRunIntervalSecs).IsEqualTo(123);
                await Assert.That(snapshot.Settings.ApiServerBaseUrl).IsEqualTo("https://api.example");
            }
            await using (var context = new StorageContext(options))
            {
                await Assert.That((await context.BotSettings.SingleAsync()).BotToken).IsEqualTo("test-token");
                await Assert.That((await context.BotAssociations.SingleAsync()).UserId).IsEqualTo((await context.Users.SingleAsync()).Id);
            }
            var second = await RunMigration(directory, database);
            await Assert.That(second.exitCode).IsNotEqualTo(0);
            using var unchanged = await store.LoadAsync();
            await Assert.That(unchanged.Revision).IsEqualTo(1);
            await Assert.That(unchanged.Users.UserDict["alice"].Memberships["alpha"].Password).IsEqualTo("test-password");

            var telegram = new TelegramStore(store);
            var linked = await telegram.ExecuteLinkedAsync(123, (_, secret, _) => Task.FromResult((secret, false)));
            await Assert.That(linked.Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That(linked.Value).IsEqualTo("user-id");
            await Assert.That(await telegram.ApplyOwnedAsync(123, (manager, user) => manager.CreateGroup(user, "imported"))).IsEqualTo(OwnedResourceResult.Success);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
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
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), """{"Version":3,"Users":{"alice":{"Uuid":"private-secret"},"bob":{"Uuid":"PRIVATE-SECRET"}}}""");
            var (exitCode, output) = await RunMigration(directory, database);
            await Assert.That(exitCode).IsNotEqualTo(0);
            await Assert.That(output.Contains("multiple users", StringComparison.OrdinalIgnoreCase)).IsTrue();
            await Assert.That(output.Contains("private-secret", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(File.Exists(database)).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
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
            Directory.Delete(directory, recursive: true);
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
