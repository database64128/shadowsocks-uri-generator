using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class DatabaseRecovery
{
    public static async Task<int> RunAsync(string onlineConfigDir, string databasePath, CancellationToken cancellationToken)
    {
        var (users, nodes, error) = await Rescuers.FromOnlineConfig(onlineConfigDir, cancellationToken);
        using (nodes)
        {
            if (error is not null || users is null || nodes is null)
            {
                Console.Error.WriteLine($"Recovery failed: {error ?? "No data was recovered."}");
                return 1;
            }
            if (users.UserDict.Count == 0)
            {
                Console.Error.WriteLine("Recovery failed: no users were found in the online config directory.");
                return 1;
            }

            var snapshot = new StorageSnapshot(0, users, nodes, new Settings());
            int result = await NewDatabaseWriter.WriteAsync(databasePath, snapshot, null, cancellationToken);
            if (result == 0)
                Console.WriteLine($"Recovered data into {databasePath}. Settings and Telegram configuration could not be recovered and use defaults.");
            return result;
        }
    }
}
