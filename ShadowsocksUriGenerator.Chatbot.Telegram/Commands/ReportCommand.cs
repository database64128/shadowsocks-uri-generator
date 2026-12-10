using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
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

        var groupRecords = await context.Database.GetGroupReportAsync(cancellationToken);
        var userRecords = await context.Database.GetUserReportAsync(cancellationToken);
        var totalBytesUsed = groupRecords.Aggregate(0UL, (total, x) => total + x.BytesUsed);
        var totalBytesRemaining = groupRecords.All(x => x.DataLimitInBytes > 0UL)
            ? groupRecords.Aggregate(0UL, (total, x) => total + x.BytesRemaining)
            : 0UL;
        var recordsByGroup = groupRecords
            .OrderByDescending(x => x.BytesUsed)
            .Select(x => (x.Group, x.BytesUsed, x.BytesRemaining))
            .ToArray();
        var recordsByUser = userRecords
            .OrderByDescending(x => x.BytesUsed)
            .Select(x => (x.User, x.BytesUsed, x.BytesRemaining))
            .ToArray();

        var groupNameFieldWidth = Math.Max(7, recordsByGroup.Select(x => x.Group.Length).DefaultIfEmpty().Max() + 2);
        var usernameFieldWidth = Math.Max(6, recordsByUser.Select(x => x.User.Length).DefaultIfEmpty().Max() + 2);

        var replyBuilder = new StringBuilder();
        replyBuilder.AppendLine("In the last 30 days:");
        replyBuilder.AppendLine();
        if (totalBytesUsed != 0UL)
            replyBuilder.AppendLine($"Total data used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(totalBytesUsed))}*");
        if (totalBytesRemaining != 0UL)
            replyBuilder.AppendLine($"Total data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(totalBytesRemaining))}*");

        if (string.Equals(argument, "csv", StringComparison.OrdinalIgnoreCase))
        {
            var (dataUsageByGroup, dataUsageByUser) = ReportHelper.GenerateDataUsageCSV(recordsByGroup, recordsByUser);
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

        var byGroup = BuildTable("*Data usage by group*", "Group", recordsByGroup.Select(x => (x.Group, x.BytesUsed, x.BytesRemaining)), groupNameFieldWidth);
        var byUser = BuildTable("*Data usage by user*", "User", recordsByUser.Select(x => (x.User, x.BytesUsed, x.BytesRemaining)), usernameFieldWidth);

        if (replyBuilder.Length + Environment.NewLine.Length + byGroup.Length + Environment.NewLine.Length + byUser.Length <= 4096)
        {
            replyBuilder.AppendLine();
            replyBuilder.Append(byGroup);
            replyBuilder.AppendLine();
            replyBuilder.Append(byUser);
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
            byUser,
            parseMode: ParseMode.MarkdownV2,
            cancellationToken: cancellationToken);
        return "success";
    }

    private static string BuildTable(
        string title,
        string nameHeader,
        IEnumerable<(string name, ulong bytesUsed, ulong bytesRemaining)> records,
        int nameFieldWidth)
    {
        var rows = records.ToArray();
        var builder = new StringBuilder();
        using var writer = new StringWriter(builder);
        builder.AppendLine(title);
        builder.AppendLine("```");
        bool showRemaining = rows.Any(x => x.bytesRemaining != 0UL);
        if (!showRemaining)
        {
            writer.WriteTableBorder(nameFieldWidth, 11);
            builder.AppendLine($"|{nameHeader.PadRight(nameFieldWidth)}|{"Data Used",11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
            foreach (var (name, bytesUsed, _) in rows)
                builder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(name).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
        }
        else
        {
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            builder.AppendLine($"|{nameHeader.PadRight(nameFieldWidth)}|{"Data Used",11}|{"Data Remaining",16}|");
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            foreach (var (name, bytesUsed, bytesRemaining) in rows)
            {
                builder.Append($"|{ChatHelper.EscapeMarkdownV2CodeBlock(name).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");
                builder.AppendLine(bytesRemaining != 0UL
                    ? $"{InteractionHelper.HumanReadableDataString1024(bytesRemaining),16}|"
                    : $"{string.Empty,16}|");
            }
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
        }
        builder.AppendLine("```");
        return builder.ToString();
    }
}
