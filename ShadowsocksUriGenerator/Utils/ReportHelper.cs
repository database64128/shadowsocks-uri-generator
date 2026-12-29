using ShadowsocksUriGenerator.Storage;
using System.Text;

namespace ShadowsocksUriGenerator.Utils;

/// <summary>Provides helper methods for generating usage reports.</summary>
public static class ReportHelper
{
    /// <summary>
    /// Sums each user's usage over all groups in a report. Usage that belongs to no local user is left out, even when
    /// it is recorded under the name of an existing user.
    /// </summary>
    public static IEnumerable<(string Name, long Total, long Downlink, long Uplink, long Remaining)> SummarizeUsers(
        IEnumerable<TrafficGroupUsage> groups,
        IEnumerable<(int Id, string Name, long DataLimitInBytes)> users)
    {
        var usageByUserId = groups.SelectMany(x => x.Members).ToLookup(x => x.UserId);
        return users.Select(user =>
        {
            var traffic = TrafficCounters.Zero;
            long outlineBytes = 0L;
            long lifetimeBytes = 0L;
            foreach (var usage in usageByUserId[user.Id])
            {
                traffic = traffic.Add(usage.Traffic);
                outlineBytes += usage.OutlineBytes;
                lifetimeBytes += usage.LifetimeBytesUsed;
            }
            return (
                user.Name,
                traffic.TotalBytes + outlineBytes,
                traffic.DownlinkBytes,
                traffic.UplinkBytes,
                user.DataLimitInBytes > lifetimeBytes ? user.DataLimitInBytes - lifetimeBytes : 0L);
        });
    }

    /// <summary>Formats the name in a usage or limit row, marking rows that belong to no local user.</summary>
    public static string FormatUserName(string userName, int? userId) =>
        userId is null ? $"{userName} (unlinked)".TrimStart() : userName;

    /// <summary>Generates CSV reports of data usage grouped by group and by user.</summary>
    public static (string dataUsageByGroup, string dataUsageByUser) GenerateDataUsageCSV(
        IEnumerable<(string group, long bytesUsed, long bytesRemaining)> recordsByGroup,
        IEnumerable<(string username, long bytesUsed, long bytesRemaining)> recordsByUser)
    {
        var groupSB = new StringBuilder();
        groupSB.Append("Group,Data Used,Data Remaining\r\n");
        foreach (var (group, bytesUsed, bytesRemaining) in recordsByGroup)
        {
            AppendCsvName(groupSB, group);
            if (bytesUsed > 0L)
                groupSB.Append($",{bytesUsed}");
            else
                groupSB.Append(',');
            if (bytesRemaining > 0L)
                groupSB.Append($",{bytesRemaining}\r\n");
            else
                groupSB.Append(",\r\n");
        }

        var userSB = new StringBuilder();
        userSB.Append("User,Data Used,Data Remaining\r\n");
        foreach (var (username, bytesUsed, bytesRemaining) in recordsByUser)
        {
            AppendCsvName(userSB, username);
            if (bytesUsed > 0L)
                userSB.Append($",{bytesUsed}");
            else
                userSB.Append(',');
            if (bytesRemaining > 0L)
                userSB.Append($",{bytesRemaining}\r\n");
            else
                userSB.Append(",\r\n");
        }

        return (groupSB.ToString(), userSB.ToString());
    }

    private static void AppendCsvName(StringBuilder builder, string name)
    {
        if (!name.AsSpan().ContainsAny(",\"\r\n"))
        {
            builder.Append(name);
            return;
        }

        builder.Append('"').Append(name.Replace("\"", "\"\"")).Append('"');
    }
}
