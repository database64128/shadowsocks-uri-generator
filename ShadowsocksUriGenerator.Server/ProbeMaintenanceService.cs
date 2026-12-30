using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Deletes expired and abandoned probe runs every five minutes, whether or not scheduled tasks are enabled.</summary>
internal sealed class ProbeMaintenanceService(
    DbContextOptions<StorageContext> databaseOptions,
    ProbingOptions options,
    ILogger<ProbeMaintenanceService> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var database = new ProbeRunDatabase(databaseOptions, _clock);
        var retryDelay = InitialRetryDelay;
        while (true)
        {
            var delay = Interval;
            try
            {
                int deleted = await database.DeleteExpiredAsync(options.RetentionDays, stoppingToken);
                if (deleted != 0)
                    logger.LogInformation("Deleted {Count} expired or abandoned probe run(s).", deleted);
                retryDelay = InitialRetryDelay;
            }
            catch (Exception ex) when (DatabaseBusyMiddleware.IsDatabaseBusy(ex))
            {
                delay = retryDelay;
                retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, Interval.Ticks));
                logger.LogWarning("SQLite database is busy; retrying the probe run cleanup in {RetryDelay}.", delay);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Probe run cleanup failed; retrying in {RetryDelay}.", delay);
            }
            await Task.Delay(delay, _clock, stoppingToken);
        }
    }
}
