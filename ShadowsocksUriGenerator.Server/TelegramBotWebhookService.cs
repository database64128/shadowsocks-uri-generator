using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Storage;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Server;

internal sealed partial class TelegramBotWebhookService(
    ILogger<TelegramBotWebhookService> logger,
    IOptions<TelegramBotWebhookOptions> options,
    IOptionsMonitor<BotConfig> botConfigOptions,
    IHttpClientFactory httpClientFactory,
    DbContextOptions<StorageContext> databaseOptions) : BotService(logger, () => httpClientFactory.CreateClient(HttpClientName), databaseOptions, botConfigOptions)
{
    private readonly TelegramBotWebhookOptions _options = options.Value;
    private Task? _startupTask;

    internal static IHttpClientBuilder ConfigureHttpClient(IHttpClientBuilder builder) =>
        builder
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.Url))
        {
            return Task.CompletedTask;
        }

        // Fail fast when the webhook is enabled without a configured bot token.
        _ = ResolveBotToken();

        var lifecycleCts = BeginLifecycle();
        // Run Telegram API initialization asynchronously so transient Telegram outages never block Kestrel startup.
        _startupTask = RunStartupAsync(_options.Url, lifecycleCts.Token);
        return Task.CompletedTask;
    }

    private async Task RunStartupAsync(string webhookUrl, CancellationToken stoppingToken)
    {
        try
        {
            var (bot, updateHandler) = await InitializeBotAsync(stoppingToken);

            // Enable webhook before draining queued updates.
            while (true)
            {
                try
                {
                    await bot.SetWebhook(
                        webhookUrl,
                        allowedUpdates: [UpdateType.Message],
                        secretToken: _options.SecretToken,
                        cancellationToken: stoppingToken);
                    break;
                }
                catch (RequestException ex)
                {
                    logger.LogWarning(ex, "Failed to enable webhook, retrying in 30 seconds");
                    await Task.Delay(s_startupRetryInterval, stoppingToken);
                }
            }

            if (stoppingToken.IsCancellationRequested)
                return;

            StartHandlingUpdates(updateHandler);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            UpdateWriter.TryComplete();
            logger.LogError(ex, "Telegram webhook bot startup failed.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        UpdateWriter.TryComplete();
        var lifecycleCts = Cts;
        lifecycleCts?.Cancel();

        var startupTask = _startupTask;
        if (startupTask is not null)
        {
            await startupTask.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _startupTask = null;
        }

        await base.StopAsync(cancellationToken);
    }
}
