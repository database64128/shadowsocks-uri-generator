using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class ManagementTokenCommands
{
    public static async Task<string> HandleAsync(ITelegramBotClient client, Message message, string command, string? argument, SnapshotStore snapshotStore, CancellationToken cancellationToken)
    {
        string reply;
        if (message.Chat.Type != ChatType.Private || message.From is null || message.Chat.Id != message.From.Id)
            reply = "This command must be used in a private chat.";
        else
        {
            var store = new ManagementTokenStore(snapshotStore);
            var parts = (argument ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (command == "token_list" && parts.Length == 0)
            {
                var result = await store.ListForTelegramAsync(message.From.Id, cancellationToken);
                reply = result.Status == ManagementTokenStatus.Success
                    ? result.Value!.Count == 0 ? "No management tokens." : "Management tokens:\n" + string.Join("\n", result.Value)
                    : Describe(result.Status);
            }
            else if (command == "token_generate" && (parts.Length != 2 || parts[1] != "confirm"))
                reply = "Server-side generation exposes the token to the server and Telegram; Telegram bot chats are not end-to-end encrypted. For better security generate a token locally and use /token_add <name> <sha256>. To accept this risk use /token_generate <name> confirm.";
            else if (command == "token_add" && parts.Length == 2 && parts[1].Length == 64 && parts[1].All(char.IsAsciiHexDigit))
                reply = Describe(await store.CreateForTelegramAsync(message.From.Id, parts[0], parts[1].ToLowerInvariant(), cancellationToken));
            else if (command == "token_generate" && parts.Length == 2)
            {
                var (token, hash) = ManagementToken.Generate();
                var status = await store.CreateForTelegramAsync(message.From.Id, parts[0], hash, cancellationToken);
                reply = status == ManagementTokenStatus.Success
                    ? $"Management token (shown once): {token}\nSave it securely. It was generated on the server and sent through Telegram; revoke it if exposed."
                    : Describe(status);
            }
            else if (command == "token_revoke" && parts.Length == 1)
                reply = Describe(await store.RevokeForTelegramAsync(message.From.Id, parts[0], cancellationToken));
            else
                reply = "Invalid request. Use /token_add <name> <sha256>, /token_generate <name> confirm, /token_list, or /token_revoke <name>. Names cannot contain spaces.";
        }
        await client.SendMessage(message.Chat.Id, reply, replyParameters: message, protectContent: true, cancellationToken: cancellationToken);
        return "handled";
    }

    private static string Describe(ManagementTokenStatus status) => status switch
    {
        ManagementTokenStatus.Success => "Done.",
        ManagementTokenStatus.NotLinked => "Link your account first.",
        ManagementTokenStatus.Unapproved => "Ask the administrator to verify your Telegram association first.",
        ManagementTokenStatus.UserNotFound or ManagementTokenStatus.AmbiguousUser => "Your linked user does not exist or is ambiguous; contact the administrator.",
        ManagementTokenStatus.TokenNotFound => "Token not found.",
        ManagementTokenStatus.DuplicateName => "A token with that name already exists.",
        ManagementTokenStatus.DuplicateHash => "That token hash is already in use.",
        _ => throw new InvalidOperationException("Unexpected token operation result."),
    };
}
