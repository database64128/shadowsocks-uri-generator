using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class ScheduledAndWebhookLifecycleTests
{
    [Test]
    public async Task ScheduledUpdateRunnerLogsPerGroupFailureWithoutTriggeringGlobalRetry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Name = "broken-group", SsmBaseUri = "ftp://example.invalid" });
            db.Settings.Where(x => x.Id == 1).ExecuteUpdate(setters => setters
                .SetProperty(x => x.ServiceRunIntervalSecs, 900)
                .SetProperty(x => x.ServicePullFromServers, true)
                .SetProperty(x => x.ServiceDeployToServers, false));
            return Task.CompletedTask;
        });

        var settings = await store.GetSettingsAsync();
        var logger = new RecordingLogger();
        var succeeded = await ScheduledUpdateRunner.RunOnceAsync(settings, new GroupSyncDatabase(store.Options), logger);

        // Per-group endpoint failures are logged, but must not degrade the whole worker into a 30s retry loop.
        await Assert.That(succeeded).IsTrue();
        await Assert.That(logger.Errors.Any(x => x.Contains("broken-group", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task TelegramWebhookStartAsyncDoesNotBlockWhenTelegramIsUnreachable()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var transport = new FailingTelegramTransport();
        using var httpClient = new HttpClient(transport);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(store.Options);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(httpClient));
        services.AddSingleton<IOptionsMonitor<BotConfig>>(new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }));
        services.AddSingleton(Options.Create(new TelegramBotWebhookOptions
        {
            Url = "https://example.com/webhook",
            SecretToken = new string('s', 32),
        }));
        services.AddSingleton<TelegramBotWebhookService>();
        using var provider = services.BuildServiceProvider();
        var bot = provider.GetRequiredService<TelegramBotWebhookService>();

        // StartAsync must complete immediately rather than blocking Kestrel startup on Telegram retries.
        await bot.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await transport.FirstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await bot.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        // After StopAsync completes, the update channel must be closed so webhooks return 503 instead of silently dropping updates.
        await Assert.That(bot.UpdateWriter.TryWrite(new Update { Id = 42 })).IsFalse();
    }

    [Test]
    public async Task TelegramWebhookStopAsyncCompletesWriterAndDrainsQueuedUpdates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 2));
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 1, UserId = 1 });
            return Task.CompletedTask;
        });

        var transport = new SlowReplyTelegramTransport();
        using var httpClient = new HttpClient(transport);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(store.Options);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(httpClient));
        services.AddSingleton<IOptionsMonitor<BotConfig>>(new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }));
        services.AddSingleton(Options.Create(new TelegramBotWebhookOptions
        {
            Url = "https://example.com/webhook",
            SecretToken = new string('b', 32),
        }));
        services.AddSingleton<TelegramBotWebhookService>();
        using var provider = services.BuildServiceProvider();
        var bot = provider.GetRequiredService<TelegramBotWebhookService>();

        await bot.StartAsync(CancellationToken.None);
        await transport.WebhookRegistered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await bot.UpdateWriter.WriteAsync(new Update
        {
            Id = 10,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = 1, Type = ChatType.Private },
                From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Alice" },
                Text = "/group_create drained",
            },
        });
        await transport.SendMessageEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Begin graceful shutdown while an accepted update is still in flight.
        var stopTask = bot.StopAsync(CancellationToken.None);

        // Immediately after StopAsync starts, new updates must be rejected (causing 503 at the webhook endpoint).
        await Assert.That(bot.UpdateWriter.TryWrite(new Update { Id = 11 })).IsFalse();
        var endpoint = new TelegramWebhookEndpoint(
            new WebhookAuthentication(new string('b', 32)),
            bot.UpdateWriter,
            NullLogger.Instance);
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddTelegramWebhookJsonOptions().BuildServiceProvider(),
        };
        httpContext.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = new string('b', 32);
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{\"update_id\":12}"));
        var result = await endpoint.HandleAsync(httpContext, CancellationToken.None);
        await Assert.That(result).IsAssignableTo<IStatusCodeHttpResult>();
        await Assert.That(((IStatusCodeHttpResult)result).StatusCode).IsEqualTo(StatusCodes.Status503ServiceUnavailable);

        // Allow the in-flight reply to finish; StopAsync should complete after draining it.
        transport.ReleaseSendMessage.TrySetResult();
        await stopTask.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That((await store.FindGroupAsync("drained"))?.OwnerUserId).IsEqualTo(1);
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<string> Errors { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(formatter(state, exception));
        }
    }

    private sealed class FakeClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FailingTelegramTransport : HttpMessageHandler
    {
        public TaskCompletionSource FirstAttempt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            FirstAttempt.TrySetResult();
            throw new HttpRequestException("Simulated Telegram API outage");
        }
    }

    private sealed class SlowReplyTelegramTransport : HttpMessageHandler
    {
        public TaskCompletionSource WebhookRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SendMessageEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSendMessage { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string result;
            if (path.EndsWith("getMe", StringComparison.OrdinalIgnoreCase))
            {
                result = "{\"id\":123456,\"is_bot\":true,\"first_name\":\"Bot\",\"username\":\"examplebot\"}";
            }
            else if (path.EndsWith("setWebhook", StringComparison.OrdinalIgnoreCase))
            {
                result = "true";
                WebhookRegistered.TrySetResult();
            }
            else if (path.EndsWith("sendMessage", StringComparison.OrdinalIgnoreCase))
            {
                SendMessageEntered.TrySetResult();
                await ReleaseSendMessage.Task.WaitAsync(cancellationToken);
                result = "{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}";
            }
            else
            {
                result = "true";
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"{{\"ok\":true,\"result\":{result}}}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
