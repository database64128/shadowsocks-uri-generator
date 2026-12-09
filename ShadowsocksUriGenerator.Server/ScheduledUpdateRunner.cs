using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Runs one scheduled pull-and-deploy pass for the SQLite-backed server worker.</summary>
public static class ScheduledUpdateRunner
{
    public static async Task<bool> RunOnceAsync(Users users, Nodes nodes, Settings settings, CancellationToken cancellationToken = default)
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
                await nodes.PullGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings, cancellationToken);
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
                await nodes.DeployGroupsAsync(ReadOnlyMemory<string>.Empty, users, settings, cancellationToken);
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
}
