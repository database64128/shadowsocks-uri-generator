using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class RegistrationCommands
{
    public static async Task<string> HandleAsync(ITelegramBotClient client, Message message, string command, string? argument, SnapshotStore snapshotStore, CancellationToken cancellationToken)
    {
        string reply;
        if (message.Chat.Type != ChatType.Private || message.From is null || message.Chat.Id != message.From.Id)
            reply = "This command must be used in a private chat.";
        else
        {
            var store = new RegistrationTokenStore(snapshotStore);
            var parts = (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (command == "register" && parts.Length == 2)
            {
                var result = await store.RedeemRegistrationAsync(parts[1], parts[0], message.From.Id, cancellationToken);
                reply = result.Status == RegistrationTokenStatus.Success
                    ? $"Registration complete; your account is linked. User ID: {result.UserId}. Management token (shown once): {result.ManagementToken}\nKeep it secure. The token was generated on the server and sent through Telegram, whose bot chats are not end-to-end encrypted."
                    : Describe(result.Status);
            }
            else if (command == "link" && parts.Length == 1)
            {
                var result = await store.RedeemBotLinkAsync(parts[0], message.From.Id, cancellationToken);
                reply = result.Status == RegistrationTokenStatus.Success ? "Your account is linked." : Describe(result.Status);
            }
            else if (command == "rotate_delivery" && parts.Length == 0)
            {
                var result = await store.RotateDeliverySecretForTelegramAsync(message.From.Id, cancellationToken);
                reply = result.Status == RegistrationTokenStatus.Success
                    ? $"Your delivery secret is now {result.DeliverySecret}. Existing online config links no longer work. Use /get_online_config_links for replacement URLs."
                    : Describe(result.Status);
            }
            else
                reply = "Invalid request. Use /register <username> <registration-token>, /link <link-token>, or /rotate_delivery.";
        }
        await client.SendMessage(message.Chat.Id, reply, replyParameters: message, protectContent: true, cancellationToken: cancellationToken);
        return "handled";
    }

    private static string Describe(RegistrationTokenStatus status) => status switch
    {
        RegistrationTokenStatus.InvalidToken or RegistrationTokenStatus.Expired => "The token is invalid or expired.",
        RegistrationTokenStatus.InvalidUsername => "Invalid username.",
        RegistrationTokenStatus.UsernameTaken => "That username is already in use.",
        RegistrationTokenStatus.ChatAlreadyLinked => "This Telegram account is already linked. Unlink it before changing users.",
        RegistrationTokenStatus.UserAlreadyLinked => "That user is already linked to another Telegram account.",
        RegistrationTokenStatus.Disabled => "The administrator has disabled Telegram association.",
        RegistrationTokenStatus.InvalidTelegramId => "Invalid Telegram account.",
        RegistrationTokenStatus.NotLinked or RegistrationTokenStatus.Unapproved => "Link your account using a one-time link token first.",
        RegistrationTokenStatus.UserNotFound => "The linked user no longer exists.",
        _ => throw new InvalidOperationException($"Unexpected registration result: {status}."),
    };
}
