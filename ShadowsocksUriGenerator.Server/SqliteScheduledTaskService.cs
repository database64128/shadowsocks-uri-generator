using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

public sealed class SqliteScheduledTaskService(SnapshotStore store, ILogger<SqliteScheduledTaskService> logger) : BackgroundService
{
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = FailureRetryDelay;
            try
            {
                int interval = await store.ExecuteWriteAsync(async (snapshot, _) =>
                {
                    try
                    {
                        if (!await ServiceCommand.RunIterationAsync(snapshot.Users, snapshot.Nodes, snapshot.Settings, stoppingToken))
                            throw new InvalidOperationException("Scheduled worker settings are invalid.");
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        // Commit completed partial results before honoring shutdown.
                    }
                    return snapshot.Settings.ServiceRunIntervalSecs;
                }, CancellationToken.None);
                delay = TimeSpan.FromSeconds(interval);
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
