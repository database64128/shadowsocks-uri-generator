using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI
{
    public static class ReportCommand
    {
        public static async Task<int> Generate(SortBy? groupSortBy, SortBy? userSortBy, string? csvOutdir, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var groupUsage = (await new GroupDatabase(store.Options).ListDataUsageAsync(cancellationToken)).ToList();
            var userUsage = (await new AdminDatabase(store.Options).ListUserDataUsageAsync(cancellationToken)).ToList();
            var settings = await new SettingsDatabase(store.Options).GetAsync(cancellationToken);
            ulong totalBytesUsed = groupUsage.Aggregate(0UL, (sum, x) => sum + x.BytesUsed);
            ulong totalBytesRemaining = groupUsage.All(x => x.BytesRemaining == 0UL) ? 0UL : groupUsage.Aggregate(0UL, (sum, x) => sum + x.BytesRemaining);

            int groupWidth = Math.Max(5, groupUsage.Select(x => x.Name.Length).DefaultIfEmpty().Max()) + 2;
            int userWidth = Math.Max(4, userUsage.Select(x => x.Name.Length).DefaultIfEmpty().Max()) + 2;

            var groups = (groupSortBy ?? settings.GroupDataUsageDefaultSortBy) switch
            {
                SortBy.DefaultDescending => Enumerable.Reverse(groupUsage),
                SortBy.NameAscending => groupUsage.OrderBy(x => x.Name),
                SortBy.NameDescending => groupUsage.OrderByDescending(x => x.Name),
                SortBy.DataUsedAscending => groupUsage.OrderBy(x => x.BytesUsed),
                SortBy.DataUsedDescending => groupUsage.OrderByDescending(x => x.BytesUsed),
                SortBy.DataRemainingAscending => groupUsage.OrderBy(x => x.BytesRemaining),
                SortBy.DataRemainingDescending => groupUsage.OrderByDescending(x => x.BytesRemaining),
                _ => groupUsage,
            };
            var users = (userSortBy ?? settings.UserDataUsageDefaultSortBy) switch
            {
                SortBy.DefaultDescending => Enumerable.Reverse(userUsage),
                SortBy.NameAscending => userUsage.OrderBy(x => x.Name),
                SortBy.NameDescending => userUsage.OrderByDescending(x => x.Name),
                SortBy.DataUsedAscending => userUsage.OrderBy(x => x.BytesUsed),
                SortBy.DataUsedDescending => userUsage.OrderByDescending(x => x.BytesUsed),
                SortBy.DataRemainingAscending => userUsage.OrderBy(x => x.BytesRemaining),
                SortBy.DataRemainingDescending => userUsage.OrderByDescending(x => x.BytesRemaining),
                _ => userUsage,
            };

            Console.WriteLine("In the last 30 days:");
            Console.WriteLine();
            if (totalBytesUsed != 0UL)
                Console.WriteLine($"{"Total data used",-24}{InteractionHelper.HumanReadableDataString1024(totalBytesUsed)}");
            if (totalBytesRemaining != 0UL)
                Console.WriteLine($"{"Total data remaining",-24}{InteractionHelper.HumanReadableDataString1024(totalBytesRemaining)}");
            Console.WriteLine();
            Console.WriteLine("Data usage by group");
            PrintRows(groups.Select(x => (x.Name, x.BytesUsed, x.BytesRemaining)), groupWidth, "Group");
            Console.WriteLine();
            Console.WriteLine("Data usage by user");
            PrintRows(users.Select(x => (x.Name, x.BytesUsed, x.BytesRemaining)), userWidth, "User");

            if (!string.IsNullOrEmpty(csvOutdir))
            {
                var (dataUsageByGroup, dataUsageByUser) = ReportHelper.GenerateDataUsageCSV([.. groups], [.. users]);
                try
                {
                    _ = Directory.CreateDirectory(csvOutdir);
                    await Task.WhenAll(
                        File.WriteAllTextAsync($"{csvOutdir}/data-usage-by-group.csv", dataUsageByGroup, cancellationToken),
                        File.WriteAllTextAsync($"{csvOutdir}/data-usage-by-user.csv", dataUsageByUser, cancellationToken));
                    Console.WriteLine();
                    Console.WriteLine($"Written to {csvOutdir}/data-usage-by-group.csv");
                    Console.WriteLine($"Written to {csvOutdir}/data-usage-by-user.csv");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Error when saving CSV: {ex.Message}");
                    return 1;
                }
            }
            return 0;
        }

        private static void PrintRows(IEnumerable<(string Name, ulong BytesUsed, ulong BytesRemaining)> rows, int width, string heading)
        {
            var records = rows.ToArray();
            if (records.All(x => x.BytesRemaining == 0UL))
            {
                ConsoleHelper.PrintTableBorder(width, 11);
                Console.WriteLine($"|{heading.PadRight(width)}|{"Data Used",11}|");
                ConsoleHelper.PrintTableBorder(width, 11);
                foreach (var row in records)
                    Console.WriteLine($"|{row.Name.PadRight(width)}|{(row.BytesUsed != 0UL ? InteractionHelper.HumanReadableDataString1024(row.BytesUsed) : string.Empty),11}|");
                ConsoleHelper.PrintTableBorder(width, 11);
            }
            else
            {
                ConsoleHelper.PrintTableBorder(width, 11, 16);
                Console.WriteLine($"|{heading.PadRight(width)}|{"Data Used",11}|{"Data Remaining",16}|");
                ConsoleHelper.PrintTableBorder(width, 11, 16);
                foreach (var row in records)
                    Console.WriteLine($"|{row.Name.PadRight(width)}|{(row.BytesUsed != 0UL ? InteractionHelper.HumanReadableDataString1024(row.BytesUsed) : string.Empty),11}|{(row.BytesRemaining != 0UL ? InteractionHelper.HumanReadableDataString1024(row.BytesRemaining) : string.Empty),16}|");
                ConsoleHelper.PrintTableBorder(width, 11, 16);
            }
        }
    }
}
