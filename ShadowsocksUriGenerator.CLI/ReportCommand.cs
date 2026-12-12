using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Text;

namespace ShadowsocksUriGenerator.CLI
{
    public static class ReportCommand
    {
        private sealed record UsageRow(
            string Name,
            ulong BytesUsed,
            ulong BytesDownlink,
            ulong BytesUplink,
            ulong BytesRemaining);

        public static async Task<int> Generate(SortBy? groupSortBy, SortBy? userSortBy, string? csvOutdir, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var range = TrafficRange.Last30Days(DateTimeOffset.UtcNow);
            var groupUsage = await new TrafficDatabase(store.Options).ListGroupUsageAsync(range, cancellationToken);
            var userRecords = await new AdminDatabase(store.Options).ListUsersAsync(cancellationToken);
            var members = groupUsage.SelectMany(x => x.Members).ToArray();
            var userUsage = userRecords.Select(user =>
            {
                var rows = members.Where(x => string.Equals(x.UserName, user.Name, StringComparison.Ordinal)).ToArray();
                var traffic = rows.Aggregate(TrafficCounters.Zero, (sum, row) => sum.Add(row.Traffic));
                ulong outlineBytes = rows.Aggregate(0UL, (sum, row) => sum + row.OutlineBytes);
                ulong lifetime = rows.Aggregate(0UL, (sum, row) => sum + row.LifetimeBytesUsed);
                ulong remaining = user.DataLimitInBytes > lifetime ? user.DataLimitInBytes - lifetime : 0UL;
                return new UsageRow(
                    user.Name,
                    traffic.TotalBytes + outlineBytes,
                    traffic.DownlinkBytes,
                    traffic.UplinkBytes,
                    remaining);
            }).ToList();
            var groups = groupUsage.Select(x => new UsageRow(
                x.Group,
                x.TotalBytes + x.OutlineBytes,
                x.Traffic.DownlinkBytes,
                x.Traffic.UplinkBytes,
                x.BytesRemaining)).ToList();

            var settings = await new SettingsDatabase(store.Options).GetAsync(cancellationToken);
            ulong totalBytesUsed = groups.Aggregate(0UL, (sum, x) => sum + x.BytesUsed);
            ulong totalBytesRemaining = groups.Any(x => x.BytesRemaining != 0UL)
                ? groups.Aggregate(0UL, (sum, x) => sum + x.BytesRemaining)
                : 0UL;

            int groupWidth = Math.Max(5, groups.Select(x => x.Name.Length).DefaultIfEmpty().Max()) + 2;
            int userWidth = Math.Max(4, userUsage.Select(x => x.Name.Length).DefaultIfEmpty().Max()) + 2;

            var sortedGroups = (groupSortBy ?? settings.GroupDataUsageDefaultSortBy) switch
            {
                SortBy.DefaultDescending => Enumerable.Reverse(groups),
                SortBy.NameAscending => groups.OrderBy(x => x.Name),
                SortBy.NameDescending => groups.OrderByDescending(x => x.Name),
                SortBy.DataUsedAscending => groups.OrderBy(x => x.BytesUsed),
                SortBy.DataUsedDescending => groups.OrderByDescending(x => x.BytesUsed),
                SortBy.DataRemainingAscending => groups.OrderBy(x => x.BytesRemaining),
                SortBy.DataRemainingDescending => groups.OrderByDescending(x => x.BytesRemaining),
                _ => groups,
            };
            var sortedUsers = (userSortBy ?? settings.UserDataUsageDefaultSortBy) switch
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
            PrintRows(sortedGroups, groupWidth, "Group");
            Console.WriteLine();
            Console.WriteLine("Data usage by user");
            PrintRows(sortedUsers, userWidth, "User");

            if (!string.IsNullOrEmpty(csvOutdir))
            {
                var (dataUsageByGroup, dataUsageByUser) = ReportHelper.GenerateDataUsageCSV(
                    [.. sortedGroups.Select(x => (x.Name, x.BytesUsed, x.BytesRemaining))],
                    [.. sortedUsers.Select(x => (x.Name, x.BytesUsed, x.BytesRemaining))]);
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

        private static void PrintRows(IEnumerable<UsageRow> rows, int nameWidth, string heading)
        {
            var records = rows.ToArray();
            bool showRemaining = records.Any(x => x.BytesRemaining != 0UL);
            int[] widths = showRemaining ? [nameWidth, 13, 13, 13, 18] : [nameWidth, 13, 13, 13];
            bool[] rightAligned = showRemaining ? [false, true, true, true, true] : [false, true, true, true];

            var builder = new StringBuilder();
            TableFormatting.WriteBorder(builder, widths);
            TableFormatting.AppendRow(
                builder,
                widths,
                rightAligned,
                showRemaining ? [heading, "Total", "Download", "Upload", "Remaining"] : [heading, "Total", "Download", "Upload"]);
            TableFormatting.WriteBorder(builder, widths);
            foreach (var record in records)
            {
                TableFormatting.AppendRow(
                    builder,
                    widths,
                    rightAligned,
                    showRemaining
                        ? [record.Name, Format(record.BytesUsed), Format(record.BytesDownlink), Format(record.BytesUplink), Format(record.BytesRemaining)]
                        : [record.Name, Format(record.BytesUsed), Format(record.BytesDownlink), Format(record.BytesUplink)]);
            }
            TableFormatting.WriteBorder(builder, widths);
            Console.Write(builder.ToString());
        }

        private static string Format(ulong bytes) => bytes != 0UL
            ? InteractionHelper.HumanReadableDataString1024(bytes)
            : string.Empty;
    }
}
