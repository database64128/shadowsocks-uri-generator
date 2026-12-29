using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;

public sealed partial class LongPollingBotService(
    ILogger<LongPollingBotService> logger,
    IOptionsMonitor<BotConfig> botConfigOptions,
    IHttpClientFactory httpClientFactory,
    DbContextOptions<StorageContext> databaseOptions) : BotService(logger, () => httpClientFactory.CreateClient(HttpClientName), databaseOptions, botConfigOptions)
{
    private Task? _startupTask;
    private Task? _pollUpdatesTask;

    public static IHttpClientBuilder ConfigureHttpClient(IHttpClientBuilder builder) =>
        builder
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Fail fast on missing bot token before signaling systemd READY=1.
        _ = ResolveBotToken();

        CancellationTokenSource cts = BeginLifecycle();
        // Run Telegram API initialization asynchronously so transient outages do not trigger systemd startup timeouts.
        _startupTask = RunStartupAsync(cts.Token);
        return Task.CompletedTask;
    }

    private async Task RunStartupAsync(CancellationToken stoppingToken)
    {
        try
        {
            (TelegramBotClient bot, UpdateHandler updateHandler) = await InitializeBotAsync(stoppingToken);

            // Disable webhook before polling updates.
            while (true)
            {
                try
                {
                    await bot.SetWebhook("", cancellationToken: stoppingToken);
                    break;
                }
                catch (RequestException ex)
                {
                    logger.LogWarning(ex, "Failed to disable webhook, retrying in 30 seconds");
                    await Task.Delay(s_startupRetryInterval, stoppingToken);
                }
            }

            if (stoppingToken.IsCancellationRequested)
                return;

            StartHandlingUpdates(updateHandler);
            _pollUpdatesTask = PollUpdatesAsync(bot, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            UpdateWriter.TryComplete();
            logger.LogError(ex, "Telegram long-polling bot startup failed.");
        }
    }

    private async Task PollUpdatesAsync(ITelegramBotClient botClient, CancellationToken cancellationToken = default)
    {
        int? offset = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                Update[] updates = await botClient.GetUpdates(offset, timeout: 30, allowedUpdates: [UpdateType.Message], cancellationToken: cancellationToken);

                if (updates.Length > 0)
                {
                    offset = updates[^1].Id + 1;

                    foreach (Update update in updates)
                    {
                        await UpdateWriter.WriteAsync(update, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                return;
            }
            catch (Exception ex)
            {
                LogFailedToGetUpdates(ex);

                try
                {
                    await Task.Delay(s_getUpdatesRetryInterval, cancellationToken);
                }
                catch (TaskCanceledException)
                {
                    return;
                }
            }
        }
    }

    private static readonly TimeSpan s_getUpdatesRetryInterval = TimeSpan.FromSeconds(5);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to get updates")]
    private partial void LogFailedToGetUpdates(Exception ex);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        UpdateWriter.TryComplete();
        var lifecycleCts = Cts;
        lifecycleCts?.Cancel();

        var startupTask = _startupTask;
        try
        {
            if (startupTask is not null)
            {
                await startupTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            var pollUpdatesTask = _pollUpdatesTask;
            if (pollUpdatesTask is not null)
            {
                await pollUpdatesTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            _startupTask = null;
            _pollUpdatesTask = null;
            await base.StopAsync(cancellationToken);
        }
    }
}
