using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI
{
    public static class SettingsCommand
    {
        public static int Print(SettingsRecord settings)
        {
            int[] widths = [44, 42];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["Key", "Value"]);
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["UserDataUsageDefaultSortBy", settings.UserDataUsageDefaultSortBy.ToString()]);
            Console.Out.WriteTableRow(widths, ["GroupDataUsageDefaultSortBy", settings.GroupDataUsageDefaultSortBy.ToString()]);
            Console.Out.WriteTableRow(widths, ["OutlineServerApplyDefaultUserOnAssociation", settings.OutlineServerApplyDefaultUserOnAssociation.ToString()]);
            Console.Out.WriteTableRow(widths, ["OutlineServerApplyDataLimitOnAssociation", settings.OutlineServerApplyDataLimitOnAssociation.ToString()]);
            Console.Out.WriteTableRow(widths, ["OutlineServerGlobalDefaultUser", settings.OutlineServerGlobalDefaultUser.ToString()]);
            Console.Out.WriteTableRow(widths, ["ApiRequestConcurrency", settings.ApiRequestConcurrency.ToString()]);
            Console.Out.WriteTableRow(widths, ["SsmTrafficRetentionDays", settings.SsmTrafficRetentionDays.ToString()]);
            Console.Out.WriteTableRow(widths, ["ApiServerBaseUrl", settings.ApiServerBaseUrl.ToString()]);
            Console.Out.WriteTableRow(widths, ["ApiServerSecretPath", settings.ApiServerSecretPath.ToString()]);
            Console.Out.WriteTableRow(widths, ["ServiceRunIntervalSecs", settings.ServiceRunIntervalSecs.ToString()]);
            Console.Out.WriteTableRow(widths, ["ServicePullFromServers", settings.ServicePullFromServers.ToString()]);
            Console.Out.WriteTableRow(widths, ["ServiceDeployToServers", settings.ServiceDeployToServers.ToString()]);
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
