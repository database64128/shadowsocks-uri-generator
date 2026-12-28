using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class ScheduledTaskTests
{
    [Test]
    public async Task PullAndDeployWithNoGroupsAreNoOps()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var options = new ScheduledTasksOptions();
        var database = new GroupSyncDatabase(store.Options);
        var report = await database.SyncAllAsync(pull: true);
        await Assert.That(report.Groups.Count).IsEqualTo(0);
        report = await database.SyncAllAsync(pull: false);
        await Assert.That(report.Groups.Count).IsEqualTo(0);
        await Assert.That(await store.ReadAsync(db => db.Groups.AsNoTracking().CountAsync())).IsEqualTo(0);
        await Assert.That(options.IntervalSecs).IsEqualTo(900);
    }

    [Test]
    public async Task InvalidConcurrencyIsRejectedOnWrite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        var settingsDb = new SettingsDatabase(store.Options);
        await Assert.That(() => settingsDb.SetAsync(x => x.ApiRequestConcurrency = 0)).Throws<InvalidOperationException>();
        await Assert.That(() => settingsDb.SetAsync(x => x.ApiRequestConcurrency = -5)).Throws<InvalidOperationException>();
        await Assert.That(() => store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ApiRequestConcurrency, 0)))).Throws<SqliteException>();
    }

    [Test]
    public async Task PullAndDeployReportServerFailures()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Name = "alpha", SsmBaseUri = "ftp://example.invalid" });
            return Task.CompletedTask;
        });
        var database = new GroupSyncDatabase(store.Options);
        var pull = await database.SyncAllAsync(pull: true);
        await Assert.That(pull.FailedGroups).Contains("alpha");
        var deploy = await database.SyncAllAsync(pull: false);
        await Assert.That(deploy.FailedGroups).Contains("alpha");
    }

    [Test]
    public async Task IterationRunsAgainstTheDatabase()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice" });
            return Task.CompletedTask;
        });
        var options = new ScheduledTasksOptions
        {
            Enabled = true,
            PullFromServers = false,
            DeployToServers = false,
        };
        var succeeded = await ScheduledUpdateRunner.RunOnceAsync(options, new GroupSyncDatabase(store.Options), NullLogger.Instance);
        await Assert.That(succeeded).IsTrue();
        await Assert.That(await store.FindUserAsync("alice")).IsNotNull();
    }

    [Test]
    public async Task IterationRejectsInvalidIntervalBeforeServerWork()
    {
        var options = new ScheduledTasksOptions { Enabled = true, IntervalSecs = 0 };
        await Assert.That(() => options.Validate()).Throws<InvalidOperationException>();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await Assert.That(await ScheduledUpdateRunner.RunOnceAsync(options, new GroupSyncDatabase(store.Options), NullLogger.Instance)).IsFalse();
    }

    [Test]
    public async Task InvalidWorkerSettingsAreLoggedWithoutStoppingTheService()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var monitor = new StaticOptionsMonitor<ScheduledTasksOptions>(new ScheduledTasksOptions
        {
            Enabled = true,
            IntervalSecs = 0,
        });
        var logger = new WorkerLogger();
        using var worker = new ScheduledTaskService(store.Options, monitor, logger);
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
            var monitor = new StaticOptionsMonitor<ScheduledTasksOptions>(new ScheduledTasksOptions
            {
                Enabled = true,
                IntervalSecs = int.MaxValue,
                PullFromServers = false,
                DeployToServers = false,
            });
            var logger = new WorkerLogger();
            using var worker = new ScheduledTaskService(store.Options, monitor, logger);
            await worker.StartAsync(CancellationToken.None);
            try
            {
                await Task.Delay(500);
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
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private sealed class WorkerLogger : ILogger<ScheduledTaskService>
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
