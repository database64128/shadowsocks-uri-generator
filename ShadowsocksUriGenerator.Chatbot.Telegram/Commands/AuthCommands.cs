using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

public static class AuthCommands
{
    public static async Task<string> StartAsync(ITelegramBotClient botClient, Message message, BotConfig config, CancellationToken cancellationToken = default)
    {
        var serviceName = string.IsNullOrEmpty(config.ServiceName) ? "with us" : config.ServiceName;

        var replyMarkdownV2 = $@"🧑‍✈️ Good evening\! Thank you for flying {serviceName}\.

✈️ Ask the administrator for a registration token and use `/register <name> <token>` in a private chat, or use `/link <token>` with a link token obtained from the management API\. Telegram bot chats are not end\-to\-end encrypted\.";

        await botClient.SendMessage(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return "success";
    }
}
