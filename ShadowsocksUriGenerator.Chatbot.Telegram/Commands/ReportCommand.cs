using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ReportCommand
{
    public static Task<string> ReportAsync(CommandContext context, CancellationToken cancellationToken = default)
        => GenerateReportAsync(context, context.Argument, cancellationToken);

    public static Task<string> ReportCsvAsync(CommandContext context, CancellationToken cancellationToken = default)
        => GenerateReportAsync(context, "csv", cancellationToken);

    private static async Task<string> GenerateReportAsync(
        CommandContext context,
        string? argument,
        CancellationToken cancellationToken)
    {
        if (!context.Config.UsersCanSeeAllUsers || !context.Config.UsersCanSeeAllGroups || !context.Config.UsersCanSeeGroupDataUsage)
            return await context.ReplyAsync(@"You are not authorized to view the report\.", cancellationToken, "permission denied");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is null)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        var range = TrafficRange.Last30Days(DateTimeOffset.UtcNow);
        var groupRecords = await new TrafficDatabase(context.DatabaseOptions).ListGroupUsageAsync(range, cancellationToken);
        var userRecords = await context.Database.ListUsersAsync(cancellationToken);
        var members = groupRecords.SelectMany(x => x.Members).ToArray();
        var byUser = userRecords.Select(user =>
        {
            var rows = members.Where(x => string.Equals(x.UserName, user.Name, StringComparison.Ordinal)).ToArray();
            var traffic = rows.Aggregate(TrafficCounters.Zero, (sum, row) => sum.Add(row.Traffic));
            ulong outlineBytes = rows.Aggregate(0UL, (sum, row) => sum + row.OutlineBytes);
            ulong lifetime = rows.Aggregate(0UL, (sum, row) => sum + row.LifetimeBytesUsed);
            ulong remaining = user.DataLimitInBytes > lifetime ? user.DataLimitInBytes - lifetime : 0UL;
            return (user.Name, Total: traffic.TotalBytes + outlineBytes, traffic.DownlinkBytes, traffic.UplinkBytes, Remaining: remaining);
        }).OrderByDescending(x => x.Total).ToArray();

        ulong totalBytesUsed = groupRecords.Aggregate(0UL, (total, x) => total + x.TotalBytes + x.OutlineBytes);
        ulong totalBytesRemaining = groupRecords.Where(x => x.DataLimitInBytes != 0UL).Aggregate(0UL, (total, x) => total + x.BytesRemaining);
        var groups = groupRecords
            .OrderByDescending(x => x.TotalBytes + x.OutlineBytes)
            .Select(x => (x.Group, Total: x.TotalBytes + x.OutlineBytes, x.Traffic.DownlinkBytes, x.Traffic.UplinkBytes, x.BytesRemaining))
            .ToArray();

        var replyBuilder = new StringBuilder();
        replyBuilder.AppendLine(@"In the last 30 days \(UTC\):");
        replyBuilder.AppendLine();
        if (totalBytesUsed != 0UL)
            replyBuilder.AppendLine($"Total data used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(totalBytesUsed))}*");
        if (totalBytesRemaining != 0UL)
            replyBuilder.AppendLine($"Total data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(totalBytesRemaining))}*");

        if (string.Equals(argument, "csv", StringComparison.Ordinal))
        {
            var (dataUsageByGroup, dataUsageByUser) = ReportHelper.GenerateDataUsageCSV(
                [.. groups.Select(x => (x.Group, x.Total, x.BytesRemaining))],
                [.. byUser.Select(x => (x.Name, x.Total, x.Remaining))]);
            Task sendSummary = context.BotClient.SendMessage(
                context.Message.Chat.Id,
                replyBuilder.ToString(),
                parseMode: ParseMode.MarkdownV2,
                cancellationToken: cancellationToken);
            Task sendGroup = context.BotClient.SendTextFileFromStringAsync(
                context.Message.Chat.Id,
                "data-usage-by-group.csv",
                dataUsageByGroup,
                caption: "Data usage by group",
                cancellationToken: cancellationToken);
            Task sendUser = context.BotClient.SendTextFileFromStringAsync(
                context.Message.Chat.Id,
                "data-usage-by-user.csv",
                dataUsageByUser,
                caption: "Data usage by user",
                cancellationToken: cancellationToken);
            await Task.WhenAll(sendSummary, sendGroup, sendUser);
            return "success";
        }

        var byGroup = BuildTable("*Data usage by group*", "Group", groups);
        var byUserTable = BuildTable("*Data usage by user*", "User", byUser);

        if (replyBuilder.Length + Environment.NewLine.Length + byGroup.Length + Environment.NewLine.Length + byUserTable.Length <= 4096)
        {
            replyBuilder.AppendLine();
            replyBuilder.Append(byGroup);
            replyBuilder.AppendLine();
            replyBuilder.Append(byUserTable);
            return await context.ReplyAsync(replyBuilder.ToString(), cancellationToken);
        }

        _ = await context.BotClient.SendMessage(
            context.Message.Chat.Id,
            replyBuilder.ToString(),
            parseMode: ParseMode.MarkdownV2,
            replyParameters: context.Message,
            cancellationToken: cancellationToken);
        _ = await context.BotClient.SendPossiblyLongTextMessageAsync(
            context.Message.Chat.Id,
            byGroup,
            parseMode: ParseMode.MarkdownV2,
            cancellationToken: cancellationToken);
        _ = await context.BotClient.SendPossiblyLongTextMessageAsync(
            context.Message.Chat.Id,
            byUserTable,
            parseMode: ParseMode.MarkdownV2,
            cancellationToken: cancellationToken);
        return "success";
    }

    private static string BuildTable(
        string title,
        string nameHeader,
        IEnumerable<(string Name, ulong Total, ulong Downlink, ulong Uplink, ulong Remaining)> records)
    {
        var rows = records.Select(record => (
            Name: ChatHelper.EscapeMarkdownV2CodeBlock(record.Name),
            Total: Format(record.Total),
            Downlink: Format(record.Downlink),
            Uplink: Format(record.Uplink),
            Remaining: Format(record.Remaining))).ToArray();
        using var writer = new StringWriter();
        writer.WriteLine(title);
        writer.WriteLine("```");
        bool showRemaining = rows.Any(x => x.Remaining.Length != 0);
        int[] widths = showRemaining
            ? [
                ConsoleHelper.MeasureTableColumn(nameHeader, rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Downlink)),
                ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Uplink)),
                ConsoleHelper.MeasureTableColumn("Remaining", rows.Select(x => x.Remaining)),
            ]
            : [
                ConsoleHelper.MeasureTableColumn(nameHeader, rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Downlink)),
                ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Uplink)),
            ];
        writer.WriteTableBorder(widths);
        writer.WriteTableRow(
            widths,
            showRemaining ? [nameHeader, "Total", "Download", "Upload", "Remaining"] : [nameHeader, "Total", "Download", "Upload"]);
        writer.WriteTableBorder(widths);
        foreach (var (Name, Total, Downlink, Uplink, Remaining) in rows)
        {
            writer.WriteTableRow(
                widths,
                showRemaining
                    ? [Name, Total, Downlink, Uplink, Remaining]
                    : [Name, Total, Downlink, Uplink]);
        }
        writer.WriteTableBorder(widths);
        writer.WriteLine("```");
        return writer.ToString();
    }

    private static string Format(ulong bytes) => bytes != 0UL
        ? ChatHelper.EscapeMarkdownV2CodeBlock(InteractionHelper.HumanReadableDataString1024(bytes))
        : string.Empty;
}
