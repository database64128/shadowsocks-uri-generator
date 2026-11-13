using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

public sealed class SqliteScheduledTaskService(SnapshotStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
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

            if (stoppingToken.IsCancellationRequested)
                return;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
