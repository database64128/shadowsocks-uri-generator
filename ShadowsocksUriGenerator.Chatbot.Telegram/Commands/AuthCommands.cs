using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class AuthCommands
{
    public static async Task<string> StartAsync(CommandContext context, CancellationToken cancellationToken = default)
    {
        var serviceName = string.IsNullOrEmpty(context.Config.ServiceName)
            ? "with us"
            : ChatHelper.EscapeMarkdownV2Plaintext(context.Config.ServiceName);

        var replyMarkdownV2 = $@"🧑‍✈️ Good evening\! Thank you for flying {serviceName}\.

✈️ Ask the administrator for a registration token and use `/register <name> <token>` in a private chat, or use `/link <token>` with a link token obtained from the management API\. Telegram bot chats are not end\-to\-end encrypted\.";

        _ = await context.BotClient.SendMessage(
            context.Message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: context.Message,
            cancellationToken: cancellationToken);

        return "success";
    }
}
