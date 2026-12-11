using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI
{
    public static class SettingsCommand
    {
        public static int Print(SettingsRecord settings)
        {
            Console.Out.WriteTableBorder(42, 40);
            Console.WriteLine($"|{"Key",-42}|{"Value",40}|");
            Console.Out.WriteTableBorder(42, 40);
            Console.WriteLine($"|{"UserDataUsageDefaultSortBy",-42}|{settings.UserDataUsageDefaultSortBy,40}|");
            Console.WriteLine($"|{"GroupDataUsageDefaultSortBy",-42}|{settings.GroupDataUsageDefaultSortBy,40}|");
            Console.WriteLine($"|{"OutlineServerApplyDefaultUserOnAssociation",-42}|{settings.OutlineServerApplyDefaultUserOnAssociation,40}|");
            Console.WriteLine($"|{"OutlineServerApplyDataLimitOnAssociationn",-42}|{settings.OutlineServerApplyDataLimitOnAssociation,40}|");
            Console.WriteLine($"|{"OutlineServerGlobalDefaultUser",-42}|{settings.OutlineServerGlobalDefaultUser,40}|");
            Console.WriteLine($"|{"ApiRequestConcurrency",-42}|{settings.ApiRequestConcurrency,40}|");
            Console.WriteLine($"|{"SsmTrafficRetentionDays",-42}|{settings.SsmTrafficRetentionDays,40}|");
            Console.WriteLine($"|{"ApiServerBaseUrl",-42}|{settings.ApiServerBaseUrl,40}|");
            Console.WriteLine($"|{"ApiServerSecretPath",-42}|{settings.ApiServerSecretPath,40}|");
            Console.WriteLine($"|{"ServiceRunIntervalSecs",-42}|{settings.ServiceRunIntervalSecs,40}|");
            Console.WriteLine($"|{"ServicePullFromServers",-42}|{settings.ServicePullFromServers,40}|");
            Console.WriteLine($"|{"ServiceDeployToServers",-42}|{settings.ServiceDeployToServers,40}|");
            Console.Out.WriteTableBorder(42, 40);
            return 0;
        }

        public static async Task<int> Set(
            SortBy? userDataUsageDefaultSortBy,
            SortBy? groupDataUsageDefaultSortBy,
            bool? outlineServerApplyDefaultUserOnAssociation,
            bool? outlineServerApplyDataLimitOnAssociation,
            string? outlineServerGlobalDefaultUser,
            int? apiRequestConcurrency,
            int? ssmTrafficRetentionDays,
            string? apiServerBaseUrl,
            string? apiServerSecretPath,
            int? serviceRunIntervalSecs,
            bool? servicePullFromServers,
            bool? serviceDeployToServers,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            await new SettingsDatabase(store.Options).SetAsync(settings =>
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
                if (ssmTrafficRetentionDays is int retentionDays)
                    settings.SsmTrafficRetentionDays = retentionDays;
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
            }, cancellationToken);
            return 0;
        }
    }
}
