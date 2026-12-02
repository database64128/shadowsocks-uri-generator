using System.Text.Json;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public sealed record OwnerCommandRequest(string? Group, string? Node, string? Name, OwnedNodeDetails? Details);

public static class SqliteCommands
{
    private static readonly JsonSerializerOptions s_jsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<string> HandleAsync(ITelegramBotClient client, Message message, string command, string? argument, TelegramStore store, CancellationToken cancellationToken)
    {
        string reply;
        if (message.Chat.Type != ChatType.Private || message.From is null || message.Chat.Id != message.From.Id)
            reply = "This command must be used in a private chat.";
        else if (command == "link")
        {
            if (string.IsNullOrWhiteSpace(argument))
                reply = "Provide your user ID after the command.";
            else
                reply = (await store.LinkAsync(message.From.Id, argument.Trim(), cancellationToken)) switch
                {
                    TelegramAssociationResult.Success => $"Your account is linked. Ask the administrator to verify Telegram ID {message.From.Id} before accessing your account.",
                    TelegramAssociationResult.Disabled => "The admin has disabled Telegram association.",
                    TelegramAssociationResult.UserNotFound => "User not found.",
                    TelegramAssociationResult.AmbiguousUser => "User ID is ambiguous; contact the administrator.",
                    TelegramAssociationResult.AlreadyLinked => "Your account is already linked. Unlink it first to change users.",
                    _ => throw new InvalidOperationException("Unexpected association result."),
                };
        }
        else if (command == "unlink")
        {
            reply = (await store.UnlinkAsync(message.From.Id, cancellationToken)) switch
            {
                TelegramAssociationResult.Success => "Your account is unlinked.",
                TelegramAssociationResult.Disabled => "The admin has disabled Telegram association.",
                TelegramAssociationResult.NotLinked => "Your account is not linked.",
                _ => throw new InvalidOperationException("Unexpected association result."),
            };
        }
        else
        {
            OwnerCommandRequest? request;
            try
            {
                request = argument is null ? null : JsonSerializer.Deserialize<OwnerCommandRequest>(argument, s_jsonOptions);
            }
            catch (JsonException)
            {
                request = null;
            }
            if (request is null || string.IsNullOrEmpty(request.Group))
                reply = "Invalid request. Supply a JSON object with the required fields.";
            else
            {
                var authorization = await store.ApplyOwnedDetailedAsync(message.From.Id, (manager, userId) => command switch
                {
                    "create_group" => manager.CreateGroup(userId, request.Group),
                    "rename_group" when request.Name is not null => manager.RenameGroup(userId, request.Group, request.Name),
                    "delete_group" => manager.DeleteGroup(userId, request.Group),
                    "create_node" when request.Node is not null && request.Details is not null => manager.CreateNode(userId, request.Group, request.Node, request.Details),
                    "update_node" when request.Node is not null && request.Details is not null => manager.UpdateNode(userId, request.Group, request.Node, request.Details),
                    "rename_node" when request.Node is not null && request.Name is not null => manager.RenameNode(userId, request.Group, request.Node, request.Name),
                    "delete_node" when request.Node is not null => manager.DeleteNode(userId, request.Group, request.Node),
                    _ => OwnedResourceResult.InvalidInput,
                }, cancellationToken);
                reply = authorization.Status switch
                {
                    ManagementTokenStatus.NotLinked => "Link your account first.",
                    ManagementTokenStatus.Unapproved => "Ask the administrator to verify your Telegram association first.",
                    ManagementTokenStatus.UserNotFound or ManagementTokenStatus.AmbiguousUser => "Your linked user does not exist or is ambiguous; contact the administrator.",
                    ManagementTokenStatus.Success => authorization.Value switch
                    {
                        null => throw new InvalidOperationException("Missing ownership result."),
                        OwnedResourceResult.Success => "Done.",
                        OwnedResourceResult.InvalidInput => "Invalid resource name or node details.",
                        OwnedResourceResult.UserNotFound => "Your linked user no longer exists.",
                        OwnedResourceResult.NotFound => "Resource not found.",
                        OwnedResourceResult.Forbidden => "You do not own this resource.",
                        OwnedResourceResult.Conflict => "The resource conflicts with existing data or cannot be modified safely.",
                        _ => throw new InvalidOperationException("Unexpected ownership result."),
                    },
                    _ => throw new InvalidOperationException("Unexpected authorization result."),
                };
            }
        }
        await client.SendMessage(message.Chat.Id, reply, replyParameters: message, cancellationToken: cancellationToken);
        return "handled";
    }
}
