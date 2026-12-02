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

✈️ To get your boarding pass, please use `/link <UUID>` to link your Telegram account to your user\. Ask the administrator to verify your Telegram account before managing resources or tokens\.";

        await botClient.SendMessage(
            message.Chat.Id,
            replyMarkdownV2,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: message,
            cancellationToken: cancellationToken);

        return "success";
    }
}
