using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Runs one scheduled pull-and-deploy pass for the SQLite-backed server worker.</summary>
internal static class ScheduledUpdateRunner
{
    public static async Task<bool> RunOnceAsync(
        ScheduledTasksOptions options,
        GroupSyncDatabase database,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        if (options.IntervalSecs <= 0)
        {
            logger.LogError("Service run interval must be greater than zero.");
            return false;
        }

        bool success = true;
        if (options.PullFromServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: true, cancellationToken);
                LogFailures(report, logger);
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
        if (options.DeployToServers)
        {
            try
            {
                var report = await database.SyncAllAsync(pull: false, cancellationToken);
                LogFailures(report, logger);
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

    private static void LogFailures(GroupSyncReport report, ILogger logger)
    {
        if (report.Errors is not { Count: > 0 } errors)
            return;
        foreach (var (group, message) in errors)
            logger.LogError("Group {Group} synchronization failed: {Message}", group, message);
    }
}
