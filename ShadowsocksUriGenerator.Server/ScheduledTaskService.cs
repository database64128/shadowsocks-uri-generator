using ShadowsocksUriGenerator.Services;

namespace ShadowsocksUriGenerator.Server;

public sealed class ScheduledTaskService : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var result = await ServiceCommand.Run(stoppingToken);
        if (result != 0 && !stoppingToken.IsCancellationRequested)
            throw new InvalidOperationException($"Scheduled worker exited with code {result}.");
    }
}
