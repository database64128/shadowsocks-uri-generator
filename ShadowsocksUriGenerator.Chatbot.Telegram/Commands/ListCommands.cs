using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using System.Text;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ListCommands
{
    public static async Task<string> ListUsersAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.UsersCanSeeAllUsers)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is null)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        var users = await context.Database.ListUserNamesAsync(cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Users: {users.Length}*");
        foreach (string user in users)
            builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {user}"));

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> ListNodesAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        string? group = context.Argument is null ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        var nodes = await context.Database.ListVisibleNodesAsync(user, group, context.Config.UsersCanSeeAllGroups, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Nodes: {nodes.Length}*");

        if (nodes.Length > 0)
        {
            builder.AppendLine();
            foreach (var node in nodes)
            {
                NodeFormatting.AppendNodeDetails(builder, node.Group, node.Name, node.Details, node.OwnerName);
                builder.AppendLine();
            }
        }

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> ListOwnedNodesAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.UsersCanSeeAllUsers || !context.Config.UsersCanSeeAllGroups)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        BotUser? target = user;
        string? requestedName = string.IsNullOrEmpty(context.Argument) ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        if (!string.IsNullOrEmpty(requestedName))
        {
            target = await context.Database.GetUserAsync(requestedName, cancellationToken);
            if (target is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
        }

        var nodes = await context.OwnedDatabase.ListNodesAsync(target.Id, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Owned Nodes: {nodes.Count}*");
        foreach (var group in nodes.GroupBy(x => x.Group).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            builder.AppendLine($"*From group {ChatHelper.EscapeMarkdownV2Plaintext(group.Key)}: {group.Count()}*");
            foreach (var node in group.OrderBy(x => x.Name, StringComparer.Ordinal))
                builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext(node.Name));
            builder.AppendLine();
        }
        builder.AppendLine($"*Total owned nodes: {nodes.Count}*");

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> ListGroupsAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        var groups = await context.Database.ListVisibleGroupsAsync(user, context.Config.UsersCanSeeAllGroups, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Groups: {groups.Length}*");

        if (groups.Length > 0)
        {
            builder.AppendLine();
            foreach (var group in groups)
            {
                builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(group.Name)}*");
                builder.AppendLine($"Type: *{(group.IsPublic ? "public" : "private")}*");
                if (group.OwnerName is not null)
                    builder.AppendLine($"Owner: {ChatHelper.EscapeMarkdownV2Plaintext(group.OwnerName)}");
                builder.AppendLine();
            }
        }

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> ListOwnedGroupsAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.UsersCanSeeAllUsers || !context.Config.UsersCanSeeAllGroups)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        BotUser? target = user;
        string? requestedName = string.IsNullOrEmpty(context.Argument) ? null : ChatHelper.NormalizeGroupArgument(context.Argument);
        if (!string.IsNullOrEmpty(requestedName))
        {
            target = await context.Database.GetUserAsync(requestedName, cancellationToken);
            if (target is null)
                return await context.ReplyAsync(@"The specified user doesn't exist\.", cancellationToken, "target user not found");
        }

        var groups = await context.OwnedDatabase.ListGroupsAsync(target.Id, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Owned Groups: {groups.Count}*");
        foreach (var group in groups)
            builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext(group.Name));

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    public static async Task<string> ListGroupMembersAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(context.Argument))
            return await context.ReplyAsync(@"Please specify a group\.", cancellationToken, "missing argument");
        var group = ChatHelper.NormalizeGroupArgument(context.Argument);
        if (group.Length == 0)
            return await context.ReplyAsync(@"Please specify a group\.", cancellationToken, "missing argument");
        if (context.TelegramUserId is not long telegramUserId)
            return await context.ReplyAsync(@"Can't determine your Telegram user ID\. Are you sending from a channel?", cancellationToken, "missing message sender");
        if (await context.Database.ResolveTelegramAsync(telegramUserId, cancellationToken) is not { } user)
            return await context.ReplyAsync(@"You must link your Telegram account to your user first\.", cancellationToken, "user not linked");

        bool isPrivateChat = context.Message.Chat.Type == ChatType.Private
            && context.Message.From is not null
            && context.Message.Chat.Id == context.Message.From.Id;
        if (isPrivateChat && await TryFormatOwnedGroupMembersAsync(context, user.Id, group, cancellationToken) is { } owned)
            return owned;

        if (!context.Config.UsersCanSeeAllUsers)
            return await context.ReplyAsync(@"The admin has disabled the command\.", cancellationToken, "permission denied");

        if (!context.Config.UsersCanSeeAllGroups && !await context.Database.CanSeeGroupAsync(user, group, allGroups: false, cancellationToken))
            return await context.ReplyAsync(@"You are not authorized to access the information\.", cancellationToken, "permission denied");

        var targetGroup = await context.Database.GetGroupAsync(group, cancellationToken);
        if (targetGroup is null)
            return await context.ReplyAsync(@"The specified group doesn't exist\.", cancellationToken, "nonexistent group");

        var members = await context.Database.ListGroupMembersAsync(group, cancellationToken);
        var builder = new StringBuilder();
        builder.AppendLine($"*Group: {ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
        builder.AppendLine($"Type: *{(targetGroup.IsPublic ? "public" : "private")}*");
        builder.AppendLine($"*Members: {members.Length}*");
        foreach (var member in members)
            builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {member.UserName}"));

        return await context.ReplyAsync(builder.ToString(), cancellationToken);
    }

    private static async Task<string?> TryFormatOwnedGroupMembersAsync(
        CommandContext context,
        int userId,
        string group,
        CancellationToken cancellationToken)
    {
        try
        {
            if (await context.OwnedDatabase.GetGroupAsync(userId, group, cancellationToken) is null)
                return null;
            var details = await context.OwnedDatabase.GetGroupMembersAsync(userId, group, cancellationToken);
            if (details is null)
                return null;

            var builder = new StringBuilder();
            builder.AppendLine($"*Group: {ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
            builder.AppendLine($"Type: *{(details.IsPublic ? "public" : "private")}*");
            builder.AppendLine($"*Members: {details.Members.Count}*");
            foreach (var member in details.Members)
                builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {member.UserName}{(member.HasCredential ? " (credential)" : "")}"));
            return await context.ReplyAsync(builder.ToString(), cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
