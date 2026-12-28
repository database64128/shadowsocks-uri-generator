using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

internal sealed class ScheduledTaskService(
    DbContextOptions<StorageContext> databaseOptions,
    IOptionsMonitor<ScheduledTasksOptions> optionsMonitor,
    ILogger<ScheduledTaskService> logger) : BackgroundService
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var syncDatabase = new GroupSyncDatabase(databaseOptions);
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = FailureRetryDelay;
            try
            {
                var options = optionsMonitor.CurrentValue;
                var interval = options.IntervalSecs;
                if (interval <= 0)
                    throw new InvalidOperationException("Scheduled worker settings are invalid.");
                delay = TimeSpan.FromSeconds(interval);

                bool success = await ScheduledUpdateRunner.RunOnceAsync(options, syncDatabase, logger, stoppingToken);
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
