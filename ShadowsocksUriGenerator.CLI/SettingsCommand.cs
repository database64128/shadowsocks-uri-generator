using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI
{
    public static class SettingsCommand
    {
        public static async Task<int> Get(CancellationToken cancellationToken = default)
        {
            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }

            return Print(settings);
        }

        public static int Print(Settings settings)
        {
            ConsoleHelper.PrintTableBorder(42, 40);
            Console.WriteLine($"|{"Key",-42}|{"Value",40}|");
            ConsoleHelper.PrintTableBorder(42, 40);

            Console.WriteLine($"|{"Version",-42}|{settings.Version,40}|");
            Console.WriteLine($"|{"UserDataUsageDefaultSortBy",-42}|{settings.UserDataUsageDefaultSortBy,40}|");
            Console.WriteLine($"|{"GroupDataUsageDefaultSortBy",-42}|{settings.GroupDataUsageDefaultSortBy,40}|");
            Console.WriteLine($"|{"OutlineServerApplyDefaultUserOnAssociation",-42}|{settings.OutlineServerApplyDefaultUserOnAssociation,40}|");
            Console.WriteLine($"|{"OutlineServerApplyDataLimitOnAssociationn",-42}|{settings.OutlineServerApplyDataLimitOnAssociation,40}|");
            Console.WriteLine($"|{"OutlineServerGlobalDefaultUser",-42}|{settings.OutlineServerGlobalDefaultUser,40}|");
            Console.WriteLine($"|{"ApiRequestConcurrency",-42}|{settings.ApiRequestConcurrency,40}|");
            Console.WriteLine($"|{"ApiServerBaseUrl",-42}|{settings.ApiServerBaseUrl,40}|");
            Console.WriteLine($"|{"ApiServerSecretPath",-42}|{settings.ApiServerSecretPath,40}|");
            Console.WriteLine($"|{"ServiceRunIntervalSecs",-42}|{settings.ServiceRunIntervalSecs,40}|");
            Console.WriteLine($"|{"ServicePullFromServers",-42}|{settings.ServicePullFromServers,40}|");
            Console.WriteLine($"|{"ServiceDeployToServers",-42}|{settings.ServiceDeployToServers,40}|");

            ConsoleHelper.PrintTableBorder(42, 40);

            return 0;
        }

        public static async Task<int> Set(
            SortBy? userDataUsageDefaultSortBy,
            SortBy? groupDataUsageDefaultSortBy,
            bool? outlineServerApplyDefaultUserOnAssociation,
            bool? outlineServerApplyDataLimitOnAssociation,
            string? outlineServerGlobalDefaultUser,
            int? apiRequestConcurrency,
            string? apiServerBaseUrl,
            string? apiServerSecretPath,
            int? serviceRunIntervalSecs,
            bool? servicePullFromServers,
            bool? serviceDeployToServers,
            SnapshotStore? store = null,
            CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) =>
                {
                    Apply(snapshot.Settings);
                    return Task.FromResult(0);
                }, cancellationToken);

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }

            Apply(settings);
            var saveSettingsErrMsg = await Settings.SaveSettingsAsync(settings, cancellationToken);
            if (saveSettingsErrMsg is not null)
            {
                Console.WriteLine(saveSettingsErrMsg);
                return 1;
            }
            return 0;

            void Apply(Settings settings)
            {
                if (userDataUsageDefaultSortBy is SortBy userSortBy)
                    settings.UserDataUsageDefaultSortBy = userSortBy;
                if (groupDataUsageDefaultSortBy is SortBy groupSortBy)
                    settings.GroupDataUsageDefaultSortBy = groupSortBy;

                if (outlineServerApplyDefaultUserOnAssociation is bool applyDefaultUserOnAssociation)
                    settings.OutlineServerApplyDefaultUserOnAssociation = applyDefaultUserOnAssociation;
                if (outlineServerApplyDataLimitOnAssociation is bool applyDataLimitOnAssociation)
                    settings.OutlineServerApplyDataLimitOnAssociation = applyDataLimitOnAssociation;
                if (!string.IsNullOrEmpty(outlineServerGlobalDefaultUser))
                    settings.OutlineServerGlobalDefaultUser = outlineServerGlobalDefaultUser;

                if (apiRequestConcurrency is int concurrency)
                    settings.ApiRequestConcurrency = concurrency;

                if (!string.IsNullOrEmpty(apiServerBaseUrl))
                    settings.ApiServerBaseUrl = apiServerBaseUrl;
                if (!string.IsNullOrEmpty(apiServerSecretPath))
                    settings.ApiServerSecretPath = apiServerSecretPath;

                if (serviceRunIntervalSecs is int intervalSecs)
                    settings.ServiceRunIntervalSecs = intervalSecs;
                if (servicePullFromServers is bool pullFromServers)
                    settings.ServicePullFromServers = pullFromServers;
                if (serviceDeployToServers is bool deployToServers)
                    settings.ServiceDeployToServers = deployToServers;
            }
        }
    }
}
