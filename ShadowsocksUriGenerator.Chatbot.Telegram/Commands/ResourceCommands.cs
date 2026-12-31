using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Globalization;
using System.Text;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ResourceCommands
{
    private static readonly string[] CreateNodeOptions =
        ["host", "port", "plugin", "plugin_version", "plugin_options", "plugin_arguments", "deactivated", "tcp_fast_open", "tags", "ipsks"];
    private static readonly string[] UpdateNodeOptions = CreateNodeOptions;
    private static readonly string[] SetSsmv1Options = ["method"];

    public static async Task<string> UnlinkAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Config.AllowChatAssociation)
            return await context.ReplyAsync(Plain("The admin has disabled Telegram association."), cancellationToken, "handled");
        var reply = (await context.OwnedDatabase.UnlinkAsync(context.TelegramUserId!.Value, cancellationToken)) switch
        {
            TelegramAssociationResult.Success => Plain("Your account is unlinked."),
            TelegramAssociationResult.Disabled => Plain("The admin has disabled Telegram association."),
            TelegramAssociationResult.NotLinked => Plain("Your account is not linked."),
            _ => throw new InvalidOperationException("Unexpected association result."),
        };
        return await context.ReplyAsync(reply, cancellationToken, "handled");
    }

    public static Task<string> UserRenameAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RenameUserAsync, cancellationToken);

    public static Task<string> GroupCreateAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, CreateGroupAsync, cancellationToken);

    public static Task<string> GroupRenameAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RenameGroupAsync, cancellationToken);

    public static Task<string> GroupDeleteAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, DeleteGroupAsync, cancellationToken);

    public static Task<string> NodeCreateAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, CreateNodeAsync, cancellationToken);

    public static Task<string> NodeUpdateAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, UpdateNodeAsync, cancellationToken);

    public static Task<string> NodeRenameAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RenameNodeAsync, cancellationToken);

    public static Task<string> NodeDeleteAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, DeleteNodeAsync, cancellationToken);

    public static Task<string> Ssmv1GetAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, GetSsmv1Async, cancellationToken);

    public static Task<string> Ssmv1SetAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, SetSsmv1Async, cancellationToken);

    public static Task<string> Ssmv1RemoveAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RemoveSsmv1Async, cancellationToken);

    public static Task<string> GroupCredentialsAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, GetGroupCredentialsAsync, cancellationToken);

    public static Task<string> GroupGenerateCredentialsAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, GenerateGroupCredentialsAsync, cancellationToken);

    public static Task<string> GroupListUserPsksAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, ListUserPsksAsync, cancellationToken);

    public static Task<string> GroupCredentialSetAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, SetGroupCredentialAsync, cancellationToken);

    public static Task<string> GroupCredentialRemoveAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RemoveGroupCredentialAsync, cancellationToken);

    public static Task<string> GroupMemberAddAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, AddGroupMembersAsync, cancellationToken);

    public static Task<string> GroupMemberRemoveAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, RemoveGroupMembersAsync, cancellationToken);

    public static Task<string> GroupTypeSetAsync(CommandContext context, CancellationToken cancellationToken = default)
        => ExecuteAsync(context, SetGroupTypeAsync, cancellationToken);

    public static Task<string> GroupPullAsync(CommandContext context, CancellationToken cancellationToken = default)
        => SyncGroupsAsync(context, pull: true, cancellationToken);

    public static Task<string> GroupDeployAsync(CommandContext context, CancellationToken cancellationToken = default)
        => SyncGroupsAsync(context, pull: false, cancellationToken);

    private static async Task<string> ExecuteAsync(
        CommandContext context,
        Func<List<string>, OwnedUser, OwnedResourceDatabase, CancellationToken, Task<(string Reply, string Result)>> action,
        CancellationToken cancellationToken)
    {
        if (!CommandArguments.TryTokenize(context.Argument, out var tokens, out var tokenError))
            return await context.ReplyAsync(Plain(tokenError!), cancellationToken, "invalid arguments");
        var user = await context.OwnedDatabase.ResolveTelegramAsync(context.TelegramUserId!.Value, cancellationToken);
        if (user is null)
            return await context.ReplyAsync(Plain("Link your Telegram account first with /link."), cancellationToken, "not linked");

        var (reply, result) = await action(tokens, user, context.OwnedDatabase, cancellationToken);
        return await context.ReplyAsync(reply, cancellationToken, result);
    }

    private static async Task<(string Reply, string Result)> RenameUserAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("user_rename", "<new_name>");
        var newName = tokens[0];
        if (!ResourceNames.IsValidName(newName))
            return (Plain("Invalid username."), "invalid input");

        var outcome = await store.RenameUserAsync(user.Id, newName, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Username changed*\n\nOld name: {Bold(user.Name)}\nNew name: {Bold(newName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid username.", "Your linked user no longer exists.", "That username is already in use."),
        };
    }

    private static async Task<(string Reply, string Result)> CreateGroupAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_create", "<group>");
        var group = tokens[0];
        if (!ResourceNames.IsValidName(group))
            return (Plain("Invalid group name."), "invalid input");

        var outcome = await store.CreateGroupAsync(user.Id, group, false, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group created*\n\nGroup: {Bold(group)}", "success"),
            OwnedResourceResult.InvalidInput => (Plain("Invalid group name."), "invalid input"),
            OwnedResourceResult.UserNotFound => (Plain("Your linked user no longer exists."), "user not found"),
            OwnedResourceResult.Conflict => (Plain("A group with that name already exists."), "conflict"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "A group with that name already exists."),
        };
    }

    private static async Task<(string Reply, string Result)> RenameGroupAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("group_rename", "<group> <new_name>");
        var (group, newName) = (tokens[0], tokens[1]);
        if (!ResourceNames.IsValidName(newName))
            return (Plain("Invalid new group name."), "invalid input");

        var outcome = await store.RenameGroupAsync(user.Id, group, newName, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group renamed*\n\nOld name: {Bold(group)}\nNew name: {Bold(newName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid new group name.", "Group not found.",
                "The new name is already in use, or the group contains nodes owned by other users."),
        };
    }

    private static async Task<(string Reply, string Result)> DeleteGroupAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_delete", "<group>");
        var group = tokens[0];

        var outcome = await store.DeleteGroupAsync(user.Id, group, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group deleted*\n\nGroup: {Bold(group)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.",
                "The group contains nodes owned by other users."),
        };
    }

    private static async Task<(string Reply, string Result)> CreateNodeAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 3)
            return Usage("node_create", "<group> <node> host=<host> port=<port> [plugin=...] [plugin_version=...] [plugin_options=...] [plugin_arguments=...] [deactivated=true|false] [tcp_fast_open=true|false] [tags=a,b] [ipsks=x,y]");
        if (!TryParseOptions(tokens, 2, CreateNodeOptions, out var options, out var optionError))
            return (Plain(optionError!), "invalid arguments");
        if (!TryBuildNodeDetails(options, out var details, out var detailError))
            return (Plain(detailError!), "invalid arguments");

        var (group, nodeName) = (tokens[0], tokens[1]);
        var outcome = await store.CreateNodeAsync(user.Id, group, nodeName, details, cancellationToken);
        var created = outcome == OwnedResourceResult.Success
            ? (await store.GetNodeAsync(user.Id, group, nodeName, cancellationToken))?.Details
            : null;
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatNode("Node created", group, nodeName, created!), "success"),
            _ => ResourceFailure(outcome, "Invalid node details. Check the host, port, and field lengths.", "Group not found.",
                "A node with that name already exists in the group."),
        };
    }

    private static async Task<(string Reply, string Result)> UpdateNodeAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 3)
            return Usage("node_update", "<group> <node> [host=...] [port=...] [plugin=...] [plugin_version=...] [plugin_options=...] [plugin_arguments=...] [deactivated=true|false] [tcp_fast_open=true|false] [tags=a,b] [ipsks=x,y]\nEmpty text values clear a field.");
        if (!TryParseOptions(tokens, 2, UpdateNodeOptions, out var options, out var optionError))
            return (Plain(optionError!), "invalid arguments");
        if (options.Count == 0)
            return (Plain("Specify at least one field to update."), "invalid arguments");
        if (!TryBuildNodePatch(options, out var patch, out var patchError))
            return (Plain(patchError!), "invalid arguments");

        var (group, nodeName) = (tokens[0], tokens[1]);
        var outcome = await store.UpdateNodeAsync(user.Id, group, nodeName, patch, cancellationToken);
        var updated = outcome == OwnedResourceResult.Success
            ? (await store.GetNodeAsync(user.Id, group, nodeName, cancellationToken))?.Details
            : null;
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatNode("Node updated", group, nodeName, updated!), "success"),
            _ => ResourceFailure(outcome, "Invalid node details. Check the host, port, and field lengths.", "Node not found.", "The update conflicts with existing data."),
        };
    }

    private static async Task<(string Reply, string Result)> RenameNodeAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 3)
            return Usage("node_rename", "<group> <node> <new_name>");
        var (group, nodeName, newName) = (tokens[0], tokens[1], tokens[2]);
        if (!ResourceNames.IsValidName(newName))
            return (Plain("Invalid new node name."), "invalid input");

        var outcome = await store.RenameNodeAsync(user.Id, group, nodeName, newName, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Node renamed*\n\nGroup: {Bold(group)}\nOld name: {Bold(nodeName)}\nNew name: {Bold(newName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid new node name.", "Node not found.",
                "A node with the new name already exists in the group."),
        };
    }

    private static async Task<(string Reply, string Result)> DeleteNodeAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("node_delete", "<group> <node>");
        var (group, nodeName) = (tokens[0], tokens[1]);

        var outcome = await store.DeleteNodeAsync(user.Id, group, nodeName, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Node deleted*\n\nGroup: {Bold(group)}\nNode: {Bold(nodeName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid node name.", "Node not found.", "The node cannot be deleted."),
        };
    }

    private static async Task<(string Reply, string Result)> GetSsmv1Async(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("ssmv1_get", "<group>");
        var group = tokens[0];

        Ssmv1ServerDetails? details;
        try
        {
            if (await store.GetGroupAsync(user.Id, group, cancellationToken) is null)
                return ResourceFailure(OwnedResourceResult.NotFound, "Invalid group name.", "Group not found.", "The group cannot be read.");
            details = await store.GetSsmv1Async(user.Id, group, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return ResourceFailure(OwnedResourceResult.Forbidden, "Invalid group name.", "Group not found.", "The group cannot be read.");
        }

        if (details is null)
            return ($"Group {Bold(group)} " + Plain("has no SSMv1 server."), "not found");
        var builder = new StringBuilder();
        builder.AppendLine("*SSMv1 server*");
        builder.AppendLine();
        NodeFormatting.AppendSsmv1Server(builder, group, details);
        return (builder.ToString(), "success");
    }

    private static async Task<(string Reply, string Result)> SetSsmv1Async(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("ssmv1_set", "<group> [base_uri] [method=...]");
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
            return Usage("ssmv1_set", "<group> [base_uri] [method=...]");

        var outcome = await store.SetSsmv1Async(user.Id, group, baseUri, method, cancellationToken);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid SSMv1 base URI or method.", "Group not found.", "The SSMv1 server cannot be set.");
        var details = await store.GetSsmv1Async(user.Id, group, cancellationToken);

        var builder = new StringBuilder();
        builder.AppendLine("*SSMv1 server saved*");
        builder.AppendLine();
        NodeFormatting.AppendSsmv1Server(builder, group, details!);
        return (builder.ToString(), "success");
    }

    private static async Task<(string Reply, string Result)> RemoveSsmv1Async(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("ssmv1_remove", "<group>");
        var group = tokens[0];

        var outcome = await store.RemoveSsmv1Async(user.Id, group, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*SSMv1 server removed*\n\nGroup: {Bold(group)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The SSMv1 server cannot be removed."),
        };
    }

    private static async Task<(string Reply, string Result)> GetGroupCredentialsAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_credentials", "<group>");
        var group = tokens[0];

        OwnedGroupDetails? details;
        try
        {
            details = await store.GetGroupMembersAsync(user.Id, group, cancellationToken);
        }
        catch (UnauthorizedAccessException)
        {
            return ResourceFailure(OwnedResourceResult.Forbidden, "Invalid group name.", "Group not found.", "The group cannot be read.");
        }
        if (details is null)
            return ResourceFailure(OwnedResourceResult.NotFound, "Invalid group name.", "Group not found.", "The group cannot be read.");
        return (FormatGroupCredentials(group, details), "success");
    }

    private static async Task<(string Reply, string Result)> GenerateGroupCredentialsAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("group_generate_credentials", "<group> <method> [user...] [--all] [--force]");

        var group = tokens[0];
        var method = tokens[1];
        var optionTokens = tokens.Skip(2).ToArray();
        var allUsers = optionTokens.Contains("--all", StringComparer.Ordinal);
        var overwrite = optionTokens.Contains("--force", StringComparer.Ordinal);
        var userNames = optionTokens
            .Where(token => token is not "--all" and not "--force")
            .ToArray();
        if (!allUsers && userNames.Length == 0)
            return (Plain("Specify one or more users, or --all."), "invalid arguments");

        var outcome = await store.GenerateCredentialsAsync(user.Id, group, method, userNames, allUsers, overwrite, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Credentials generated*\n\nGroup: {Bold(group)}\n" + Plain("Use /group_credentials to view the result."), "success"),
            _ => ResourceFailure(outcome, "Invalid group or method.", "Group or user not found.", "The credentials cannot be generated."),
        };
    }

    private static async Task<(string Reply, string Result)> ListUserPsksAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 1)
            return Usage("group_list_user_psks", "<group>");
        var group = tokens[0];

        try
        {
            if (await store.GetGroupAsync(user.Id, group, cancellationToken) is null)
                return ResourceFailure(OwnedResourceResult.NotFound, "Invalid group name.", "Group not found.", "The group cannot be read.");
        }
        catch (UnauthorizedAccessException)
        {
            return ResourceFailure(OwnedResourceResult.Forbidden, "Invalid group name.", "Group not found.", "The group cannot be read.");
        }

        var psks = await store.ListUserPsksAsync(user.Id, group, cancellationToken);
        if (psks.Count == 0)
            return ($"Group {Bold(group)} " + Plain("has no user PSKs."), "not found");

        var builder = new StringBuilder();
        builder.AppendLine("*User PSKs*");
        builder.AppendLine();
        builder.AppendLine($"Group: {Bold(group)}");
        foreach (var (userName, psk) in psks)
            builder.AppendLine(Plain($"- {userName}: {psk}"));
        return (builder.ToString(), "success");
    }

    private static async Task<(string Reply, string Result)> SetGroupCredentialAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 4)
            return Usage("group_credential_set", "<group> <user> <method> <password>");
        var (group, userName, method, password) = (tokens[0], tokens[1], tokens[2], tokens[3]);

        var outcome = await store.SetMemberCredentialAsync(user.Id, group, userName, method, password, cancellationToken);
        if (outcome != OwnedResourceResult.Success)
            return ResourceFailure(outcome, "Invalid method or password.", "Group or user not found.", "The credential cannot be set.");

        var details = await store.GetGroupMembersAsync(user.Id, group, cancellationToken)
            ?? throw new InvalidOperationException("The group disappeared after saving a credential.");
        var saved = details.Members.Single(member => member.UserName == userName);
        return ($"*Credential saved*\n\nGroup: {Bold(group)}\nUser: {Bold(userName)}\nMethod: {Bold(saved.Method ?? string.Empty)}\nPassword: {Bold(saved.Password ?? string.Empty)}", "success");
    }

    private static async Task<(string Reply, string Result)> RemoveGroupCredentialAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2)
            return Usage("group_credential_remove", "<group> <user>");
        var (group, userName) = (tokens[0], tokens[1]);

        var outcome = await store.RemoveMemberCredentialAsync(user.Id, group, userName, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Credential removed*\n\nGroup: {Bold(group)}\nUser: {Bold(userName)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group or user name.", "Group or user not found.", "The credential cannot be removed."),
        };
    }

    private static async Task<(string Reply, string Result)> AddGroupMembersAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("group_member_add", "<group> <user> [user...]");
        var group = tokens[0];
        var userNames = tokens.Skip(1).ToArray();

        var outcome = await store.AddMembersAsync(user.Id, group, userNames, cancellationToken);
        var details = outcome == OwnedResourceResult.Success
            ? await store.GetGroupMembersAsync(user.Id, group, cancellationToken)
            : null;
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatGroupMembers("Group members updated", group, details!), "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group or user not found.",
                "Public groups already include every user; switch the group to private to manage members."),
        };
    }

    private static async Task<(string Reply, string Result)> RemoveGroupMembersAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count < 2)
            return Usage("group_member_remove", "<group> <user> [user...]");
        var group = tokens[0];
        var userNames = tokens.Skip(1).ToArray();

        var outcome = await store.RemoveMembersAsync(user.Id, group, userNames, cancellationToken);
        var details = outcome == OwnedResourceResult.Success
            ? await store.GetGroupMembersAsync(user.Id, group, cancellationToken)
            : null;
        return outcome switch
        {
            OwnedResourceResult.Success => (FormatGroupMembers("Group members updated", group, details!), "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group or user not found.",
                "Public groups include every user and cannot have members removed; switch the group to private first."),
        };
    }

    private static async Task<(string Reply, string Result)> SetGroupTypeAsync(List<string> tokens, OwnedUser user, OwnedResourceDatabase store, CancellationToken cancellationToken)
    {
        if (tokens.Count != 2 || tokens[1] is not ("public" or "private"))
            return Usage("group_type_set", "<group> public|private");
        var (group, type) = (tokens[0], tokens[1]);
        bool isPublic = type == "public";

        var outcome = await store.SetVisibilityAsync(user.Id, group, isPublic, cancellationToken);
        return outcome switch
        {
            OwnedResourceResult.Success => ($"*Group type updated*\n\nGroup: {Bold(group)}\nType: {Bold(type)}", "success"),
            _ => ResourceFailure(outcome, "Invalid group name.", "Group not found.", "The group type cannot be changed."),
        };
    }

    private static async Task<string> SyncGroupsAsync(CommandContext context, bool pull, CancellationToken cancellationToken)
    {
        if (!CommandArguments.TryTokenize(context.Argument, out var tokens, out var tokenError))
            return await context.ReplyAsync(Plain(tokenError!), cancellationToken, "invalid arguments");

        var user = await context.Database.ResolveTelegramAsync(context.TelegramUserId!.Value, cancellationToken);
        if (user is null)
            return await AuthorizationFailureAsync(context, ManagementTokenStatus.NotLinked, cancellationToken);

        var outcome = await new GroupSyncDatabase(context.DatabaseOptions).SyncForUserAsync(user.Id, tokens, pull, cancellationToken);
        if (outcome.Resolution != OwnedResourceResult.Success)
        {
            var (reply, result) = ResourceFailure(outcome.Resolution, "Invalid group list.", "Group not found.", "The groups cannot be synchronized.");
            return await context.ReplyAsync(reply, cancellationToken, result);
        }
        var report = outcome.Report ?? throw new InvalidOperationException("Missing group sync report.");
        if (report.Groups.Count == 0)
            return await context.ReplyAsync(Plain("You do not own any groups."), cancellationToken, "no groups");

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
        return await context.ReplyAsync(builder.ToString(), cancellationToken, report.FailedGroups.Count == 0 ? "success" : "partial failure");
    }

    private static async Task<string> AuthorizationFailureAsync(
        CommandContext context,
        ManagementTokenStatus status,
        CancellationToken cancellationToken)
    {
        var (reply, result) = AuthorizationFailure(status);
        return await context.ReplyAsync(reply, cancellationToken, result);
    }

    private static string FormatGroupMembers(string title, string group, OwnedGroupDetails details)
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

    private static string FormatGroupCredentials(string group, OwnedGroupDetails details)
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
        ManagementTokenStatus.UserNotFound =>
            (Plain("Your linked user no longer exists; contact the administrator."), "user not found"),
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

    private static bool TryParseOptions(List<string> tokens, int startIndex, string[] allowedOptions, out Dictionary<string, string> options, out string? error)
    {
        options = [with(StringComparer.Ordinal)];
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
        if (!TryGetBoolean(options, "deactivated", out bool? deactivated, out error)
            || !TryGetBoolean(options, "tcp_fast_open", out bool? tcpFastOpen, out error))
            return false;
        details = new OwnedNodeDetails(
            host.Trim(),
            port,
            GetNonEmpty(options, "plugin"),
            GetNonEmpty(options, "plugin_version"),
            GetNonEmpty(options, "plugin_options"),
            GetNonEmpty(options, "plugin_arguments"),
            deactivated ?? false,
            ParseList(options, "tags"),
            ParseList(options, "ipsks"),
            TcpFastOpen: tcpFastOpen ?? false);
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

        if (!TryGetBoolean(options, "deactivated", out bool? deactivated, out error)
            || !TryGetBoolean(options, "tcp_fast_open", out bool? tcpFastOpen, out error))
            return false;

        patch = new OwnedNodePatch(
            host,
            port,
            GetOptional(options, "plugin"),
            GetOptional(options, "plugin_version"),
            GetOptional(options, "plugin_options"),
            GetOptional(options, "plugin_arguments"),
            deactivated,
            options.ContainsKey("tags") ? ParseList(options, "tags") : null,
            options.ContainsKey("ipsks") ? ParseList(options, "ipsks") : null,
            tcpFastOpen);
        return true;
    }

    private static string? GetOptional(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) ? value : null;

    private static string? GetNonEmpty(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && value.Length > 0 ? value : null;

    private static string[] ParseList(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && value.Length > 0
            ? value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : [];

    private static bool TryParsePort(string value, out int port) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= 65535;

    private static bool TryGetBoolean(Dictionary<string, string> options, string key, out bool? value, out string? error)
    {
        value = null;
        error = null;
        if (!options.TryGetValue(key, out var text))
            return true;
        if (bool.TryParse(text, out bool parsed))
        {
            value = parsed;
            return true;
        }
        error = $"{key} must be true or false.";
        return false;
    }
}
