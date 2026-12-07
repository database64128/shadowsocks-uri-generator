using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Chatbot.Telegram.Commands;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Services;
using ShadowsocksUriGenerator.Storage;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public sealed partial class UpdateHandler(string botUsername, ILogger logger, ITelegramBotClient botClient, SnapshotStore store)
{
    private readonly OwnedResourceDatabase _ownedDatabase = new(store.Options);
    /// <summary>
    /// Gets public bot commands that are available to all types of chats.
    /// </summary>
    public static BotCommand[] BotCommandsPublic =>
    [
        new() { Command = "start", Description = "Cleared for takeoff!", },
        new() { Command = "list_users", Description = "List all users", },
        new() { Command = "list_nodes", Description = "List all nodes or nodes from the specified group", },
        new() { Command = "list_groups", Description = "List all groups", },
        new() { Command = "list_group_members", Description = "List members of the specified group; owners also see type and credential status", },
        new() { Command = "list_owned_nodes", Description = "List nodes owned by you or the specified user", },
        new() { Command = "list_owned_groups", Description = "List groups owned by you or the specified user", },
        new() { Command = "get_user_data_usage", Description = "Get data usage statistics of the associated user or the specified user", },
        new() { Command = "get_user_data_limit", Description = "Get data limit settings of the associated user or the specified user", },
        new() { Command = "get_group_data_usage", Description = "Get data usage statistics of groups you own or the specified group", },
        new() { Command = "get_group_data_limit", Description = "Get data limit settings of the specified group", },
        new() { Command = "report", Description = "Generate server usage report", },
        new() { Command = "report_csv", Description = "Generate server usage report in CSV format", },
    ];

    /// <summary>
    /// Gets private bot commands that are only available to private chats.
    /// </summary>
    public static BotCommand[] BotCommandsPrivate =>
    [
        new() { Command = "register", Description = "Register with a one-time registration token", },
        new() { Command = "link", Description = "Link using a one-time bot link token", },
        new() { Command = "unlink", Description = "Unlink your Telegram account from the user", },
        new() { Command = "rotate_delivery", Description = "Refresh your online config delivery secret", },
        new() { Command = "get_ss_links", Description = "Get your ss:// links to all servers or servers from the specified group", },
        new() { Command = "get_online_config_links", Description = "Get online config API URLs and tokens", },
        new() { Command = "get_credentials", Description = "Get your credentials to all servers or servers from the specified group", },
    ];

    public static BotCommand[] BotCommandsSqlitePrivate =>
    [
        new() { Command = "group_create", Description = "Create a group you own: <group>" },
        new() { Command = "group_rename", Description = "Rename an owned group: <group> <new_name>" },
        new() { Command = "group_delete", Description = "Delete an owned group: <group>" },
        new() { Command = "node_create", Description = "Create an owned node: <group> <node> host=... port=... [plugin=...] [tags=a,b]" },
        new() { Command = "node_update", Description = "Update an owned node: <group> <node> [host=...] [port=...] [plugin=...]" },
        new() { Command = "node_rename", Description = "Rename an owned node: <group> <node> <new_name>" },
        new() { Command = "node_delete", Description = "Delete an owned node: <group> <node>" },
        new() { Command = "ssmv1_get", Description = "Show a group's SSMv1 server: <group>" },
        new() { Command = "ssmv1_set", Description = "Set a group's SSMv1 server: <group> [base_uri] [method=...]" },
        new() { Command = "ssmv1_remove", Description = "Remove a group's SSMv1 server: <group>" },
        new() { Command = "group_credentials", Description = "List member credentials of an owned group: <group>" },
        new() { Command = "group_generate_credentials", Description = "Generate member credentials in an owned group: <group> <method> [user...] [--all] [--force]" },
        new() { Command = "group_list_user_psks", Description = "List user PSKs of an owned group: <group>" },
        new() { Command = "group_credential_set", Description = "Set a member credential in an owned group: <group> <user> <method> <password>" },
        new() { Command = "group_credential_remove", Description = "Remove a member credential from an owned group: <group> <user>" },
        new() { Command = "group_member_add", Description = "Add users to an owned private group: <group> <user> [user...]" },
        new() { Command = "group_member_remove", Description = "Remove users from an owned private group: <group> <user> [user...]" },
        new() { Command = "group_type_set", Description = "Set an owned group to public or private: <group> public|private" },
        new() { Command = "group_pull", Description = "Pull server information for owned groups: [group...]" },
        new() { Command = "group_deploy", Description = "Deploy local configurations to owned groups: [group...]" },
        new() { Command = "token_add", Description = "Add a management token hash" },
        new() { Command = "token_generate", Description = "Generate a management token" },
        new() { Command = "token_list", Description = "List management token names" },
        new() { Command = "token_revoke", Description = "Revoke a management token" },
    ];

    public async Task RunAsync(ChannelReader<Update> reader, CancellationToken cancellationToken = default)
    {
        await foreach (Update update in reader.ReadAllAsync(cancellationToken))
        {
            LogReceivedUpdate(update.Id);

            if (update.Message is Message message)
            {
                await HandleCommandAsync(botClient, message, cancellationToken);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Received update with ID {UpdateId}")]
    private partial void LogReceivedUpdate(int updateId);

    private async Task HandleCommandAsync(ITelegramBotClient botClient, Message message, CancellationToken cancellationToken = default)
    {
        var (command, argument) = ChatHelper.ParseMessageIntoCommandAndArgument(message.Text, botUsername);
        bool sensitiveCommand = message.Text?.StartsWith("/token_", StringComparison.OrdinalIgnoreCase) == true
            || message.Text?.StartsWith("/register", StringComparison.OrdinalIgnoreCase) == true
            || message.Text?.StartsWith("/link", StringComparison.OrdinalIgnoreCase) == true
            || message.Text?.StartsWith("/rotate_delivery", StringComparison.OrdinalIgnoreCase) == true
            || message.Text?.StartsWith("/group_credential_set", StringComparison.OrdinalIgnoreCase) == true
            || message.Text?.StartsWith("/set_group_credential", StringComparison.OrdinalIgnoreCase) == true;
        string? loggedText = sensitiveCommand ? "[sensitive command redacted]" : message.Text;

        try
        {
            string result;
            if (command is "unlink" or "group_create" or "group_rename" or "group_delete" or "node_create" or "node_update" or "node_rename" or "node_delete"
                or "ssmv1_get" or "ssmv1_set" or "ssmv1_remove"
                or "group_member_add" or "group_member_remove" or "group_type_set"
                or "group_credentials" or "group_generate_credentials" or "group_list_user_psks" or "group_credential_set" or "group_credential_remove"
                or "group_pull" or "group_deploy")
            {
                result = await SqliteCommands.HandleAsync(botClient, message, command, argument, _ownedDatabase, store, cancellationToken);
            }
            else if (command == "list_group_members"
                && await ListCommands.TryListOwnedGroupMembersAsync(botClient, message, argument, _ownedDatabase, cancellationToken) is { } ownedMembers)
            {
                result = ownedMembers;
            }
            else if (command is "register" or "link" or "rotate_delivery")
            {
                result = await RegistrationCommands.HandleAsync(botClient, message, command, argument, store, cancellationToken);
            }
            else if (command is "token_add" or "token_generate" or "token_list" or "token_revoke")
            {
                result = await ManagementTokenCommands.HandleAsync(botClient, message, command, argument, store, cancellationToken);
            }
            else
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                var config = BotConfig.FromDatabase(snapshot.Bot, snapshot.Users);
                var data = new DataService(NullLogger<DataService>.Instance, snapshot.Users, snapshot.Nodes, snapshot.Settings);
                result = command switch
                {
                    "start" => await AuthCommands.StartAsync(botClient, message, config, cancellationToken),
                    "list_users" => await ListCommands.ListUsersAsync(botClient, message, config, data, cancellationToken),
                    "list_nodes" => await ListCommands.ListNodesAsync(botClient, message, argument, config, data, cancellationToken),
                    "list_groups" => await ListCommands.ListGroupsAsync(botClient, message, config, data, cancellationToken),
                    "list_group_members" => await ListCommands.ListGroupMembersAsync(botClient, message, argument, config, data, _ownedDatabase, cancellationToken),
                    "list_owned_nodes" => await ListCommands.ListOwnedNodesAsync(botClient, message, argument, config, data, cancellationToken),
                    "list_owned_groups" => await ListCommands.ListOwnedGroupsAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_user_data_usage" => await DataCommands.GetUserDataUsageAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_user_data_limit" => await DataCommands.GetUserDataLimitAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_group_data_usage" => await DataCommands.GetGroupDataUsageAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_group_data_limit" => await DataCommands.GetGroupDataLimitAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_ss_links" => await CredCommands.GetSsLinksAsync(botClient, message, argument, config, data, cancellationToken),
                    "get_online_config_links" => await CredCommands.GetOnlineConfigLinksAsync(botClient, message, config, data, cancellationToken),
                    "get_credentials" => await CredCommands.GetCredentialsAsync(botClient, message, argument, config, data, cancellationToken),
                    "report" => await ReportCommand.GenerateReportAsync(botClient, message, argument, config, data, cancellationToken),
                    "report_csv" => await ReportCommand.GenerateReportAsync(botClient, message, "csv", config, data, cancellationToken),
                    _ => "unknown command",
                };
            }

            LogHandledCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (sensitiveCommand)
                LogSensitiveCommandFailure(ex.GetType().FullName ?? ex.GetType().Name);
            else
                LogFailedToHandleCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, ex);
            try
            {
                await botClient.SendMessage(message.Chat.Id, "The command outcome is uncertain. Check your resources before retrying or contact the administrator.", replyParameters: message, cancellationToken: cancellationToken);
            }
            catch (Exception replyException) when (replyException is not OperationCanceledException)
            {
                if (sensitiveCommand)
                    LogSensitiveCommandFailure(replyException.GetType().FullName ?? replyException.GetType().Name);
                else
                    LogFailedToHandleCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, replyException);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sensitive command failed with {ExceptionType}; details omitted to protect credentials.")]
    private partial void LogSensitiveCommandFailure(string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handled command {Text} from {From} in {ChatType} chat {ChatTitle} ({ChatId}): {Result}")]
    private partial void LogHandledCommand(string? text, User? from, ChatType chatType, string? chatTitle, long chatId, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to handle command {Text} from {From} in {ChatType} chat {ChatTitle} ({ChatId})")]
    private partial void LogFailedToHandleCommand(string? text, User? from, ChatType chatType, string? chatTitle, long chatId, Exception ex);
}
