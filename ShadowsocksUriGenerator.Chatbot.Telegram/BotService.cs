using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Storage;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;

namespace ShadowsocksUriGenerator.Chatbot.Telegram;

public abstract partial class BotService : IHostedService
{
    public const string HttpClientName = "TelegramBot";

    private readonly ILogger<BotService> _logger;
    private readonly Func<HttpClient> _createHttpClient;
    private readonly DbContextOptions<StorageContext> _databaseOptions;
    private readonly IOptionsMonitor<BotConfig> _botConfigOptions;
    private readonly ChannelReader<Update> _updateReader;

    public BotService(
        ILogger<BotService> logger,
        Func<HttpClient> createHttpClient,
        DbContextOptions<StorageContext> databaseOptions,
        IOptionsMonitor<BotConfig> botConfigOptions)
    {
        ArgumentNullException.ThrowIfNull(createHttpClient);
        _logger = logger;
        _createHttpClient = createHttpClient;
        _databaseOptions = databaseOptions;
        _botConfigOptions = botConfigOptions;
        Channel<Update> updateChannel = Channel.CreateBounded<Update>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
        });
        _updateReader = updateChannel.Reader;
        UpdateWriter = updateChannel.Writer;
    }

    public ChannelWriter<Update> UpdateWriter { get; }

    protected CancellationTokenSource? Cts { get; private set; }
    private CancellationTokenSource? _drainCts;
    private Task? _handleUpdatesTask;

    public virtual Task StartAsync(CancellationToken cancellationToken) => StartBotAsync(cancellationToken);

    public static string ValidateBotToken(string? botToken)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new InvalidOperationException("Please provide a bot token in TelegramBot:BotToken configuration (or environment variable 'TelegramBot__BotToken').");
        return botToken;
    }

    protected string ResolveBotToken() => ValidateBotToken(_botConfigOptions.CurrentValue.BotToken);

    protected async Task<(TelegramBotClient Bot, UpdateHandler Handler)> InitializeBotAsync(CancellationToken cancellationToken = default)
    {
        var botToken = ResolveBotToken();

        TelegramBotClientOptions options = new(botToken)
        {
            RetryCount = 7,
        };
        HttpClient httpClient = _createHttpClient();
        TelegramBotClient bot = new(options, httpClient);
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

        UpdateHandler updateHandler = new(me.Username, _logger, bot, _databaseOptions, _botConfigOptions);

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

        return (bot, updateHandler);
    }

    protected CancellationTokenSource BeginLifecycle()
    {
        Cts ??= new CancellationTokenSource();
        return Cts;
    }

    protected void StartHandlingUpdates(UpdateHandler updateHandler)
    {
        _drainCts = new CancellationTokenSource();
        _handleUpdatesTask = updateHandler.RunAsync(_updateReader, _drainCts.Token);
    }

    protected async Task<(TelegramBotClient, CancellationTokenSource)> StartBotAsync(CancellationToken cancellationToken = default)
    {
        var (bot, updateHandler) = await InitializeBotAsync(cancellationToken);
        var cts = BeginLifecycle();
        StartHandlingUpdates(updateHandler);
        return (bot, cts);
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
        // Reject new updates immediately so webhook callers receive 503 instead of 200 OK during shutdown.
        UpdateWriter.TryComplete();

        var lifecycleCts = Cts;
        var drainCts = _drainCts;
        var handleUpdatesTask = _handleUpdatesTask;

        try
        {
            lifecycleCts?.Cancel();

            if (handleUpdatesTask is not null)
            {
                using var stopRegistration = drainCts is not null && cancellationToken.CanBeCanceled
                    ? cancellationToken.Register(static state => ((CancellationTokenSource)state!).Cancel(), drainCts)
                    : default;
                await handleUpdatesTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            if (drainCts is not null)
            {
                try
                {
                    drainCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
                drainCts.Dispose();
                _drainCts = null;
            }
            if (lifecycleCts is not null)
            {
                lifecycleCts.Dispose();
                Cts = null;
            }
            _handleUpdatesTask = null;
        }
    }
}
