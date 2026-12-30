using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Collections.Concurrent;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeMaintenanceServiceTests
{
    [Test]
    public async Task ServerDeletesOldRunsWithoutScheduledTasks()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory.FullName);
            await AddRunsAsync(store, DateTimeOffset.UtcNow);
            await using var server = await ServerProcess.StartAsync(directory.FullName, "--ScheduledTasks:Enabled=false", "--Probing:RetentionDays=7");
            await WaitForRunsAsync(store, 2);
            await Assert.That((await server.StopAsync()).Contains("Deleted 2 expired or abandoned probe run(s).", StringComparison.Ordinal)).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task BusyDatabaseIsRetriedWithIncreasingDelays()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory.FullName);
            var clock = new FastClock();
            await AddRunsAsync(store, clock.GetUtcNow());
            string connectionString = $"Data Source={Path.Combine(directory.FullName, ApplicationDatabase.DefaultFileName)};Foreign Keys=True;Default Timeout=1";
            var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options;
            using var service = new ProbeMaintenanceService(options, new ProbingOptions { RetentionDays = 7 }, NullLogger<ProbeMaintenanceService>.Instance, clock);
            await using (var writer = new SqliteConnection(connectionString))
            {
                await writer.OpenAsync();
                await using var transaction = writer.BeginTransaction();
                await service.StartAsync(CancellationToken.None);
                await clock.WaitForDelayAsync(TimeSpan.FromSeconds(10));
                await transaction.RollbackAsync();
            }
            // The regular interval only follows a successful cleanup.
            await clock.WaitForDelayAsync(TimeSpan.FromMinutes(5));
            await service.StopAsync(CancellationToken.None);
            await WaitForRunsAsync(store, 2);
            await Assert.That(clock.Delays.Take(2).SequenceEqual([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)])).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    // Of the four runs, the 8-day-old completed run and the 25-hour-old unfinished run are due for deletion.
    private static async Task AddRunsAsync(StorageDatabase store, DateTimeOffset now)
    {
        await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
        var (_, id) = await new ProbeDatabase(store.Options).CreateAsync("alice", "probe", 3, ManagementToken.Generate().Hash);
        await store.WriteAsync(db =>
        {
            foreach (var (age, completed) in new[] { (TimeSpan.FromDays(8), true), (TimeSpan.FromDays(6), true), (TimeSpan.FromHours(25), false), (TimeSpan.FromHours(23), false) })
                db.ProbeRuns.Add(new ProbeRunRecord { RunUuid = Guid.CreateVersion7(), ProbeId = id!.Value, StartedAt = now - age, CompletedAt = completed ? now : null, IPv4 = true });
            return Task.CompletedTask;
        });
    }

    private static async Task WaitForRunsAsync(StorageDatabase store, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (await store.ReadAsync(db => db.ProbeRuns.CountAsync(timeout.Token)) != expected)
            await Task.Delay(50, timeout.Token);
    }

    /// <summary>Records requested delays and shortens them.</summary>
    private sealed class FastClock : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Delays { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Enqueue(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.FromMilliseconds(20), period);
        }

        public async Task WaitForDelayAsync(TimeSpan delay)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!Delays.Contains(delay))
                await Task.Delay(20, timeout.Token);
        }
    }
}
