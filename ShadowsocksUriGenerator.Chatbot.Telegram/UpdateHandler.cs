using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Chatbot.Telegram.Commands;
using ShadowsocksUriGenerator.Chatbot.Telegram.Storage;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
using System.Collections.Frozen;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public sealed partial class UpdateHandler
{
    private readonly string _botUsername;
    private readonly ILogger _logger;
    private readonly ITelegramBotClient _botClient;
    private readonly SnapshotStore _store;
    private readonly BotDatabase _database;
    private readonly OwnedResourceDatabase _ownedDatabase;
    private readonly FrozenDictionary<string, BotCommandDefinition> _commands;

    public UpdateHandler(string botUsername, ILogger logger, ITelegramBotClient botClient, SnapshotStore store)
    {
        _botUsername = botUsername;
        _logger = logger;
        _botClient = botClient;
        _store = store;
        _database = new(store.Options);
        _ownedDatabase = new(store.Options);

        var definitions = CommandRegistry.CreateDefinitions();
        _commands = definitions.ToFrozenDictionary(x => x.Name, StringComparer.Ordinal);
        BotCommandsPublic = [.. definitions.Where(x => !x.PrivateOnly).Select(x => x.ToBotCommand())];
        BotCommandsPrivate = [.. definitions.Select(x => x.ToBotCommand())];
    }

    /// <summary>Gets public bot commands that are available to all types of chats.</summary>
    public BotCommand[] BotCommandsPublic { get; }

    /// <summary>Gets all bot commands, including private-chat-only commands.</summary>
    public BotCommand[] BotCommandsPrivate { get; }

    public async Task RunAsync(ChannelReader<Update> reader, CancellationToken cancellationToken = default)
    {
        await foreach (Update update in reader.ReadAllAsync(cancellationToken))
        {
            LogReceivedUpdate(update.Id);

            if (update.Message is Message message)
                await HandleCommandAsync(message, cancellationToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Received update with ID {UpdateId}")]
    private partial void LogReceivedUpdate(int updateId);

    private async Task HandleCommandAsync(Message message, CancellationToken cancellationToken = default)
    {
        var (command, argument) = ChatHelper.ParseMessageIntoCommandAndArgument(message.Text ?? "", _botUsername);
        if (command is null)
            return;
        if (!_commands.TryGetValue(command, out var definition))
        {
            LogUnknownCommand(command);
            return;
        }

        bool isPrivateChat = message.Chat.Type == ChatType.Private
            && message.From is not null
            && message.Chat.Id == message.From.Id;
        string? loggedText = definition.Sensitive ? "[sensitive command redacted]" : message.Text;

        try
        {
            if (definition.PrivateOnly && !isPrivateChat)
            {
                _ = await _botClient.SendMessage(
                    message.Chat.Id,
                    "This command must be used in a private chat.",
                    replyParameters: message,
                    cancellationToken: cancellationToken);
                LogHandledCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, "not a private chat");
                return;
            }

            var config = await _database.GetConfigAsync(cancellationToken);
            var context = new CommandContext(
                _botClient,
                message,
                command,
                argument,
                config,
                _database,
                _ownedDatabase,
                _store);
            string result = await definition.HandlerAsync(context, cancellationToken);
            LogHandledCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, result);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (definition.Sensitive)
                LogSensitiveCommandFailure(ex.GetType().FullName ?? ex.GetType().Name);
            else
                LogFailedToHandleCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, ex);
            try
            {
                await _botClient.SendMessage(
                    message.Chat.Id,
                    "The command outcome is uncertain. Check your resources before retrying or contact the administrator.",
                    replyParameters: message,
                    cancellationToken: cancellationToken);
            }
            catch (Exception replyException) when (replyException is not OperationCanceledException)
            {
                if (definition.Sensitive)
                    LogSensitiveCommandFailure(replyException.GetType().FullName ?? replyException.GetType().Name);
                else
                    LogFailedToHandleCommand(loggedText, message.From, message.Chat.Type, message.Chat.Title, message.Chat.Id, replyException);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Trace, Message = "Ignoring unknown bot command {Command}")]
    private partial void LogUnknownCommand(string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sensitive command failed with {ExceptionType}; details omitted to protect credentials.")]
    private partial void LogSensitiveCommandFailure(string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Handled command {Text} from {From} in {ChatType} chat {ChatTitle} ({ChatId}): {Result}")]
    private partial void LogHandledCommand(string? text, User? from, ChatType chatType, string? chatTitle, long chatId, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to handle command {Text} from {From} in {ChatType} chat {ChatTitle} ({ChatId})")]
    private partial void LogFailedToHandleCommand(string? text, User? from, ChatType chatType, string? chatTitle, long chatId, Exception ex);
}
