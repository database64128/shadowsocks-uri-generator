using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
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
        if (!TryParseUsageArguments(context.Argument, allowTimestamps: false, defaultToLast30Days: true, out string? requestedName, out var range, out string? argumentError))
            return await context.ReplyAsync(ChatHelper.EscapeMarkdownV2Plaintext(argumentError!), cancellationToken, "invalid arguments");

        BotUser target = user;
        if (!string.IsNullOrEmpty(requestedName) && !string.Equals(user.Name, requestedName, StringComparison.Ordinal))
        {
            if (!context.Config.UsersCanSeeAllUsers)
                return await context.ReplyAsync(@"The admin won't let you view other user's data usage\.", cancellationToken, "permission denied");
            var found = await context.Database.GetUserAsync(requestedName, cancellationToken);
            if (found is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
            target = found;
        }

        var trafficDb = new TrafficDatabase(context.DatabaseOptions);
        var ssm = await trafficDb.GetSsmUserAsync(target.Id, range, cancellationToken);
        var groups = await trafficDb.GetUserUsageAsync(target.Id, range, cancellationToken);
        var visibleGroups = target.Id != user.Id && !context.Config.UsersCanSeeAllGroups
            ? (await context.Database.ListVisibleGroupsAsync(user, allGroups: false, cancellationToken))
                .Select(x => x.Name)
                .ToHashSet(StringComparer.Ordinal)
            : null;
        var ssmByGroup = ssm.ToDictionary(x => x.Group, x => x.Counters, StringComparer.Ordinal);
        var totalCounters = ssm.Aggregate(TrafficCounters.Zero, (sum, row) => sum.Add(row.Counters));
        long outlineBytes = groups.Aggregate(0L, (sum, row) => sum + row.OutlineBytes);
        long lifetimeBytes = groups.Aggregate(0L, (sum, row) => sum + row.LifetimeBytesUsed);

        var builder = new StringBuilder();
        builder.AppendLine($"User: *{ChatHelper.EscapeMarkdownV2Plaintext(target.Name)}*");
        builder.AppendLine($"Range: *{ChatHelper.EscapeMarkdownV2Plaintext(range.Describe())}*");
        AppendCounters(builder, "Total", totalCounters, outlineBytes);
        builder.AppendLine($"Lifetime used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(lifetimeBytes))}*");
        if (target.DataLimitInBytes != 0L)
        {
            long remaining = target.DataLimitInBytes > lifetimeBytes ? target.DataLimitInBytes - lifetimeBytes : 0L;
            builder.AppendLine($"Data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.DataLimitInBytes))}*");
            builder.AppendLine($"Data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(remaining))}*");
        }

        var records = groups
            .Where(x => visibleGroups is null || visibleGroups.Contains(x.Group))
            .OrderByDescending(x => x.CombinedBytes)
            .Select(x =>
            {
                var counters = ssmByGroup.GetValueOrDefault(x.Group);
                return (x.Group, counters, Total: x.CombinedBytes);
            })
            .ToArray();
        if (records.Length == 0)
            return await context.ReplyAsync(builder.ToString(), cancellationToken);

        var rows = records.Select(record =>
        {
            var (group, counters, total) = record;
            return (
                Name: ChatHelper.EscapeMarkdownV2CodeBlock(group),
                Total: FormatBytes(total),
                Download: FormatBytes(counters.DownlinkBytes),
                Upload: FormatBytes(counters.UplinkBytes));
        }).ToArray();
        int[] widths = [
            ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Name)),
            ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
            ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
            ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
        ];
        builder.AppendLine("```");
        using var writer = new StringWriter(builder);
        writer.WriteTableBorder(widths);
        writer.WriteTableRow(widths, ["Group", "Total", "Download", "Upload"]);
        writer.WriteTableBorder(widths);
        foreach (var (Name, Total, Download, Upload) in rows)
            writer.WriteTableRow(widths, [Name, Total, Download, Upload]);
        writer.WriteTableBorder(widths);
        builder.AppendLine("```");
        if (outlineBytes != 0L)
            builder.AppendLine(@"Outline usage is included only in total bytes because Outline reports a single cumulative counter\.");
        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> GetUserDataLimitAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        BotUser? target = user;
        string? requestedName = string.IsNullOrEmpty(context.Argument) ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        if (!string.IsNullOrEmpty(requestedName) && !string.Equals(user.Name, requestedName, StringComparison.Ordinal))
        {
            if (!context.Config.UsersCanSeeAllUsers)
                return await context.ReplyAsync(@"The admin won't let you view other user's data limit\.", cancellationToken, "permission denied");
            target = await context.Database.GetUserAsync(requestedName, cancellationToken);
            if (target is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
        }

        var customLimits = await context.Database.GetUserCustomLimitsAsync(target.Name, cancellationToken);
        if (target.Id != user.Id && !context.Config.UsersCanSeeAllGroups)
        {
            var visibleGroups = (await context.Database.ListVisibleGroupsAsync(user, allGroups: false, cancellationToken))
                .Select(x => x.Name)
                .ToHashSet(StringComparer.Ordinal);
            customLimits = [.. customLimits.Where(x => visibleGroups.Contains(x.Name))];
        }
        var builder = new StringBuilder();
        builder.AppendLine($"User: *{ChatHelper.EscapeMarkdownV2Plaintext(target.Name)}*");
        if (target.DataLimitInBytes != 0L)
            builder.AppendLine($"Global data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.DataLimitInBytes))}*");
        if (target.PerGroupDataLimitInBytes != 0L)
            builder.AppendLine($"Per\\-group data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(target.PerGroupDataLimitInBytes))}*");

        if (customLimits.Length > 0)
        {
            var rows = customLimits.Select(limit => (
                Name: ChatHelper.EscapeMarkdownV2CodeBlock(limit.Name),
                Limit: InteractionHelper.HumanReadableDataString1024(limit.DataLimitInBytes))).ToArray();
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Custom Data Limit", rows.Select(x => x.Limit)),
            ];
            builder.AppendLine("```");
            using var writer = new StringWriter(builder);
            writer.WriteTableBorder(widths);
            writer.WriteTableRow(widths, ["Group", "Custom Data Limit"]);
            writer.WriteTableBorder(widths);
            foreach (var (Name, Limit) in rows)
                writer.WriteTableRow(widths, [Name, Limit]);
            writer.WriteTableBorder(widths);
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
        if (!TryParseUsageArguments(context.Argument, allowTimestamps: true, defaultToLast30Days: true, out string? requestedGroup, out var range, out string? argumentError))
            return await context.ReplyAsync(ChatHelper.EscapeMarkdownV2Plaintext(argumentError!), cancellationToken, "invalid arguments");

        var trafficDb = new TrafficDatabase(context.DatabaseOptions);
        if (string.IsNullOrEmpty(requestedGroup))
        {
            var groupUsages = await trafficDb.ListGroupUsageAsync(range, cancellationToken);
            var ownedGroups = (await context.OwnedDatabase.ListGroupsAsync(user.Id, cancellationToken)).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            var summary = new StringBuilder();
            summary.AppendLine($"Owned Groups: {ownedGroups.Count}");
            summary.AppendLine($"Range: *{ChatHelper.EscapeMarkdownV2Plaintext(range.Describe())}*");
            foreach (var groupUsage in groupUsages.Where(x => ownedGroups.Contains(x.Group)))
            {
                summary.AppendLine();
                summary.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(groupUsage.Group)}*");
                AppendCounters(summary, "Total", groupUsage.Traffic, groupUsage.OutlineBytes);
                summary.AppendLine($"Lifetime used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(groupUsage.LifetimeBytesUsed))}*");
            }
            return await context.ReplyAsync(summary.ToString(), cancellationToken);
        }

        string groupName = requestedGroup;
        BotGroup? groupInfo;
        if (!context.Config.UsersCanSeeAllGroups)
        {
            if (!await context.Database.CanSeeGroupAsync(user, groupName, allGroups: false, cancellationToken))
                return await context.ReplyAsync(@"You are not authorized to access the information\.", cancellationToken, "permission denied");
            groupInfo = await context.Database.GetGroupAsync(groupName, cancellationToken);
        }
        else
        {
            groupInfo = await context.Database.GetGroupAsync(groupName, cancellationToken);
            if (groupInfo is null)
                return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        }

        var ssmGroup = await trafficDb.GetSsmGroupAsync(groupName, range, cancellationToken);
        if (ssmGroup is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        var usage = (await trafficDb.ListGroupUsageAsync(range, cancellationToken))
            .FirstOrDefault(x => string.Equals(x.Group, groupName, StringComparison.Ordinal));

        var builder = new StringBuilder();
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(groupName)}*");
        builder.AppendLine($"Range: *{ChatHelper.EscapeMarkdownV2Plaintext(range.Describe())}*");
        AppendCounters(builder, "Total", ssmGroup.Totals, usage?.OutlineBytes ?? 0L);
        if (usage is not null)
            builder.AppendLine($"Lifetime used: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.LifetimeBytesUsed))}*");
        if (usage is not null && usage.DataLimitInBytes != 0L)
        {
            builder.AppendLine($"Data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.DataLimitInBytes))}*");
            builder.AppendLine($"Data remaining: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(usage.BytesRemaining))}*");
        }

        bool canSeeAllMembers = context.Config.UsersCanSeeAllUsers
            || string.Equals(groupInfo?.OwnerName, user.Name, StringComparison.Ordinal);
        var visibleUsers = canSeeAllMembers
            ? ssmGroup.Users
            : [.. ssmGroup.Users.Where(record => record.UserId == user.Id)];
        if (visibleUsers.Count == 0)
            return await context.ReplyAsync(builder.ToString(), cancellationToken);

        var rows = visibleUsers.Select(record => (
            Name: ChatHelper.EscapeMarkdownV2CodeBlock(ReportHelper.FormatUserName(record.UserName, record.UserId)),
            Total: FormatBytes(record.Counters.TotalBytes),
            Download: FormatBytes(record.Counters.DownlinkBytes),
            Upload: FormatBytes(record.Counters.UplinkBytes))).ToArray();
        int[] widths = [
            ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.Name)),
            ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
            ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
            ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
        ];
        builder.AppendLine("```");
        using var writer = new StringWriter(builder);
        writer.WriteTableBorder(widths);
        writer.WriteTableRow(widths, ["User", "Total", "Download", "Upload"]);
        writer.WriteTableBorder(widths);
        foreach (var (Name, Total, Download, Upload) in rows)
            writer.WriteTableRow(widths, [Name, Total, Download, Upload]);
        writer.WriteTableBorder(widths);
        builder.AppendLine("```");
        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> DeleteGroupDataUsageAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");
        if (!TryParseUsageArguments(context.Argument, allowTimestamps: true, defaultToLast30Days: false, out string? requestedGroup, out var range, out string? argumentError))
            return await context.ReplyAsync(ChatHelper.EscapeMarkdownV2Plaintext(argumentError!), cancellationToken, "invalid arguments");
        if (string.IsNullOrEmpty(requestedGroup))
            return await context.ReplyAsync(ChatHelper.EscapeMarkdownV2Plaintext(context.Usage("<group> from=yyyy-MM-dd to=yyyy-MM-dd; timestamps may append THH:mm:ss")), cancellationToken, "missing argument");
        if (range.From is null || range.ToExclusive is null)
            return await context.ReplyAsync(@"Both from and to are required for deletion\.", cancellationToken, "missing time range");

        string groupName = requestedGroup;
        var (deleteResult, removed) = await context.OwnedDatabase.DeleteGroupTrafficAsync(user.Id, groupName, range, cancellationToken);
        return deleteResult switch
        {
            OwnedResourceResult.NotFound => await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group"),
            OwnedResourceResult.Forbidden => await context.ReplyAsync(@"You are not authorized to delete this group's traffic data\.", cancellationToken, "permission denied"),
            OwnedResourceResult.UserNotFound => await context.ReplyAsync(@"Your linked user no longer exists\.", cancellationToken, "user not found"),
            OwnedResourceResult.Success => await context.ReplyAsync(
                $"Deleted {removed} traffic sample\\(s\\) for *{ChatHelper.EscapeMarkdownV2Plaintext(groupName)}* in {ChatHelper.EscapeMarkdownV2Plaintext(range.Describe())}\\.",
                cancellationToken),
            _ => throw new InvalidOperationException($"Unexpected ownership result: {deleteResult}."),
        };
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
        if (!context.Config.UsersCanSeeAllGroups)
        {
            if (!await context.Database.CanSeeGroupAsync(user, groupName, allGroups: false, cancellationToken))
                return await context.ReplyAsync(@"You are not authorized to access the information\.", cancellationToken, "permission denied");
        }
        else if (await context.Database.GetGroupAsync(groupName, cancellationToken) is null)
        {
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");
        }

        var limits = await context.Database.GetGroupLimitsAsync(groupName, cancellationToken);
        if (limits is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");

        var builder = new StringBuilder();
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(limits.Group)}*");
        if (limits.DataLimitInBytes != 0L)
            builder.AppendLine($"Global data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(limits.DataLimitInBytes))}*");
        if (limits.PerUserDataLimitInBytes != 0L)
            builder.AppendLine($"Per\\-user data limit: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(limits.PerUserDataLimitInBytes))}*");

        if (limits.CustomLimits.Count > 0)
        {
            var rows = limits.CustomLimits.Select(limit => (
                Name: ChatHelper.EscapeMarkdownV2CodeBlock(limit.Name),
                Limit: InteractionHelper.HumanReadableDataString1024(limit.DataLimitInBytes))).ToArray();
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Custom Data Limit", rows.Select(x => x.Limit)),
            ];
            builder.AppendLine("```");
            using var writer = new StringWriter(builder);
            writer.WriteTableBorder(widths);
            writer.WriteTableRow(widths, ["User", "Custom Data Limit"]);
            writer.WriteTableBorder(widths);
            foreach (var (Name, Limit) in rows)
                writer.WriteTableRow(widths, [Name, Limit]);
            writer.WriteTableBorder(widths);
            builder.AppendLine("```");
        }

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    private static bool TryParseUsageArguments(
        string? argument,
        bool allowTimestamps,
        bool defaultToLast30Days,
        out string? name,
        out TrafficRange range,
        out string? error)
    {
        name = null;
        range = defaultToLast30Days ? TrafficRange.Last30Days(DateTimeOffset.UtcNow) : TrafficRange.All;
        error = null;
        string? from = null;
        string? to = null;
        if (!CommandArguments.TryTokenize(argument, out var tokens, out var tokenError))
        {
            error = tokenError;
            return false;
        }
        foreach (string token in tokens)
        {
            if (token.StartsWith("from=", StringComparison.Ordinal))
            {
                from = token["from=".Length..];
                if (string.IsNullOrWhiteSpace(from))
                {
                    error = allowTimestamps
                        ? "Invalid range. Use from=yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant to is exclusive."
                        : "Invalid date range. Use from=yyyy-MM-dd and to=yyyy-MM-dd; dates are UTC.";
                    return false;
                }
            }
            else if (token.StartsWith("to=", StringComparison.Ordinal))
            {
                to = token["to=".Length..];
                if (string.IsNullOrWhiteSpace(to))
                {
                    error = allowTimestamps
                        ? "Invalid range. Use from=yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant to is exclusive."
                        : "Invalid date range. Use from=yyyy-MM-dd and to=yyyy-MM-dd; dates are UTC.";
                    return false;
                }
            }
            else if (name is null)
                name = token;
            else
            {
                error = allowTimestamps
                    ? "Specify at most one user or group, plus optional from=yyyy-MM-dd and to=yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss."
                    : "Specify at most one user or group, plus optional from=yyyy-MM-dd and to=yyyy-MM-dd.";
                return false;
            }
        }

        if (from is null && to is null)
            return true;
        bool parsed = allowTimestamps
            ? TrafficRange.TryParseRange(from, to, out range)
            : TrafficRange.TryParseDateRange(from, to, out range);
        if (!parsed)
        {
            error = allowTimestamps
                ? "Invalid range. Use from=yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant to is exclusive."
                : "Invalid date range. Use from=yyyy-MM-dd and to=yyyy-MM-dd; dates are UTC.";
            return false;
        }
        return true;
    }

    private static void AppendCounters(StringBuilder builder, string label, TrafficCounters counters, long outlineBytes)
    {
        builder.AppendLine($"{label}: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(counters.TotalBytes))}*");
        builder.AppendLine($"Download: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(counters.DownlinkBytes))}*");
        builder.AppendLine($"Upload: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(counters.UplinkBytes))}*");
        builder.AppendLine($"Downlink packets: *{counters.DownlinkPackets}*");
        builder.AppendLine($"Uplink packets: *{counters.UplinkPackets}*");
        builder.AppendLine($"TCP sessions: *{counters.TcpSessions}*");
        builder.AppendLine($"UDP sessions: *{counters.UdpSessions}*");
        if (outlineBytes != 0L)
            builder.AppendLine($"Outline current total: *{ChatHelper.EscapeMarkdownV2Plaintext(InteractionHelper.HumanReadableDataString1024(outlineBytes))}*");
    }

    private static string FormatBytes(long bytes) =>
        ChatHelper.EscapeMarkdownV2CodeBlock(InteractionHelper.HumanReadableDataString1024(bytes));
}
