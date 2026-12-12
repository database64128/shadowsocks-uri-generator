using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Runs one scheduled pull-and-deploy pass for the SQLite-backed server worker.</summary>
public static class ScheduledUpdateRunner
{
    public static async Task<bool> RunOnceAsync(
        SettingsRecord settings,
        GroupSyncDatabase database,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(logger);

        if (settings.ServiceRunIntervalSecs <= 0)
        {
            logger.LogError("Service run interval must be greater than zero.");
            return false;
        }

        bool success = true;
        if (settings.ServicePullFromServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: true, cancellationToken);
                success &= LogFailures(report, logger);
                logger.LogInformation("Pulled from servers.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                success = false;
                logger.LogError(ex, "Failed to pull from servers.");
            }
        }
        if (settings.ServiceDeployToServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: false, cancellationToken);
                success &= LogFailures(report, logger);
                logger.LogInformation("Deployed to servers.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                success = false;
                logger.LogError(ex, "Failed to deploy to servers.");
            }
        }
        return success;
    }

    private static bool LogFailures(GroupSyncReport report, ILogger logger)
    {
        if (report.Errors is not { Count: > 0 } errors)
            return true;
        foreach (var (group, message) in errors)
            logger.LogError("Group {Group} synchronization failed: {Message}", group, message);
        return false;
    }
}
