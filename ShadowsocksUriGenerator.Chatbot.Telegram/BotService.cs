using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Storage;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using BotDatabase = ShadowsocksUriGenerator.Chatbot.Telegram.Storage.BotDatabase;

namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public abstract partial class BotService : IHostedService
{
    private readonly ILogger<BotService> _logger;
    private readonly HttpClient _httpClient;
    private readonly DbContextOptions<StorageContext> _databaseOptions;
    private readonly ChannelReader<Update> _updateReader;

    public BotService(ILogger<BotService> logger, HttpClient httpClient, DbContextOptions<StorageContext> databaseOptions)
    {
        _logger = logger;
        _httpClient = httpClient;
        _databaseOptions = databaseOptions;
        Channel<Update> updateChannel = Channel.CreateBounded<Update>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
        });
        _updateReader = updateChannel.Reader;
        UpdateWriter = updateChannel.Writer;
    }

    public ChannelWriter<Update> UpdateWriter { get; }

    protected CancellationTokenSource? Cts { get; private set; }
    private Task? _handleUpdatesTask;

    public virtual Task StartAsync(CancellationToken cancellationToken) => StartBotAsync(cancellationToken);

    protected async Task<(TelegramBotClient, CancellationTokenSource)> StartBotAsync(CancellationToken cancellationToken = default)
    {
        BotConfig config;

        try
        {
            config = await new BotDatabase(_databaseOptions).GetConfigAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            throw new Exception("Failed to load config", ex);
        }

        var botToken = Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
        if (string.IsNullOrEmpty(botToken))
            botToken = config.BotToken;
        if (string.IsNullOrEmpty(botToken))
            throw new Exception("Please provide a bot token with environment variable `TELEGRAM_BOT_TOKEN`, or in the database.");

        TelegramBotClientOptions options = new(botToken)
        {
            RetryCount = 7,
        };
        TelegramBotClient bot = new(options, _httpClient);
        User me;

        while (true)
        {
            try
            {
                me = await bot.GetMe(cancellationToken);
                break;
            }
            catch (RequestException ex)
            {
                _logger.LogWarning(ex, "Failed to get bot info, retrying in 30 seconds");
                await Task.Delay(s_startupRetryInterval, cancellationToken);
            }
        }

        if (string.IsNullOrEmpty(me.Username))
            throw new Exception("Bot username is null or empty.");

        UpdateHandler updateHandler = new(me.Username, _logger, bot, _databaseOptions);

        BotCommand[] publicCommands = updateHandler.CreateBotCommands(includePrivateOnly: false);
        while (true)
        {
            try
            {
                await bot.SetMyCommands(publicCommands, cancellationToken: cancellationToken);
                LogRegisteredCommandsAllChats(publicCommands.Length);
                break;
            }
            catch (RequestException ex)
            {
                _logger.LogWarning(ex, "Failed to register commands for all chats, retrying in 30 seconds");
                await Task.Delay(s_startupRetryInterval, cancellationToken);
            }
        }

        BotCommand[] privateChatCommands = updateHandler.CreateBotCommands(includePrivateOnly: true);
        while (true)
        {
            try
            {
                await bot.SetMyCommands(privateChatCommands, BotCommandScope.AllPrivateChats(), cancellationToken: cancellationToken);
                LogRegisteredCommandsPrivateChats(privateChatCommands.Length);
                break;
            }
            catch (RequestException ex)
            {
                _logger.LogWarning(ex, "Failed to register commands for private chats, retrying in 30 seconds");
                await Task.Delay(s_startupRetryInterval, cancellationToken);
            }
        }

        LogStartedBot(me.Username, me.Id);

        Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _handleUpdatesTask = updateHandler.RunAsync(_updateReader, Cts.Token);

        return (bot, Cts);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered {CommandCount} bot commands for all chats")]
    private partial void LogRegisteredCommandsAllChats(int commandCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Registered {CommandCount} bot commands for private chats")]
    private partial void LogRegisteredCommandsPrivateChats(int commandCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Started Telegram bot: @{BotUsername} ({BotId})")]
    private partial void LogStartedBot(string botUsername, long botId);

    protected static readonly TimeSpan s_startupRetryInterval = TimeSpan.FromSeconds(30);

    public virtual async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Cts is null)
        {
            return;
        }

        try
        {
            Cts.Cancel();
        }
        finally
        {
            if (_handleUpdatesTask is not null)
            {
                await _handleUpdatesTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }
}
