using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;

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
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using var initial = await store.LoadAsync();
        initial.Users.AddUser("alice");
        initial.Settings.ServicePullFromServers = false;
        initial.Settings.ServiceDeployToServers = false;
        await store.SaveAsync(initial);
        var succeeded = await store.ExecuteWriteAsync((snapshot, token) => ServiceCommand.RunIterationAsync(snapshot.Users, snapshot.Nodes, snapshot.Settings, token));
        await Assert.That(succeeded).IsTrue();
        using var saved = await store.LoadAsync();
        await Assert.That(saved.Revision).IsEqualTo(2);
        await Assert.That(saved.Users.UserDict.ContainsKey("alice")).IsTrue();
    }

    [Test]
    public async Task IterationRejectsInvalidIntervalBeforeServerWork()
    {
        using var nodes = new Nodes();
        var settings = new Settings { ServiceRunIntervalSecs = 0 };
        await Assert.That(await ServiceCommand.RunIterationAsync(new Users(), nodes, settings)).IsFalse();
    }

    [Test]
    public async Task InvalidWorkerSettingsAreLoggedWithoutStoppingTheService()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Settings.ServiceRunIntervalSecs = 0;
            return Task.FromResult(true);
        });
        var logger = new WorkerLogger();
        using var worker = new SqliteScheduledTaskService(store, logger);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var exception = await logger.Failure.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Assert.That(exception).IsTypeOf<InvalidOperationException>();
            await Assert.That(worker.ExecuteTask!.IsCompleted).IsFalse();
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task LargeWorkerIntervalDoesNotStopTheService()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-worker-interval-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.ExecuteWriteAsync((snapshot, _) =>
            {
                snapshot.Settings.ServiceRunIntervalSecs = int.MaxValue;
                snapshot.Settings.ServicePullFromServers = false;
                snapshot.Settings.ServiceDeployToServers = false;
                return Task.FromResult(true);
            });
            var logger = new WorkerLogger();
            using var worker = new SqliteScheduledTaskService(store, logger);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (true)
                {
                    if (logger.Failure.Task.IsCompleted)
                        throw new InvalidOperationException("Scheduled worker iteration failed.", await logger.Failure.Task);
                    using var snapshot = await store.LoadAsync(timeout.Token);
                    if (snapshot.Revision >= 2)
                        break;
                    await Task.Delay(50, timeout.Token);
                }
                await Assert.That(worker.ExecuteTask!.IsCompleted).IsFalse();
                await Assert.That(logger.Failure.Task.IsCompleted).IsFalse();
            }
            finally
            {
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class WorkerLogger : ILogger<SqliteScheduledTaskService>
    {
        public TaskCompletionSource<Exception?> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                Failure.TrySetResult(exception);
        }
    }

}
