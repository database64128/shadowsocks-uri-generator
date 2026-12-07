using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ListCommands
{
    public static async Task<string> ListUsersAsync(ITelegramBotClient botClient, Message message, BotConfig config, DataService dataService, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;

        if (!config.UsersCanSeeAllUsers)
        {
            replyMarkdownV2 = @"The admin has disabled the command\.";
            result = "permission denied";
        }
        else if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out _))
        {
            var users = dataService.UsersData;

            var maxNameLength = users.UserDict.Select(x => x.Key.Length)
                                              .DefaultIfEmpty()
                                              .Max();
            var nameFieldWidth = maxNameLength > 4 ? maxNameLength + 2 : 6;

            var replyBuilder = new StringBuilder();
            replyBuilder.AppendLine("```");
            replyBuilder.AppendTableBorder(nameFieldWidth, 18);
            replyBuilder.AppendLine($"|{"User".PadRight(nameFieldWidth)}|{"Associated Groups",18}|");
            replyBuilder.AppendTableBorder(nameFieldWidth, 18);

            foreach (var user in users.UserDict)
                replyBuilder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(user.Key).PadRight(nameFieldWidth)}|{user.Value.Memberships.Count,18}|");

            replyBuilder.AppendTableBorder(nameFieldWidth, 18);
            replyBuilder.AppendLine("```");

            replyMarkdownV2 = replyBuilder.ToString();
            result = "success";
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    public static async Task<string> ListNodesAsync(ITelegramBotClient botClient, Message message, string? argument, BotConfig config, DataService dataService, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;

        if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out var userEntry))
        {
            List<(string group, string nodeName, Node node)> filteredNodes = [];

            foreach (var groupEntry in dataService.NodesData.Groups)
            {
                if ((argument is null || argument == groupEntry.Key) && (config.UsersCanSeeAllGroups || groupEntry.Value.OwnerId == userEntry.Value.Value.Id || userEntry.Value.Value.Memberships.ContainsKey(groupEntry.Key)))
                {
                    foreach (var node in groupEntry.Value.NodeDict)
                    {
                        filteredNodes.Add((groupEntry.Key, node.Key, node.Value));
                    }
                }
            }

            var replyBuilder = new StringBuilder();

            replyBuilder.AppendLine($"*Nodes: {filteredNodes.Count}*");

            if (filteredNodes.Count > 0)
            {
                replyBuilder.AppendLine();

                foreach (var (group, nodeName, node) in filteredNodes)
                {
                    NodeFormatting.AppendNode(replyBuilder, group, nodeName, node, dataService.UsersData);
                    replyBuilder.AppendLine();
                }
            }

            replyMarkdownV2 = replyBuilder.ToString();
            result = "success";
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    public static async Task<string> ListOwnedNodesAsync(ITelegramBotClient botClient, Message message, string? argument, BotConfig config, DataService dataService, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;

        if (!config.UsersCanSeeAllUsers || !config.UsersCanSeeAllGroups)
        {
            replyMarkdownV2 = @"The admin has disabled the command\.";
            result = "permission denied";
        }
        else if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out var userEntry))
        {
            int? targetUserId = null;

            if (string.IsNullOrEmpty(argument))
            {
                targetUserId = userEntry.Value.Value.Id;
            }
            else if (dataService.UsersData.UserDict.TryGetValue(argument, out var targetUser))
            {
                targetUserId = targetUser.Id;
            }

            if (targetUserId is not null)
            {
                var replyBuilder = new StringBuilder();

                var totalCount = 0;

                foreach (var groupEntry in dataService.NodesData.Groups)
                {
                    var ownedNodeEntries = groupEntry.Value.NodeDict.Where(x => x.Value.OwnerId == targetUserId);

                    if (ownedNodeEntries.Any())
                    {
                        totalCount += ownedNodeEntries.Count();

                        replyBuilder.AppendLine($"*From group {ChatHelper.EscapeMarkdownV2Plaintext(groupEntry.Key)}: {ownedNodeEntries.Count()}*");

                        foreach (var nodeEntry in ownedNodeEntries)
                        {
                            replyBuilder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext(nodeEntry.Key));
                        }

                        replyBuilder.AppendLine();
                    }
                }

                replyBuilder.AppendLine($"*Total owned nodes: {totalCount}*");

                replyMarkdownV2 = replyBuilder.ToString();
                result = "success";
            }
            else
            {
                replyMarkdownV2 = @"The specified user doesn't exist\.";
                result = "target user not found";
            }
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    public static async Task<string> ListGroupsAsync(ITelegramBotClient botClient, Message message, BotConfig config, DataService dataService, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;

        if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out var userEntry))
        {
            List<(string group, int nodeCount, string owner)> tableEntries = [];

            foreach (var groupEntry in dataService.NodesData.Groups)
            {
                // Add group if either:
                // 1. Explicitly allowed by setting.
                // 2. User is group owner.
                // 3. User is group member.
                if (config.UsersCanSeeAllGroups || groupEntry.Value.OwnerId == userEntry.Value.Value.Id || userEntry.Value.Value.Memberships.ContainsKey(groupEntry.Key))
                {
                    if (groupEntry.Value.OwnerId == userEntry.Value.Value.Id) // no need to lookup username
                    {
                        tableEntries.Add((groupEntry.Key, groupEntry.Value.NodeDict.Count, userEntry.Value.Key));
                    }
                    else if (groupEntry.Value.OwnerId is int groupOwnerId && dataService.UsersData.TryGetUserById(groupOwnerId, out var ownerEntry))
                    {
                        tableEntries.Add((groupEntry.Key, groupEntry.Value.NodeDict.Count, ownerEntry.Key));
                    }
                    else
                    {
                        tableEntries.Add((groupEntry.Key, groupEntry.Value.NodeDict.Count, "N/A"));
                    }
                }
            }

            var replyBuilder = new StringBuilder();

            replyBuilder.AppendLine($"*Groups: {tableEntries.Count}*");

            if (tableEntries.Count > 0)
            {
                var maxGroupNameLength = tableEntries.Max(x => x.group.Length);
                var maxOwnerNameLength = tableEntries.Max(x => x.owner?.Length ?? 0);
                var groupNameFieldWidth = maxGroupNameLength > 5 ? maxGroupNameLength + 2 : 7;
                var ownerNameFieldWidth = maxOwnerNameLength > 5 ? maxOwnerNameLength + 2 : 7;

                replyBuilder.AppendLine("```");
                replyBuilder.AppendTableBorder(groupNameFieldWidth, 6, ownerNameFieldWidth);
                replyBuilder.AppendLine($"|{"Group".PadRight(groupNameFieldWidth)}|{"Nodes",6}|{"Owner".PadLeft(ownerNameFieldWidth)}|");
                replyBuilder.AppendTableBorder(groupNameFieldWidth, 6, ownerNameFieldWidth);

                foreach (var (group, nodeCount, owner) in tableEntries)
                {
                    replyBuilder.AppendLine($"|{ChatHelper.EscapeMarkdownV2CodeBlock(group).PadRight(groupNameFieldWidth)}|{nodeCount,6}|{ChatHelper.EscapeMarkdownV2CodeBlock(owner).PadLeft(ownerNameFieldWidth)}|");
                }

                replyBuilder.AppendTableBorder(groupNameFieldWidth, 6, ownerNameFieldWidth);
                replyBuilder.AppendLine("```");
            }

            replyMarkdownV2 = replyBuilder.ToString();
            result = "success";
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    public static async Task<string> ListOwnedGroupsAsync(ITelegramBotClient botClient, Message message, string? argument, BotConfig config, DataService dataService, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;

        if (!config.UsersCanSeeAllUsers || !config.UsersCanSeeAllGroups)
        {
            replyMarkdownV2 = @"The admin has disabled the command\.";
            result = "permission denied";
        }
        else if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out var userEntry))
        {
            int? targetUserId = null;

            if (string.IsNullOrEmpty(argument))
            {
                targetUserId = userEntry.Value.Value.Id;
            }
            else if (dataService.UsersData.UserDict.TryGetValue(argument, out var targetUser))
            {
                targetUserId = targetUser.Id;
            }

            if (targetUserId is not null)
            {
                var replyBuilder = new StringBuilder();

                var ownedGroupEntries = dataService.NodesData.Groups.Where(x => x.Value.OwnerId == targetUserId);

                replyBuilder.AppendLine($"*Owned Groups: {ownedGroupEntries.Count()}*");

                foreach (var groupEntry in ownedGroupEntries)
                {
                    replyBuilder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext(groupEntry.Key));
                }

                replyMarkdownV2 = replyBuilder.ToString();
                result = "success";
            }
            else
            {
                replyMarkdownV2 = @"The specified user doesn't exist\.";
                result = "target user not found";
            }
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    /// <summary>
    /// Serves the group-owner view without loading the full snapshot. Returns null when the
    /// caller is not the owner (or input is incomplete), so the caller can fall back to the
    /// legacy permission-controlled view.
    /// </summary>
    public static async Task<string?> TryListOwnedGroupMembersAsync(ITelegramBotClient botClient, Message message, string? argument, OwnedResourceDatabase ownedDatabase, CancellationToken cancellationToken = default)
    {
        if (message.From is null || string.IsNullOrEmpty(argument))
            return null;
        var group = NormalizeGroupArgument(argument);
        if (string.IsNullOrEmpty(group))
            return null;
        if (await TryFormatOwnedGroupMembersAsync(ownedDatabase, message.From.Id, group, cancellationToken) is not { } owned)
            return null;
        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            owned.Reply,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);
        return owned.Result;
    }

    public static async Task<string> ListGroupMembersAsync(ITelegramBotClient botClient, Message message, string? argument, BotConfig config, DataService dataService, OwnedResourceDatabase ownedDatabase, CancellationToken cancellationToken = default)
    {
        string replyMarkdownV2, result;
        var group = argument is null ? "" : NormalizeGroupArgument(argument);

        if (string.IsNullOrEmpty(group))
        {
            replyMarkdownV2 = @"Please specify a group\.";
            result = "missing argument";
        }
        else if (message.From is null)
        {
            replyMarkdownV2 = @"Can't determine your Telegram user ID\. Are you sending from a channel?";
            result = "missing message sender";
        }
        else if (await TryFormatOwnedGroupMembersAsync(ownedDatabase, message.From.Id, group, cancellationToken) is { } owned)
        {
            (replyMarkdownV2, result) = owned;
        }
        else if (!config.UsersCanSeeAllUsers)
        {
            replyMarkdownV2 = @"The admin has disabled the command\.";
            result = "permission denied";
        }
        else if (config.ChatAssociations.TryGetValue(message.From.Id, out var userUuid) && DataHelper.TryLocateUserFromUuid(userUuid, dataService.UsersData, out _))
        {
            var memberCount = 0;
            var memberListBuilder = new StringBuilder();

            foreach (var user in dataService.UsersData.UserDict)
            {
                if (user.Value.Memberships.ContainsKey(group))
                {
                    memberListBuilder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {user.Key}"));
                    memberCount++;
                }
            }

            var replyBuilder = new StringBuilder();
            replyBuilder.AppendLine($"*Group: {ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
            replyBuilder.AppendLine($"*Members: {memberCount}*");
            replyBuilder.Append(memberListBuilder);

            replyMarkdownV2 = replyBuilder.ToString();
            result = "success";
        }
        else
        {
            replyMarkdownV2 = @"You must link your Telegram account to your user first\.";
            result = "user not linked";
        }

        _ = await botClient.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return result;
    }

    private static string NormalizeGroupArgument(string argument)
    {
        var value = argument.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1].Replace("\"\"", "\"");
        return value;
    }

    private static async Task<(string Reply, string Result)?> TryFormatOwnedGroupMembersAsync(
        OwnedResourceDatabase database,
        long telegramUserId,
        string group,
        CancellationToken cancellationToken)
    {
        var user = await database.ResolveTelegramAsync(telegramUserId, cancellationToken);
        if (user is null)
            return null;
        try
        {
            if (await database.GetGroupAsync(user.Id, group, cancellationToken) is null)
                return null;
            var details = await database.GetGroupMembersAsync(user.Id, group, cancellationToken);
            if (details is null)
                return null;

            var builder = new StringBuilder();
            builder.AppendLine($"*Group: {ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
            builder.AppendLine($"Type: *{(details.IsPublic ? "public" : "private")}*");
            builder.AppendLine($"*Members: {details.Members.Count}*");
            foreach (var member in details.Members)
                builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {member.UserName}{(member.HasCredential ? " (credential)" : "")}"));
            return (builder.ToString(), "success");
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
