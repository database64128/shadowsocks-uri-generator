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
                ("ApiRequestConcurrency", settings.ApiRequestConcurrency.ToString()),
                ("SsmTrafficRetentionDays", settings.SsmTrafficRetentionDays.ToString()),
                ("ApiServerBaseUrl", settings.ApiServerBaseUrl.ToString()),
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
            int? apiRequestConcurrency,
            int? ssmTrafficRetentionDays,
            string? apiServerBaseUrl,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            if (apiRequestConcurrency is <= 0)
            {
                Console.Error.WriteLine("Error: --api-request-concurrency must be greater than zero.");
                return 1;
            }

            await new SettingsDatabase(store.Options).SetAsync(settings =>
            {
                if (apiRequestConcurrency is int concurrency)
                    settings.ApiRequestConcurrency = concurrency;
                if (ssmTrafficRetentionDays is int retentionDays)
                    settings.SsmTrafficRetentionDays = retentionDays;
                if (apiServerBaseUrl is not null)
                    settings.ApiServerBaseUrl = apiServerBaseUrl;
            }, cancellationToken);
            return 0;
        }
    }
}
