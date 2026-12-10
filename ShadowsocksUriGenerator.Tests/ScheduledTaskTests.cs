using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
        var settings = await store.GetSettingsAsync();
        var database = new GroupSyncDatabase(store.Options);
        var report = await database.SyncAllAsync(pull: true);
        await Assert.That(report.Groups.Count).IsEqualTo(0);
        report = await database.SyncAllAsync(pull: false);
        await Assert.That(report.Groups.Count).IsEqualTo(0);
        await Assert.That(await store.ReadAsync(db => db.Groups.AsNoTracking().CountAsync())).IsEqualTo(0);
        await Assert.That(settings.ServiceRunIntervalSecs).IsEqualTo(900);
    }

    [Test]
    public async Task InvalidConcurrencyIsRejectedWhenGroupsExist()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Name = "alpha" });
            db.Settings.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.ApiRequestConcurrency, 0));
            return Task.CompletedTask;
        });
        var database = new GroupSyncDatabase(store.Options);
        await Assert.That(() => database.SyncAllAsync(pull: true)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => database.SyncAllAsync(pull: false)).Throws<ArgumentOutOfRangeException>();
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
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 2));
            db.Settings.Where(x => x.Id == 1).ExecuteUpdate(setters => setters
                .SetProperty(x => x.ServicePullFromServers, false)
                .SetProperty(x => x.ServiceDeployToServers, false));
            return Task.CompletedTask;
        });
        var settings = await store.GetSettingsAsync();
        var succeeded = await ScheduledUpdateRunner.RunOnceAsync(settings, new GroupSyncDatabase(store.Options), NullLogger.Instance);
        await Assert.That(succeeded).IsTrue();
        await Assert.That(await store.FindUserAsync("alice")).IsNotNull();
    }

    [Test]
    public async Task IterationRejectsInvalidIntervalBeforeServerWork()
    {
        var settings = new SettingsRecord { ServiceRunIntervalSecs = 0 };
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await Assert.That(await ScheduledUpdateRunner.RunOnceAsync(settings, new GroupSyncDatabase(store.Options), NullLogger.Instance)).IsFalse();
    }

    [Test]
    public async Task InvalidWorkerSettingsAreLoggedWithoutStoppingTheService()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ServiceRunIntervalSecs, 0)));
        var logger = new WorkerLogger();
        using var worker = new SqliteScheduledTaskService(store.Options, logger);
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
            await store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.ServiceRunIntervalSecs, int.MaxValue)
                .SetProperty(x => x.ServicePullFromServers, false)
                .SetProperty(x => x.ServiceDeployToServers, false)));
            var logger = new WorkerLogger();
            using var worker = new SqliteScheduledTaskService(store.Options, logger);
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
