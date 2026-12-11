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
            return -1;
        var trafficDb = new TrafficDatabase(store.Options);
        var ssm = await trafficDb.GetSsmGroupAsync(group, range, cancellationToken);
        if (ssm is null)
        {
            Console.WriteLine($"Error: group {group} doesn't exist.");
            return -2;
        }
        var usage = (await trafficDb.ListGroupUsageAsync(range, cancellationToken))
            .FirstOrDefault(x => string.Equals(x.Group, group, StringComparison.Ordinal));

        Console.WriteLine($"{"Group",-18}{group,-32}");
        Console.WriteLine($"{"Range",-18}{range.Describe(),-48}");
        PrintCounters("Total", ssm.Totals, usage?.OutlineBytes ?? 0UL);
        Console.WriteLine($"{"Samples",-18}{ssm.SampleCount,-32}");
        if (usage is not null && usage.DataLimitInBytes != 0UL)
        {
            Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(usage.DataLimitInBytes),-32}");
            Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(usage.BytesRemaining),-32}");
        }
        if (ssm.Users.Count == 0)
            return 0;

        int nameWidth = Math.Max(4, ssm.Users.Max(x => x.UserName.Length)) + 2;
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11, 11, 11, 9, 9);
        Console.WriteLine($"|{"User".PadRight(nameWidth)}|{"Total",11}|{"Download",11}|{"Upload",11}|{"Down Pkts",11}|{"Up Pkts",11}|{"TCP",9}|{"UDP",9}|");
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11, 11, 11, 9, 9);
        foreach (var user in ssm.Users)
            Console.WriteLine($"|{user.UserName.PadRight(nameWidth)}|{Bytes(user.Counters.TotalBytes),11}|{Bytes(user.Counters.DownlinkBytes),11}|{Bytes(user.Counters.UplinkBytes),11}|{user.Counters.DownlinkPackets,11}|{user.Counters.UplinkPackets,11}|{user.Counters.TcpSessions,9}|{user.Counters.UdpSessions,9}|");
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11, 11, 11, 9, 9);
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
            return -1;
        if (range.From is null || range.ToExclusive is null)
        {
            Console.WriteLine("Error: both --from and --to are required for deleting traffic samples.");
            return -1;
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
            return -1;
        var user = await new AdminDatabase(store.Options).GetUserAsync(userName, cancellationToken);
        if (user is null)
        {
            Console.WriteLine($"Error: user {userName} doesn't exist.");
            return -2;
        }
        var trafficDb = new TrafficDatabase(store.Options);
        var ssm = await trafficDb.GetSsmUserAsync(user.Id, user.Name, range, cancellationToken);
        var usage = await trafficDb.GetUserUsageAsync(user.Id, user.Name, range, cancellationToken);
        var total = ssm.Aggregate(TrafficCounters.Zero, (sum, row) => sum.Add(row.Counters));
        ulong outlineBytes = usage.Aggregate(0UL, (sum, row) => sum + row.OutlineBytes);

        Console.WriteLine($"{"User",-18}{user.Name,-32}");
        Console.WriteLine($"{"Range",-18}{range.Describe(),-48}");
        PrintCounters("Total", total, outlineBytes);
        if (user.DataLimitInBytes != 0UL)
        {
            Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes),-32}");
            Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes > user.BytesUsed ? user.DataLimitInBytes - user.BytesUsed : 0UL),-32}");
        }
        if (ssm.Count == 0)
            return 0;

        int nameWidth = Math.Max(5, ssm.Max(x => x.Group.Length)) + 2;
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11);
        Console.WriteLine($"|{"Group".PadRight(nameWidth)}|{"Total",11}|{"Download",11}|{"Upload",11}|");
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11);
        foreach (var row in ssm)
        {
            Console.WriteLine($"|{row.Group.PadRight(nameWidth)}|{Bytes(row.Counters.TotalBytes),11}|{Bytes(row.Counters.DownlinkBytes),11}|{Bytes(row.Counters.UplinkBytes),11}|");
        }
        Console.Out.WriteTableBorder(nameWidth, 11, 11, 11);
        return 0;
    }

    private static void PrintCounters(string label, TrafficCounters counters, ulong outlineBytes)
    {
        Console.WriteLine($"{label,-18}{InteractionHelper.HumanReadableDataString1024(counters.TotalBytes),-32}");
        Console.WriteLine($"{"Download",-18}{InteractionHelper.HumanReadableDataString1024(counters.DownlinkBytes),-32}");
        Console.WriteLine($"{"Upload",-18}{InteractionHelper.HumanReadableDataString1024(counters.UplinkBytes),-32}");
        Console.WriteLine($"{"Downlink packets",-18}{counters.DownlinkPackets,-32}");
        Console.WriteLine($"{"Uplink packets",-18}{counters.UplinkPackets,-32}");
        Console.WriteLine($"{"TCP sessions",-18}{counters.TcpSessions,-32}");
        Console.WriteLine($"{"UDP sessions",-18}{counters.UdpSessions,-32}");
        if (outlineBytes != 0UL)
            Console.WriteLine($"{"Outline current",-18}{InteractionHelper.HumanReadableDataString1024(outlineBytes),-32}");
    }

    private static string Bytes(ulong bytes) => InteractionHelper.HumanReadableDataString1024(bytes);

    private static bool TryParseRange(string? from, string? to, out TrafficRange range)
    {
        if (TrafficRange.TryParseRange(from, to, out range))
            return true;
        Console.WriteLine("Error: invalid time range. Use --from yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant --to is exclusive.");
        return false;
    }
}
