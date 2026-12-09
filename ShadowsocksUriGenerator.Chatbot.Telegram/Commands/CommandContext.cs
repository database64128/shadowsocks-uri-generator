using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

/// <summary>Everything a command handler needs, resolved once per update.</summary>
public sealed class CommandContext(
    ITelegramBotClient botClient,
    Message message,
    string command,
    string? argument,
    BotConfig config,
    BotDatabase database,
    OwnedResourceDatabase ownedDatabase,
    DbContextOptions<StorageContext> databaseOptions)
{
    public ITelegramBotClient BotClient { get; } = botClient;
    public Message Message { get; } = message;
    public string Command { get; } = command;
    public string? Argument { get; } = argument;
    public BotConfig Config { get; } = config;
    public BotDatabase Database { get; } = database;
    public OwnedResourceDatabase OwnedDatabase { get; } = ownedDatabase;
    public DbContextOptions<StorageContext> DatabaseOptions { get; } = databaseOptions;

    public long? TelegramUserId => Message.From?.Id;

    public string CommandInvocation => $"/{Command}";

    public string Usage(string? arguments = null) =>
        arguments is null ? $"Usage: {CommandInvocation}" : $"Usage: {CommandInvocation} {arguments}";

    public async Task<string> ReplyAsync(string text, CancellationToken cancellationToken, string result = "success")
    {
        _ = await BotClient.SendPossiblyLongTextMessageAsync(
            Message.Chat.Id,
            text,
            parseMode: ParseMode.MarkdownV2,
            replyParameters: Message,
            cancellationToken: cancellationToken);
        return result;
    }

    public async Task<string> ReplyPlainAsync(string text, CancellationToken cancellationToken, string result = "success")
    {
        _ = await BotClient.SendMessage(
            Message.Chat.Id,
            text,
            replyParameters: Message,
            protectContent: true,
            cancellationToken: cancellationToken);
        return result;
    }
}
