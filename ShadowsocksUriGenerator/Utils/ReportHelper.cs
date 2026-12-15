using System.Text;

namespace ShadowsocksUriGenerator.Utils
{
    /// <summary>Provides helper methods for generating usage reports.</summary>
    public static class ReportHelper
    {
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
}
