using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

public sealed class SqliteScheduledTaskService(DbContextOptions<StorageContext> databaseOptions, ILogger<SqliteScheduledTaskService> logger) : BackgroundService
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var syncStore = new GroupSyncStore(databaseOptions);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = FailureRetryDelay;
            try
            {
                var settings = await syncStore.GetSettingsAsync(CancellationToken.None);
                var interval = settings.ServiceRunIntervalSecs;
                if (interval <= 0)
                    throw new InvalidOperationException("Scheduled worker settings are invalid.");
                delay = TimeSpan.FromSeconds(interval);

                using var state = await syncStore.LoadAsync(null, CancellationToken.None);
                try
                {
                    await ScheduledUpdateRunner.RunOnceAsync(state.Users, state.Nodes, state.Settings, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Persist completed partial results before honoring shutdown.
                }
                await syncStore.SaveAsync(state, [.. state.Nodes.Groups.Keys], CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Scheduled worker iteration failed; retrying in {RetryDelay}.", FailureRetryDelay);
            }

            if (stoppingToken.IsCancellationRequested)
                return;
            try
            {
                await DelayAsync(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        while (delay > maximum)
        {
            await Task.Delay(maximum, cancellationToken);
            delay -= maximum;
        }
        await Task.Delay(delay, cancellationToken);
    }
}
