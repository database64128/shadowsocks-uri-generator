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
    DbContextOptions<StorageContext> databaseOptions) : BotService(logger, httpClientFactory.CreateClient(), databaseOptions, botConfigOptions)
{
    private Task? _pollUpdatesTask;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        (TelegramBotClient bot, UpdateHandler updateHandler) = await InitializeBotAsync(cancellationToken);

        // Disable webhook.
        while (true)
        {
            try
            {
                await bot.SetWebhook("", cancellationToken: cancellationToken);
                break;
            }
            catch (RequestException ex)
            {
                logger.LogWarning(ex, "Failed to disable webhook, retrying in 30 seconds");
                await Task.Delay(s_startupRetryInterval, cancellationToken);
            }
        }

        CancellationTokenSource cts = BeginLifecycle();
        StartHandlingUpdates(updateHandler);
        _pollUpdatesTask = PollUpdatesAsync(bot, cts.Token);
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
        if (Cts is null)
        {
            return;
        }

        var pollUpdatesTask = _pollUpdatesTask;
        try
        {
            Cts.Cancel();
            if (pollUpdatesTask is not null)
            {
                await pollUpdatesTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            _pollUpdatesTask = null;
            await base.StopAsync(cancellationToken);
        }
    }
}
