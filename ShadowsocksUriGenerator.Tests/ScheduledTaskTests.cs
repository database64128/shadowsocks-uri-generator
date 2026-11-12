using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server.Controllers;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class ScheduledTaskTests
{
    [Test]
    public async Task PullAndDeployWithNoGroupsAreNoOps()
    {
        using var nodes = new Nodes();
        var users = new Users();
        var settings = new Settings();
        await nodes.PullGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings);
        await nodes.DeployGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings);
        await Assert.That(nodes.Groups.Count).IsEqualTo(0);
        await Assert.That(users.UserDict.Count).IsEqualTo(0);
    }

    [Test]
    public async Task InvalidConcurrencyIsRejectedWhenGroupsExist()
    {
        using var nodes = new Nodes();
        nodes.AddGroup("alpha");
        var settings = new Settings { ApiRequestConcurrency = 0 };
        await Assert.That(() => nodes.PullGroupsAsync(ReadOnlyMemory<string>.Empty, new Users(), settings)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => nodes.DeployGroupsAsync(ReadOnlyMemory<string>.Empty, new Users(), settings)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task PullAndDeployReportServerFailures()
    {
        using var nodes = new Nodes();
        nodes.AddGroup("alpha", ssmv1BaseUri: new Uri("ftp://example.invalid"));
        var users = new Users();
        var settings = new Settings();
        await Assert.That(() => nodes.PullGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings)).Throws<AggregateException>();
        await Assert.That(() => nodes.DeployGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings)).Throws<AggregateException>();
    }

    [Test]
    public async Task IterationUsesTheSuppliedDatabaseSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-iteration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
            await store.InitializeAsync();
            using var initial = await store.LoadAsync();
            initial.Users.AddUser("alice");
            var id = initial.Users.UserDict["alice"].Uuid;
            initial.Settings.ServicePullFromServers = false;
            initial.Settings.ServiceGenerateOnlineConfig = true;
            initial.Settings.OnlineConfigOutputDirectory = directory;
            await store.SaveAsync(initial);
            var succeeded = await store.ExecuteWriteAsync((snapshot, token) => ServiceCommand.RunIterationAsync(snapshot.Users, snapshot.Nodes, snapshot.Settings, token));
            await Assert.That(succeeded).IsTrue();
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, $"{id}.json")));
            await Assert.That(json.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
            using var saved = await store.LoadAsync();
            await Assert.That(saved.Revision).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task IterationRejectsInvalidIntervalBeforeGeneratingFiles()
    {
        using var nodes = new Nodes();
        var settings = new Settings { ServiceRunIntervalSecs = 0, ServiceGenerateOnlineConfig = true };
        await Assert.That(await ServiceCommand.RunIterationAsync(new Users(), nodes, settings)).IsFalse();
    }

    [Test]
    public async Task ServerRunsScheduledGenerationWhenEnabled()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var users = new Users();
        users.AddUser("alice");
        var uuid = users.UserDict["alice"].Uuid;
        var settings = new Settings { ServicePullFromServers = false, ServiceGenerateOnlineConfig = true, ServiceRunIntervalSecs = 3600, OnlineConfigOutputDirectory = "generated" };
        await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), JsonSerializer.Serialize(users, DataJsonSerializerContext.Default.Users));
        await File.WriteAllTextAsync(Path.Combine(directory, "Settings.json"), JsonSerializer.Serialize(settings, SettingsJsonSerializerContext.Default.Settings));
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false };
        info.ArgumentList.Add(typeof(OOCv1Controller).Assembly.Location);
        info.ArgumentList.Add("--urls");
        info.ArgumentList.Add("http://127.0.0.1:0");
        info.ArgumentList.Add("--ScheduledTasks:Enabled=true");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start API server.");
        try
        {
            var output = Path.Combine(directory, "generated", $"{uuid}.json");
            var completed = Path.Combine(directory, "Users.json.old");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!File.Exists(completed))
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Server exited with code {process.ExitCode} before generating config.");
                await Task.Delay(100, timeout.Token);
            }
            using var json = JsonDocument.Parse(await File.ReadAllTextAsync(output, timeout.Token));
            await Assert.That(json.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
            await Assert.That(json.RootElement.GetProperty("id").GetString()).IsEqualTo(uuid);
            await Assert.That(process.HasExited).IsFalse();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            Directory.Delete(directory, recursive: true);
        }
    }
}
