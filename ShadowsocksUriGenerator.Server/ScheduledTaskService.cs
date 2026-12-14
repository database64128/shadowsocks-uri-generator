using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

internal sealed class ScheduledTaskService(DbContextOptions<StorageContext> databaseOptions, ILogger<ScheduledTaskService> logger) : BackgroundService
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settingsDatabase = new SettingsDatabase(databaseOptions);
        var syncDatabase = new GroupSyncDatabase(databaseOptions);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = FailureRetryDelay;
            try
            {
                var settings = await settingsDatabase.GetAsync(stoppingToken);
                var interval = settings.ServiceRunIntervalSecs;
                if (interval <= 0)
                    throw new InvalidOperationException("Scheduled worker settings are invalid.");
                delay = TimeSpan.FromSeconds(interval);

                bool success = await ScheduledUpdateRunner.RunOnceAsync(settings, syncDatabase, logger, stoppingToken);
                if (!success)
                    delay = FailureRetryDelay;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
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
