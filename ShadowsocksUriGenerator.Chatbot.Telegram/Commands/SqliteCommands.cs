using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.Globalization;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class SqliteCommands
{
    private static readonly string[] CreateNodeOptions =
        ["host", "port", "plugin", "plugin_version", "plugin_options", "plugin_arguments", "deactivated", "tags", "ipsks"];
    private static readonly string[] UpdateNodeOptions = CreateNodeOptions;
    private static readonly string[] SetSsmv1Options = ["method"];

    public static async Task<string> HandleAsync(ITelegramBotClient client, Message message, string command, string? argument, TelegramStore store, CancellationToken cancellationToken)
    {
        string reply;
        string result;

        if (message.Chat.Type != ChatType.Private || message.From is null || message.Chat.Id != message.From.Id)
        {
            reply = Plain("This command must be used in a private chat.");
            result = "not a private chat";
        }
        else if (command == "unlink")
        {
            reply = (await store.UnlinkAsync(message.From.Id, cancellationToken)) switch
            {
                TelegramAssociationResult.Success => Plain("Your account is unlinked."),
                TelegramAssociationResult.Disabled => Plain("The admin has disabled Telegram association."),
                TelegramAssociationResult.NotLinked => Plain("Your account is not linked."),
                _ => throw new InvalidOperationException("Unexpected association result."),
            };
            result = "handled";
        }
        else
        {
            (reply, result) = await ExecuteAsync(command, argument, message.From.Id, store, cancellationToken);
        }

        _ = await client.SendPossiblyLongTextMessageAsync(
            message.Chat.Id,
            reply,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);
        return result;
    }

    private static Task<(string Reply, string Result)> ExecuteAsync(string command, string? argument, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (!TryTokenize(argument, out var tokens, out var tokenError))
            return Task.FromResult((Plain(tokenError!), "invalid arguments"));

        return command switch
        {
            "create_group" => CreateGroupAsync(tokens, telegramUserId, store, cancellationToken),
            "rename_group" => RenameGroupAsync(tokens, telegramUserId, store, cancellationToken),
            "delete_group" => DeleteGroupAsync(tokens, telegramUserId, store, cancellationToken),
            "create_node" => CreateNodeAsync(tokens, telegramUserId, store, cancellationToken),
            "update_node" => UpdateNodeAsync(tokens, telegramUserId, store, cancellationToken),
            "rename_node" => RenameNodeAsync(tokens, telegramUserId, store, cancellationToken),
            "delete_node" => DeleteNodeAsync(tokens, telegramUserId, store, cancellationToken),
            "get_ssmv1" => GetSsmv1Async(tokens, telegramUserId, store, cancellationToken),
            "set_ssmv1" => SetSsmv1Async(tokens, telegramUserId, store, cancellationToken),
            "remove_ssmv1" => RemoveSsmv1Async(tokens, telegramUserId, store, cancellationToken),
            "group_members" => GetGroupMembersAsync(tokens, telegramUserId, store, cancellationToken),
            "group_credentials" => GetGroupCredentialsAsync(tokens, telegramUserId, store, cancellationToken),
            "set_group_credential" => SetGroupCredentialAsync(tokens, telegramUserId, store, cancellationToken),
            "remove_group_credential" => RemoveGroupCredentialAsync(tokens, telegramUserId, store, cancellationToken),
            "add_group_members" => AddGroupMembersAsync(tokens, telegramUserId, store, cancellationToken),
            "remove_group_members" => RemoveGroupMembersAsync(tokens, telegramUserId, store, cancellationToken),
            "set_group_type" => SetGroupTypeAsync(tokens, telegramUserId, store, cancellationToken),
            "pull_groups" => SyncGroupsAsync(tokens, telegramUserId, store, pull: true, cancellationToken),
            "deploy_groups" => SyncGroupsAsync(tokens, telegramUserId, store, pull: false, cancellationToken),
            _ => Task.FromResult((Plain("Unknown management command."), "unknown command")),
        };
    }

    private static async Task<(string Reply, string Result)> CreateGroupAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("create_group", "<group>");
        var group = tokens[0];
        if (!ResourceNames.IsValidName(group))
            return (Plain("Invalid group name."), "invalid input");

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.CreateGroup(userId, group), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group created*\n\nGroup: {Bold(group)}", "success"),
            OwnedResourceResult.InvalidInput => (Plain("Invalid group name."), "invalid input"),
            OwnedResourceResult.UserNotFound => (Plain("Your linked user no longer exists."), "user not found"),
            OwnedResourceResult.Conflict => (Plain("A group with that name already exists."), "conflict"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "A group with that name already exists."),
        };
    }

    private static async Task<(string Reply, string Result)> RenameGroupAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("rename_group", "<group> <new_name>");
        var (group, newName) = (tokens[0], tokens[1]);
        if (!ResourceNames.IsValidName(newName))
            return (Plain("Invalid new group name."), "invalid input");

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.RenameGroup(userId, group, newName), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group renamed*\n\nOld name: {Bold(group)}\nNew name: {Bold(newName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid new group name.", "Group not found.",
                "The new name is already in use, or the group contains nodes owned by other users."),
        };
    }

    private static async Task<(string Reply, string Result)> DeleteGroupAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("delete_group", "<group>");
        var group = tokens[0];

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.DeleteGroup(userId, group), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group deleted*\n\nGroup: {Bold(group)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.",
                "The group contains nodes owned by other users."),
        };
    }

    private static async Task<(string Reply, string Result)> CreateNodeAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 3)
            return Usage("create_node", "<group> <node> host=<host> port=<port> [plugin=...] [plugin_version=...] [plugin_options=...] [plugin_arguments=...] [deactivated=true|false] [tags=a,b] [ipsks=x,y]");
        if (!TryParseOptions(tokens, 2, CreateNodeOptions, out var options, out var optionError))
            return (Plain(optionError!), "invalid arguments");
        if (!TryBuildNodeDetails(options, out var details, out var detailError))
            return (Plain(detailError!), "invalid arguments");

        var (group, nodeName) = (tokens[0], tokens[1]);
        OwnedNodeDetails? created = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.CreateNode(userId, group, nodeName, details);
            if (outcome == OwnedResourceResult.Success)
                manager.GetNode(userId, group, nodeName, out created);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatNode("Node created", group, nodeName, created!), "success"),
            _ => ResourceFailure(outcome, "Invalid node details. Check the host, port, and field lengths.", "Group not found.",
                "A node with that name already exists in the group."),
        };
    }

    private static async Task<(string Reply, string Result)> UpdateNodeAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 3)
            return Usage("update_node", "<group> <node> [host=...] [port=...] [plugin=...] [plugin_version=...] [plugin_options=...] [plugin_arguments=...] [deactivated=true|false] [tags=a,b] [ipsks=x,y]\nEmpty text values clear a field.");
        if (!TryParseOptions(tokens, 2, UpdateNodeOptions, out var options, out var optionError))
            return (Plain(optionError!), "invalid arguments");
        if (options.Count == 0)
            return (Plain("Specify at least one field to update."), "invalid arguments");
        if (!TryBuildNodePatch(options, out var patch, out var patchError))
            return (Plain(patchError!), "invalid arguments");

        var (group, nodeName) = (tokens[0], tokens[1]);
        OwnedNodeDetails? updated = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.UpdateNode(userId, group, nodeName, patch);
            if (outcome == OwnedResourceResult.Success)
                manager.GetNode(userId, group, nodeName, out updated);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatNode("Node updated", group, nodeName, updated!), "success"),
            _ => ResourceFailure(outcome, "Invalid node details. Check the host, port, and field lengths.", "Node not found.", "The update conflicts with existing data."),
        };
    }

    private static async Task<(string Reply, string Result)> RenameNodeAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 3)
            return Usage("rename_node", "<group> <node> <new_name>");
        var (group, nodeName, newName) = (tokens[0], tokens[1], tokens[2]);
        if (!ResourceNames.IsValidName(newName))
            return (Plain("Invalid new node name."), "invalid input");

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.RenameNode(userId, group, nodeName, newName), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Node renamed*\n\nGroup: {Bold(group)}\nOld name: {Bold(nodeName)}\nNew name: {Bold(newName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid new node name.", "Node not found.",
                "A node with the new name already exists in the group."),
        };
    }

    private static async Task<(string Reply, string Result)> DeleteNodeAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("delete_node", "<group> <node>");
        var (group, nodeName) = (tokens[0], tokens[1]);

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.DeleteNode(userId, group, nodeName), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Node deleted*\n\nGroup: {Bold(group)}\nNode: {Bold(nodeName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid node name.", "Node not found.", "The node cannot be deleted."),
        };
    }

    private static async Task<(string Reply, string Result)> GetSsmv1Async(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("get_ssmv1", "<group>");
        var group = tokens[0];

        Ssmv1ServerDetails? details = null;
        var authorization = await store.ReadOwnedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.GetSsmv1Server(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The group cannot be read.");

        if (details is null)
            return ($"Group {Bold(group)} " + Plain("has no SSMv1 server."), "not found");
        var builder = new StringBuilder();
        builder.AppendLine("*SSMv1 server*");
        builder.AppendLine();
        NodeFormatting.AppendSsmv1Server(builder, group, details);
        return (builder.ToString(), "success");
    }

    private static async Task<(string Reply, string Result)> SetSsmv1Async(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("set_ssmv1", "<group> [base_uri] [method=...]");
        var group = tokens[0];
        string? baseUri = null;
        int optionsStart = 1;
        if (!tokens[1].StartsWith("method=", StringComparison.Ordinal))
        {
            baseUri = tokens[1];
            optionsStart = 2;
        }
        if (!TryParseOptions(tokens, optionsStart, SetSsmv1Options, out var options, out var optionError))
            return (Plain(optionError!), "invalid arguments");
        options.TryGetValue("method", out var method);
        if (baseUri is null && method is null)
            return Usage("set_ssmv1", "<group> [base_uri] [method=...]");

        Ssmv1ServerDetails? details = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.SetSsmv1Server(userId, group, baseUri, method);
            if (outcome == OwnedResourceResult.Success)
                manager.GetSsmv1Server(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid SSMv1 base URI or method.", "Group not found.", "The SSMv1 server cannot be set.");

        var builder = new StringBuilder();
        builder.AppendLine("*SSMv1 server saved*");
        builder.AppendLine();
        NodeFormatting.AppendSsmv1Server(builder, group, details!);
        return (builder.ToString(), "success");
    }

    private static async Task<(string Reply, string Result)> RemoveSsmv1Async(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("remove_ssmv1", "<group>");
        var group = tokens[0];

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.RemoveSsmv1Server(userId, group), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*SSMv1 server removed*\n\nGroup: {Bold(group)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The SSMv1 server cannot be removed."),
        };
    }

    private static async Task<(string Reply, string Result)> GetGroupMembersAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_members", "<group>");
        var group = tokens[0];

        OwnedGroupMembers? details = null;
        var authorization = await store.ReadOwnedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.GetGroupMembers(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The group cannot be read.");
        return (FormatGroupMembers("Group members", group, details!), "success");
    }

    private static async Task<(string Reply, string Result)> GetGroupCredentialsAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_credentials", "<group>");
        var group = tokens[0];

        OwnedGroupMembers? details = null;
        var authorization = await store.ReadOwnedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.GetGroupMembers(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The group cannot be read.");
        return (FormatGroupCredentials(group, details!), "success");
    }

    private static async Task<(string Reply, string Result)> SetGroupCredentialAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 4)
            return Usage("set_group_credential", "<group> <user> <method> <password>");
        var (group, userName, method, password) = (tokens[0], tokens[1], tokens[2], tokens[3]);

        OwnedGroupMembers? details = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, deliverySecret) =>
        {
            var outcome = manager.SetGroupMemberCredential(deliverySecret, group, userName, method, password);
            if (outcome == OwnedResourceResult.Success)
                manager.GetGroupMembers(deliverySecret, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid method or password.", "Group or user not found.", "The credential cannot be set.");

        var saved = details!.Members.Single(member => member.UserName == userName);
        return ($"*Credential saved*\n\nGroup: {Bold(group)}\nUser: {Bold(userName)}\nMethod: {Bold(saved.Method ?? string.Empty)}\nPassword: {Bold(saved.Password ?? string.Empty)}", "success");
    }

    private static async Task<(string Reply, string Result)> RemoveGroupCredentialAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("remove_group_credential", "<group> <user>");
        var (group, userName) = (tokens[0], tokens[1]);

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, deliverySecret) => manager.RemoveGroupMemberCredential(deliverySecret, group, userName), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Credential removed*\n\nGroup: {Bold(group)}\nUser: {Bold(userName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group or user name.", "Group or user not found.", "The credential cannot be removed."),
        };
    }

    private static async Task<(string Reply, string Result)> AddGroupMembersAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("add_group_members", "<group> <user> [user...]");
        var group = tokens[0];
        var userNames = tokens.Skip(1).ToArray();

        OwnedGroupMembers? details = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.AddGroupMembers(userId, group, userNames);
            if (outcome == OwnedResourceResult.Success)
                manager.GetGroupMembers(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatGroupMembers("Group members updated", group, details!), "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group or user not found.",
                "Public groups already include every user; switch the group to private to manage members."),
        };
    }

    private static async Task<(string Reply, string Result)> RemoveGroupMembersAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("remove_group_members", "<group> <user> [user...]");
        var group = tokens[0];
        var userNames = tokens.Skip(1).ToArray();

        OwnedGroupMembers? details = null;
        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) =>
        {
            var outcome = manager.RemoveGroupMembers(userId, group, userNames);
            if (outcome == OwnedResourceResult.Success)
                manager.GetGroupMembers(userId, group, out details);
            return outcome;
        }, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatGroupMembers("Group members updated", group, details!), "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group or user not found.",
                "Public groups include every user and cannot have members removed; switch the group to private first."),
        };
    }

    private static async Task<(string Reply, string Result)> SetGroupTypeAsync(List<string> tokens, long telegramUserId, TelegramStore store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2 || tokens[1] is not ("public" or "private"))
            return Usage("set_group_type", "<group> public|private");
        var (group, type) = (tokens[0], tokens[1]);
        bool isPublic = type == "public";

        var authorization = await store.ApplyOwnedDetailedAsync(telegramUserId, (manager, userId) => manager.SetGroupVisibility(userId, group, isPublic), cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = RequireOutcome(authorization.Value);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group type updated*\n\nGroup: {Bold(group)}\nType: {Bold(type)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The group type cannot be changed."),
        };
    }

    private static async Task<(string Reply, string Result)> SyncGroupsAsync(List<string> tokens, long telegramUserId, TelegramStore store, bool pull, CancellationToken cancellationToken)
    {
        var authorization = await store.SyncOwnedGroupsAsync(telegramUserId, tokens, pull, cancellationToken);
        if (authorization.Status != ManagementTokenStatus.Success)
            return AuthorizationFailure(authorization.Status);
        var outcome = authorization.Value ?? throw new InvalidOperationException("Missing group sync outcome.");
        if (outcome.Resolution != OwnedResourceResult.Success)
            return ResourceFailure(outcome.Resolution, "Invalid group list.", "Group not found.", "The groups cannot be synchronized.");
        var report = outcome.Report ?? throw new InvalidOperationException("Missing group sync report.");
        if (report.Groups.Count == 0)
            return (Plain("You do not own any groups."), "no groups");

        var builder = new StringBuilder();
        builder.AppendLine(report.FailedGroups.Count == 0
            ? $"*{(pull ? "Pull" : "Deploy")} completed*"
            : $"*{(pull ? "Pull" : "Deploy")} completed with errors*");
        builder.AppendLine();
        builder.AppendLine("Groups:");
        foreach (var group in report.Groups)
            builder.AppendLine(Plain($"- {group}"));
        if (report.FailedGroups.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("Failed groups:");
            foreach (var group in report.FailedGroups)
                builder.AppendLine(Plain($"- {group}"));
        }
        return (builder.ToString(), report.FailedGroups.Count == 0 ? "success" : "partial failure");
    }

    private static string FormatGroupMembers(string title, string group, OwnedGroupMembers details)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"*{title}*");
        builder.AppendLine();
        builder.AppendLine($"Group: {Bold(group)}");
        builder.AppendLine($"Type: {Bold(details.IsPublic ? "public" : "private")}");
        builder.AppendLine($"Members: {Bold(details.Members.Count.ToString(CultureInfo.InvariantCulture))}");
        if (details.Members.Count > 0)
        {
            builder.AppendLine();
            foreach (var member in details.Members)
                builder.AppendLine(Plain($"- {member.UserName}{(member.HasCredential ? " (credential)" : "")}"));
        }
        return builder.ToString();
    }

    private static string FormatGroupCredentials(string group, OwnedGroupMembers details)
    {
        var credentials = details.Members.Where(member => member.HasCredential).ToArray();
        var builder = new StringBuilder();
        builder.AppendLine("*Group credentials*");
        builder.AppendLine();
        builder.AppendLine($"Group: {Bold(group)}");
        builder.AppendLine($"Type: {Bold(details.IsPublic ? "public" : "private")}");
        builder.AppendLine($"Credentials: {Bold(credentials.Length.ToString(CultureInfo.InvariantCulture))}");
        if (credentials.Length == 0)
        {
            builder.AppendLine();
            builder.AppendLine(Plain("No member credentials are configured."));
            return builder.ToString();
        }

        builder.AppendLine();
        foreach (var member in credentials)
            builder.AppendLine(Plain($"- {member.UserName}: {member.Method} {member.Password}"));
        return builder.ToString();
    }

    private static (string Reply, string Result) AuthorizationFailure(ManagementTokenStatus status) => status switch
    {
        ManagementTokenStatus.NotLinked => (Plain("Link your Telegram account first with /link."), "not linked"),
        ManagementTokenStatus.UserNotFound or ManagementTokenStatus.AmbiguousUser =>
            (Plain("Your linked user no longer exists or is ambiguous; contact the administrator."), "user not found"),
        _ => throw new InvalidOperationException("Unexpected authorization result."),
    };

    private static (string Reply, string Result) ResourceFailure(OwnedResourceResult result, string invalid, string notFound, string conflict) => result switch
    {
        OwnedResourceResult.InvalidInput => (Plain(invalid), "invalid input"),
        OwnedResourceResult.UserNotFound => (Plain("Your linked user no longer exists."), "user not found"),
        OwnedResourceResult.NotFound => (Plain(notFound), "not found"),
        OwnedResourceResult.Forbidden => (Plain("You do not own this resource."), "forbidden"),
        OwnedResourceResult.Conflict => (Plain(conflict), "conflict"),
        _ => throw new InvalidOperationException("Unexpected ownership result."),
    };

    private static OwnedResourceResult RequireOutcome(OwnedResourceResult? value) =>
        value ?? throw new InvalidOperationException("Missing ownership result.");

    private static (string Reply, string Result) Usage(string command, string usage) =>
        (Plain($"Usage: /{command} {usage}"), "invalid arguments");

    private static string FormatNode(string title, string group, string nodeName, OwnedNodeDetails details)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"*{title}*");
        builder.AppendLine();
        NodeFormatting.AppendNodeDetails(builder, group, nodeName, details);
        return builder.ToString();
    }

    private static string Bold(string value) => $"*{ChatHelper.EscapeMarkdownV2Plaintext(value)}*";
    private static string Plain(string value) => ChatHelper.EscapeMarkdownV2Plaintext(value);

    private static bool TryTokenize(string? argument, out List<string> tokens, out string? error)
    {
        tokens = [];
        error = null;
        if (string.IsNullOrWhiteSpace(argument))
            return true;

        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < argument.Length; i++)
        {
            char c = argument[i];
            if (c == '"')
            {
                if (quoted && i + 1 < argument.Length && argument[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                    continue;
                }
                quoted = !quoted;
                continue;
            }
            if (!quoted && char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(c);
        }
        if (quoted)
        {
            error = "Unbalanced quotes in command arguments.";
            return false;
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return true;
    }

    private static bool TryParseOptions(List<string> tokens, int startIndex, string[] allowedOptions, out Dictionary<string, string> options, out string? error)
    {
        options = new Dictionary<string, string>(StringComparer.Ordinal);
        error = null;
        for (int i = startIndex; i < tokens.Count; i++)
        {
            var token = tokens[i];
            int equals = token.IndexOf('=');
            if (equals <= 0)
            {
                error = $"Expected key=value but got '{token}'.";
                return false;
            }
            string key = token[..equals];
            if (!allowedOptions.Contains(key, StringComparer.Ordinal))
            {
                error = $"Unknown option '{key}'. Supported options: {string.Join(", ", allowedOptions)}.";
                return false;
            }
            if (!options.TryAdd(key, token[(equals + 1)..]))
            {
                error = $"Option '{key}' was specified more than once.";
                return false;
            }
        }
        return true;
    }

    private static bool TryBuildNodeDetails(Dictionary<string, string> options, out OwnedNodeDetails details, out string? error)
    {
        details = null!;
        error = null;
        if (!options.TryGetValue("host", out var host) || string.IsNullOrWhiteSpace(host))
        {
            error = "host=<host> is required.";
            return false;
        }
        if (!options.TryGetValue("port", out var portText) || !TryParsePort(portText, out int port))
        {
            error = "port=<port> is required and must be an integer between 1 and 65535.";
            return false;
        }
        if (!TryGetBoolean(options, "deactivated", out bool deactivated, out error))
            return false;
        details = new OwnedNodeDetails(
            host.Trim(),
            port,
            GetNonEmpty(options, "plugin"),
            GetNonEmpty(options, "plugin_version"),
            GetNonEmpty(options, "plugin_options"),
            GetNonEmpty(options, "plugin_arguments"),
            deactivated,
            ParseList(options, "tags"),
            ParseList(options, "ipsks"));
        return true;
    }

    private static bool TryBuildNodePatch(Dictionary<string, string> options, out OwnedNodePatch patch, out string? error)
    {
        patch = null!;
        error = null;

        string? host = null;
        if (options.TryGetValue("host", out var hostValue))
        {
            if (string.IsNullOrWhiteSpace(hostValue))
            {
                error = "host cannot be empty.";
                return false;
            }
            host = hostValue.Trim();
        }

        int? port = null;
        if (options.TryGetValue("port", out var portText))
        {
            if (!TryParsePort(portText, out int value))
            {
                error = "port must be an integer between 1 and 65535.";
                return false;
            }
            port = value;
        }

        bool? deactivated = null;
        if (options.ContainsKey("deactivated"))
        {
            if (!TryGetBoolean(options, "deactivated", out bool value, out error))
                return false;
            deactivated = value;
        }

        patch = new OwnedNodePatch(
            host,
            port,
            GetOptional(options, "plugin"),
            GetOptional(options, "plugin_version"),
            GetOptional(options, "plugin_options"),
            GetOptional(options, "plugin_arguments"),
            deactivated,
            options.ContainsKey("tags") ? ParseList(options, "tags") : null,
            options.ContainsKey("ipsks") ? ParseList(options, "ipsks") : null);
        return true;
    }

    private static string? GetOptional(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) ? value : null;

    private static string? GetNonEmpty(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static IReadOnlyList<string> ParseList(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && value.Length > 0
            ? value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];

    private static bool TryParsePort(string value, out int port) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

    private static bool TryGetBoolean(Dictionary<string, string> options, string key, out bool value, out string? error)
    {
        value = false;
        error = null;
        if (!options.TryGetValue(key, out var text))
            return true;
        if (bool.TryParse(text, out value))
            return true;
        error = $"{key} must be true or false.";
        return false;
    }
}
