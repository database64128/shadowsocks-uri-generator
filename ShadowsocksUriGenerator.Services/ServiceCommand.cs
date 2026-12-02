using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.OnlineConfig;

namespace ShadowsocksUriGenerator.Services;

public static class ServiceCommand
{
    public static async Task<int> Run(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }
            if (!await RunIterationAsync(users, nodes, settings, cancellationToken))
                return 1;

            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }

            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(settings.ServiceRunIntervalSecs), cancellationToken);
            }
            catch (TaskCanceledException)
            {
                return 0;
            }
        }
    }

    public static async Task<bool> RunIterationAsync(Users users, Nodes nodes, Settings settings, CancellationToken cancellationToken = default)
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
        if (settings.ServiceGenerateOnlineConfig)
        {
            var errMsg = await SIP008StaticGen.GenerateAndSave(users, nodes, settings, cancellationToken);
            if (errMsg is not null)
                Console.Error.Write(errMsg);
            else
                Console.WriteLine("Generated online config.");
        }
        if (settings.ServiceRegenerateOnlineConfig)
        {
            try
            {
                SIP008StaticGen.Remove(users, settings);
                Console.WriteLine("Cleaned online config.");
            }
            catch (InvalidDataException ex)
            {
                Console.Error.WriteLine(ex.Message);
            }
            var errMsg = await SIP008StaticGen.GenerateAndSave(users, nodes, settings, cancellationToken);
            if (errMsg is not null)
                Console.Error.Write(errMsg);
            else
                Console.WriteLine("Generated online config.");
        }
        return true;
    }
}
