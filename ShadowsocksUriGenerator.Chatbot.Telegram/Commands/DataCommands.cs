using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Utils;
using System.Text;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class DataCommands
{
    public static async Task<string> GetUserDataUsageAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        BotUser? target = user;
        if (!string.IsNullOrEmpty(context.Argument) && !string.Equals(user.Name, context.Argument, StringComparison.Ordinal))
        {
            if (!context.Config.UsersCanSeeAllUsers)
                return await context.ReplyAsync(@"The admin won't let you view other user's data usage\.", cancellationToken, "permission denied");
            target = await context.Database.GetUserAsync(context.Argument, cancellationToken);
            if (target is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
        }

        var records = (await context.Database.GetUserUsageAsync(target.Name, cancellationToken))
            .OrderByDescending(x => x.BytesUsed)
            .ToArray();
        var nameFieldWidth = Math.Max(7, records.Select(x => x.Group.Length).DefaultIfEmpty().Max() + 2);

        var builder = new StringBuilder();
        using var writer = new StringWriter(builder);
        builder.AppendLine($"User: *{ChatHelper.EscapeMarkdownV2Plaintext(target.Name)}*");
        builder.AppendLine($"Data used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.BytesUsed))}*");
        if (target.BytesRemaining != 0UL)
            builder.AppendLine($"Data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.BytesRemaining))}*");
        if (target.DataLimitInBytes != 0UL)
            builder.AppendLine($"Data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.DataLimitInBytes))}*");

        builder.AppendLine("```");
        bool showRemaining = records.Any(x => x.BytesRemaining != 0UL);
        if (!showRemaining)
        {
            writer.WriteTableBorder(nameFieldWidth, 11);
            builder.AppendLine($"|{"Group".PadRight(nameFieldWidth)}|{"Data Used",11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
            foreach (var record in records)
                builder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(record.Group).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(record.BytesUsed),11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
        }
        else
        {
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            builder.AppendLine($"|{"Group".PadRight(nameFieldWidth)}|{"Data Used",11}|{"Data Remaining",16}|");
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            foreach (var record in records)
            {
                builder.Append($"|{ChatHelper.EscapeMarkdownV2CodeBlock(record.Group).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(record.BytesUsed),11}|");
                builder.AppendLine(record.BytesRemaining != 0UL
                    ? $"{InteractionHelper.HumanReadableDataString1024(record.BytesRemaining),16}|"
                    : $"{string.Empty,16}|");
            }
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
        }
        builder.AppendLine("```");

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> GetUserDataLimitAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        BotUser? target = user;
        if (!string.IsNullOrEmpty(context.Argument) && !string.Equals(user.Name, context.Argument, StringComparison.Ordinal))
        {
            if (!context.Config.UsersCanSeeAllUsers)
                return await context.ReplyAsync(@"The admin won't let you view other user's data limit\.", cancellationToken, "permission denied");
            target = await context.Database.GetUserAsync(context.Argument, cancellationToken);
            if (target is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
        }

        var customLimits = await context.Database.GetUserCustomLimitsAsync(target.Name, cancellationToken);
        var builder = new StringBuilder();
        using var writer = new StringWriter(builder);
        builder.AppendLine($"User: *{ChatHelper.EscapeMarkdownV2Plaintext(target.Name)}*");
        if (target.DataLimitInBytes != 0UL)
            builder.AppendLine($"Global data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.DataLimitInBytes))}*");
        if (target.PerGroupDataLimitInBytes != 0UL)
            builder.AppendLine($"Per-group data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.PerGroupDataLimitInBytes))}*");

        if (customLimits.Length > 0)
        {
            var nameFieldWidth = Math.Max(7, customLimits.Max(x => x.Name.Length) + 2);
            builder.AppendLine("```");
            writer.WriteTableBorder(nameFieldWidth, 19);
            builder.AppendLine($"|{"Group".PadRight(nameFieldWidth)}|{"Custom Data Limit",19}|");
            writer.WriteTableBorder(nameFieldWidth, 19);
            foreach (var limit in customLimits)
                builder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(limit.Name).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(limit.DataLimitInBytes),19}|");
            writer.WriteTableBorder(nameFieldWidth, 19);
            builder.AppendLine("```");
        }

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> GetGroupDataUsageAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.UsersCanSeeGroupDataUsage)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        if (string.IsNullOrEmpty(context.Argument))
        {
            var ownedGroups = await context.OwnedDatabase.ListGroupsAsync(user.Id, cancellationToken);
            var builder = new StringBuilder();
            builder.AppendLine($"Owned Groups: {ownedGroups.Count}");
            builder.AppendLine();
            foreach (string ownedGroup in ownedGroups)
            {
                if (await context.Database.GetGroupUsageAsync(ownedGroup, cancellationToken) is { } groupUsage)
                    AppendGroupUsage(builder, groupUsage);
            }
            return await context.ReplyAsync(builder.ToString(), cancellationToken);
        }

        string groupName = ChatHelper.NormalizeGroupArgument(context.Argument);
        var group = await context.Database.GetGroupAsync(groupName, cancellationToken);
        if (group is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        if (!await context.Database.CanSeeGroupAsync(user, groupName, context.Config.UsersCanSeeAllGroups, cancellationToken))
            return await context.ReplyAsync(@"You are not authorized to access the information\.", cancellationToken, "permission denied");

        var usage = await context.Database.GetGroupUsageAsync(groupName, cancellationToken);
        if (usage is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        var reply = new StringBuilder();
        AppendGroupUsage(reply, usage);
        return await context.ReplyAsync(reply.ToString(), cancellationToken);
    }

    public static async Task<string> GetGroupDataLimitAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.UsersCanSeeGroupDataLimit)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");
        if (string.IsNullOrEmpty(context.Argument))
            return await context.ReplyAsync(@"Please specify a group\.", cancellationToken, "missing argument");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        string groupName = ChatHelper.NormalizeGroupArgument(context.Argument);
        if (await context.Database.GetGroupAsync(groupName, cancellationToken) is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        if (!await context.Database.CanSeeGroupAsync(user, groupName, context.Config.UsersCanSeeAllGroups, cancellationToken))
            return await context.ReplyAsync(@"You are not authorized to access the information\.", cancellationToken, "permission denied");

        var limits = await context.Database.GetGroupLimitsAsync(groupName, cancellationToken);
        if (limits is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");

        var builder = new StringBuilder();
        using var writer = new StringWriter(builder);
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(limits.Group)}*");
        if (limits.DataLimitInBytes != 0UL)
            builder.AppendLine($"Global data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(limits.DataLimitInBytes))}*");
        if (limits.PerUserDataLimitInBytes != 0UL)
            builder.AppendLine($"Per-user data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(limits.PerUserDataLimitInBytes))}*");

        if (limits.CustomLimits.Count > 0)
        {
            var nameFieldWidth = Math.Max(6, limits.CustomLimits.Max(x => x.Name.Length) + 2);
            builder.AppendLine("```");
            writer.WriteTableBorder(nameFieldWidth, 19);
            builder.AppendLine($"|{"User".PadRight(nameFieldWidth)}|{"Custom Data Limit",19}|");
            writer.WriteTableBorder(nameFieldWidth, 19);
            foreach (var limit in limits.CustomLimits)
                builder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(limit.Name).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(limit.DataLimitInBytes),19}|");
            writer.WriteTableBorder(nameFieldWidth, 19);
            builder.AppendLine("```");
        }

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    private static void AppendGroupUsage(StringBuilder builder, BotGroupUsage usage)
    {
        using var writer = new StringWriter(builder);
        var records = usage.Members.OrderByDescending(x => x.BytesUsed).ToArray();
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(usage.Group)}*");
        builder.AppendLine($"Data used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.BytesUsed))}*");
        if (usage.BytesRemaining != 0UL)
            builder.AppendLine($"Data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.BytesRemaining))}*");
        if (usage.DataLimitInBytes != 0UL)
            builder.AppendLine($"Data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.DataLimitInBytes))}*");

        if (records.Length == 0)
            return;

        var nameFieldWidth = Math.Max(6, records.Max(x => x.UserName.Length) + 2);
        builder.AppendLine("```");
        bool showRemaining = records.Any(x => x.BytesRemaining != 0UL);
        if (!showRemaining)
        {
            writer.WriteTableBorder(nameFieldWidth, 11);
            builder.AppendLine($"|{"User".PadRight(nameFieldWidth)}|{"Data Used",11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
            foreach (var record in records)
                builder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(record.UserName).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(record.BytesUsed),11}|");
            writer.WriteTableBorder(nameFieldWidth, 11);
        }
        else
        {
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            builder.AppendLine($"|{"User".PadRight(nameFieldWidth)}|{"Data Used",11}|{"Data Remaining",16}|");
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
            foreach (var record in records)
            {
                builder.Append($"|{ChatHelper.EscapeMarkdownV2CodeBlock(record.UserName).PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(record.BytesUsed),11}|");
                builder.AppendLine(record.BytesRemaining != 0UL
                    ? $"{InteractionHelper.HumanReadableDataString1024(record.BytesRemaining),16}|"
                    : $"{string.Empty,16}|");
            }
            writer.WriteTableBorder(nameFieldWidth, 11, 16);
        }
        builder.AppendLine("```");
    }
}
