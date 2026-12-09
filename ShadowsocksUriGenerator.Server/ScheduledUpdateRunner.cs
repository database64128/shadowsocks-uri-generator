using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Runs one scheduled pull-and-deploy pass for the SQLite-backed server worker.</summary>
public static class ScheduledUpdateRunner
{
    public static async Task<bool> RunOnceAsync(SettingsRecord settings, GroupSyncDatabase database, CancellationToken cancellationToken = default)
    {
        if (settings.ServiceRunIntervalSecs <= 0)
        {
            Console.Error.WriteLine("Service run interval must be greater than zero.");
            return false;
        }

        if (settings.ServicePullFromServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: true, cancellationToken);
                PrintFailures(report);
                Console.WriteLine("Pulled from servers.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
        }
        if (settings.ServiceDeployToServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: false, cancellationToken);
                PrintFailures(report);
                Console.WriteLine("Deployed to servers.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
            }
        }
        return true;
    }

    private static void PrintFailures(GroupSyncReport report)
    {
        if (report.Errors is not { Count: > 0 } errors)
            return;
        foreach (var (group, message) in errors)
            Console.Error.WriteLine($"{group}: {message}");
    }
}
