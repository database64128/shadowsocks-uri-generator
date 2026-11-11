using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class DatabaseRecoveryIntegrationTests
{
    [Test]
    public async Task RecoversOnlineConfigWithoutOverwritingDestination()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-recovery-{Guid.NewGuid():N}");
        var source = Path.Combine(directory, "online");
        Directory.CreateDirectory(source);
        var database = Path.Combine(directory, "data.db");
        var sourceFile = Path.Combine(source, "alice.json");
        const string data = """{"version":1,"username":"alice","id":"alice-id","servers":[{"id":"node-id","remarks":"node","server":"example.com","server_port":8388,"method":"aes-256-gcm","password":"test-password"}]}""";
        try
        {
            await File.WriteAllTextAsync(sourceFile, data);
            var result = await RunRecovery(source, database);
            await Assert.That(result.exitCode).IsEqualTo(0);
            await Assert.That(result.output).Contains("Settings and Telegram configuration could not be recovered");
            await Assert.That(await File.ReadAllTextAsync(sourceFile)).IsEqualTo(data);
            var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite($"Data Source={database};Pooling=False").Options);
            using var snapshot = await store.LoadAsync();
            var group = snapshot.Nodes.Groups.Single();
            await Assert.That(snapshot.Users.UserDict["alice"].Uuid).IsEqualTo("alice-id");
            await Assert.That(snapshot.Users.UserDict["alice"].Memberships[group.Key].Password).IsEqualTo("test-password");
            await Assert.That(group.Value.NodeDict["node"].Host).IsEqualTo("example.com");
            await Assert.That(group.Value.NodeDict["node"].Port).IsEqualTo(8388);
            await Assert.That(snapshot.Bot).IsNull();
            var second = await RunRecovery(source, database);
            await Assert.That(second.exitCode).IsNotEqualTo(0);
            using var unchanged = await store.LoadAsync();
            await Assert.That(unchanged.Revision).IsEqualTo(1);
            await Assert.That(unchanged.Users.UserDict["alice"].Memberships[group.Key].Password).IsEqualTo("test-password");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RejectsDirectoriesWithoutRecoverableUsers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var source = Path.Combine(directory, "online");
            Directory.CreateDirectory(source);
            await File.WriteAllTextAsync(Path.Combine(source, "irrelevant.txt"), "not online config");
            var database = Path.Combine(directory, "data.db");
            var result = await RunRecovery(source, database);
            await Assert.That(result.exitCode).IsNotEqualTo(0);
            await Assert.That(result.output).Contains("no users were found");
            await Assert.That(File.Exists(database)).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int exitCode, string output)> RunRecovery(string source, string database)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        info.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Rescue.CLI", configuration, "ss-uri-gen-rescue.dll")));
        info.ArgumentList.Add("restore-db");
        info.ArgumentList.Add("--online-config-dir");
        info.ArgumentList.Add(source);
        info.ArgumentList.Add("--database");
        info.ArgumentList.Add(database);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start rescue CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }
}
