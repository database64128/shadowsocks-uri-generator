using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.CLI;

internal static class TrafficCommand
{
    public static async Task<int> GetGroupAsync(
        string group,
        string? from,
        string? to,
        StorageDatabase store,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseRange(from, to, out var range))
            return 1;
        var trafficDb = new TrafficDatabase(store.Options);
        var ssm = await trafficDb.GetSsmGroupAsync(group, range, cancellationToken);
        if (ssm is null)
        {
            Console.Error.WriteLine($"Error: group {group} doesn't exist.");
            return 1;
        }
        var usage = (await trafficDb.ListGroupUsageAsync(range, cancellationToken))
            .FirstOrDefault(x => string.Equals(x.Group, group, StringComparison.Ordinal));

        Console.WriteLine($"{"Group",-18}{group}");
        Console.WriteLine($"{"Range",-18}{range.Describe()}");
        PrintCounters("Total", ssm.Totals, usage?.OutlineBytes ?? 0L);
        Console.WriteLine($"{"Samples",-18}{ssm.SampleCount}");
        if (usage is not null && usage.DataLimitInBytes != 0L)
        {
            Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(usage.DataLimitInBytes)}");
            Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(usage.BytesRemaining)}");
        }
        if (ssm.Users.Count == 0)
            return 0;

        var rows = ssm.Users.Select(user => (
            UserName: ReportHelper.FormatUserName(user.UserName, user.UserId),
            Total: Bytes(user.Counters.TotalBytes),
            Download: Bytes(user.Counters.DownlinkBytes),
            Upload: Bytes(user.Counters.UplinkBytes),
            DownPackets: user.Counters.DownlinkPackets.ToString(),
            UpPackets: user.Counters.UplinkPackets.ToString(),
            Tcp: user.Counters.TcpSessions.ToString(),
            Udp: user.Counters.UdpSessions.ToString())).ToArray();
        int[] widths = [
            ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.UserName)),
            ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
            ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
            ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
            ConsoleHelper.MeasureTableColumn("Down Pkts", rows.Select(x => x.DownPackets)),
            ConsoleHelper.MeasureTableColumn("Up Pkts", rows.Select(x => x.UpPackets)),
            ConsoleHelper.MeasureTableColumn("TCP", rows.Select(x => x.Tcp)),
            ConsoleHelper.MeasureTableColumn("UDP", rows.Select(x => x.Udp)),
        ];
        Console.Out.WriteTableBorder(widths);
        Console.Out.WriteTableRow(widths, ["User", "Total", "Download", "Upload", "Down Pkts", "Up Pkts", "TCP", "UDP"]);
        Console.Out.WriteTableBorder(widths);
        foreach (var (UserName, Total, Download, Upload, DownPackets, UpPackets, Tcp, Udp) in rows)
        {
            Console.Out.WriteTableRow(widths, [
                UserName,
                Total,
                Download,
                Upload,
                DownPackets,
                UpPackets,
                Tcp,
                Udp,
            ]);
        }
        Console.Out.WriteTableBorder(widths);
        return 0;
    }

    public static async Task<int> DeleteGroupAsync(
        string group,
        string? from,
        string? to,
        StorageDatabase store,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseRange(from, to, out var range))
            return 1;
        if (range.From is null || range.ToExclusive is null)
        {
            Console.Error.WriteLine("Error: both --from and --to are required for deleting traffic samples.");
            return 1;
        }
        if (await new GroupDatabase(store.Options).GetAsync(group, cancellationToken) is null)
        {
            Console.Error.WriteLine($"Error: group {group} doesn't exist.");
            return 1;
        }
        int removed = await new TrafficDatabase(store.Options).DeleteSsmGroupRangeAsync(group, range, cancellationToken);
        Console.WriteLine($"Deleted {removed} traffic sample(s) for group {group} in {range.Describe()}.");
        return 0;
    }

    public static async Task<int> GetUserAsync(
        string userName,
        string? from,
        string? to,
        StorageDatabase store,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseRange(from, to, out var range))
            return 1;
        var user = await new AdminDatabase(store.Options).GetUserAsync(userName, cancellationToken);
        if (user is null)
        {
            Console.Error.WriteLine($"Error: user {userName} doesn't exist.");
            return 1;
        }
        var trafficDb = new TrafficDatabase(store.Options);
        var ssm = await trafficDb.GetSsmUserAsync(user.Id, range, cancellationToken);
        var usage = await trafficDb.GetUserUsageAsync(user.Id, range, cancellationToken);
        var total = ssm.Aggregate(TrafficCounters.Zero, (sum, row) => sum.Add(row.Counters));
        long outlineBytes = usage.Aggregate(0L, (sum, row) => sum + row.OutlineBytes);

        Console.WriteLine($"{"User",-18}{user.Name}");
        Console.WriteLine($"{"Range",-18}{range.Describe()}");
        PrintCounters("Total", total, outlineBytes);
        if (user.DataLimitInBytes != 0L)
        {
            Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes)}");
            Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes > user.BytesUsed ? user.DataLimitInBytes - user.BytesUsed : 0L)}");
        }
        if (ssm.Count == 0)
            return 0;

        var rows = ssm.Select(row => (
            row.Group,
            Total: Bytes(row.Counters.TotalBytes),
            Download: Bytes(row.Counters.DownlinkBytes),
            Upload: Bytes(row.Counters.UplinkBytes))).ToArray();
        int[] widths = [
            ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Group)),
            ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
            ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
            ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
        ];
        Console.Out.WriteTableBorder(widths);
        Console.Out.WriteTableRow(widths, ["Group", "Total", "Download", "Upload"]);
        Console.Out.WriteTableBorder(widths);
        foreach (var (Group, Total, Download, Upload) in rows)
            Console.Out.WriteTableRow(widths, [Group, Total, Download, Upload]);
        Console.Out.WriteTableBorder(widths);
        return 0;
    }

    private static void PrintCounters(string label, TrafficCounters counters, long outlineBytes)
    {
        Console.WriteLine($"{label,-18}{InteractionHelper.HumanReadableDataString1024(counters.TotalBytes)}");
        Console.WriteLine($"{"Download",-18}{InteractionHelper.HumanReadableDataString1024(counters.DownlinkBytes)}");
        Console.WriteLine($"{"Upload",-18}{InteractionHelper.HumanReadableDataString1024(counters.UplinkBytes)}");
        Console.WriteLine($"{"Downlink packets",-18}{counters.DownlinkPackets}");
        Console.WriteLine($"{"Uplink packets",-18}{counters.UplinkPackets}");
        Console.WriteLine($"{"TCP sessions",-18}{counters.TcpSessions}");
        Console.WriteLine($"{"UDP sessions",-18}{counters.UdpSessions}");
        if (outlineBytes != 0L)
            Console.WriteLine($"{"Outline current",-18}{InteractionHelper.HumanReadableDataString1024(outlineBytes)}");
    }

    private static string Bytes(long bytes) => InteractionHelper.HumanReadableDataString1024(bytes);

    private static bool TryParseRange(string? from, string? to, out TrafficRange range)
    {
        if (TrafficRange.TryParseRange(from, to, out range))
            return true;
        Console.Error.WriteLine("Error: invalid time range. Use --from yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant --to is exclusive.");
        return false;
    }
}
