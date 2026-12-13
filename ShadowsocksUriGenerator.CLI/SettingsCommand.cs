using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI
{
    public static class SettingsCommand
    {
        public static int Print(SettingsRecord settings)
        {
            (string Key, string Value)[] rows =
            [
                ("UserDataUsageDefaultSortBy", settings.UserDataUsageDefaultSortBy.ToString()),
                ("GroupDataUsageDefaultSortBy", settings.GroupDataUsageDefaultSortBy.ToString()),
                ("OutlineServerApplyDefaultUserOnAssociation", settings.OutlineServerApplyDefaultUserOnAssociation.ToString()),
                ("OutlineServerApplyDataLimitOnAssociation", settings.OutlineServerApplyDataLimitOnAssociation.ToString()),
                ("OutlineServerGlobalDefaultUser", settings.OutlineServerGlobalDefaultUser.ToString()),
                ("ApiRequestConcurrency", settings.ApiRequestConcurrency.ToString()),
                ("SsmTrafficRetentionDays", settings.SsmTrafficRetentionDays.ToString()),
                ("ApiServerBaseUrl", settings.ApiServerBaseUrl.ToString()),
                ("ApiServerSecretPath", settings.ApiServerSecretPath.ToString()),
                ("ServiceRunIntervalSecs", settings.ServiceRunIntervalSecs.ToString()),
                ("ServicePullFromServers", settings.ServicePullFromServers.ToString()),
                ("ServiceDeployToServers", settings.ServiceDeployToServers.ToString()),
            ];
            int[] widths =
            [
                ConsoleHelper.MeasureTableColumn("Key", rows.Select(x => x.Key)),
                ConsoleHelper.MeasureTableColumn("Value", rows.Select(x => x.Value)),
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["Key", "Value"]);
            Console.Out.WriteTableBorder(widths);
            foreach (var (key, value) in rows)
                Console.Out.WriteTableRow(widths, [key, value]);
            Console.Out.WriteTableBorder(widths);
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
