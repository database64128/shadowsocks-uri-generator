using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Text;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class WebhookBotTests
{
    [Test]
    public async Task HostedBotLoadsDatabaseConfigurationAndProcessesUpdates()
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
        var transport = new FakeTelegramTransport();
        using var httpClient = new HttpClient(transport);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(store.Options);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(httpClient));
        services.AddSingleton<IOptionsMonitor<BotConfig>>(new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }));
        services.AddSingleton(Options.Create(new TelegramBotWebhookOptions { Url = "https://example.com/webhook", SecretToken = new string('a', 32) }));
        services.AddSingleton<TelegramBotWebhookService>();
        using var provider = services.BuildServiceProvider();
        var bot = provider.GetRequiredService<TelegramBotWebhookService>();
        await bot.StartAsync(CancellationToken.None);
        try
        {
            await bot.UpdateWriter.WriteAsync(new Update
            {
                Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Alice" }, Text = "/group_create alpha" },
            });
            await transport.Replied.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(1);
            await Assert.That(transport.Commands).Contains("group_create");
            await Assert.That(transport.Webhook).Contains(new string('a', 32));
        }
        finally
        {
            await bot.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task PollingBotUsesDatabaseConfigurationAndAssociations()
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
        var transport = new FakeTelegramTransport();
        using var httpClient = new HttpClient(transport);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(store.Options);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(httpClient));
        services.AddSingleton<IOptionsMonitor<BotConfig>>(new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }));
        services.AddSingleton<LongPollingBotService>();
        using var provider = services.BuildServiceProvider();
        var bot = provider.GetRequiredService<LongPollingBotService>();
        await bot.StartAsync(CancellationToken.None);
        try
        {
            await bot.UpdateWriter.WriteAsync(new Update
            {
                Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Alice" }, Text = "/group_create polling" },
            });
            await transport.Replied.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That((await store.FindGroupAsync("polling"))!.OwnerUserId).IsEqualTo(1);
            await Assert.That(transport.Commands).Contains("group_create");
        }
        finally
        {
            await bot.StopAsync(CancellationToken.None);
        }
    }

    private sealed class FakeClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class FakeTelegramTransport : HttpMessageHandler
    {
        public TaskCompletionSource Replied { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Commands { get; private set; } = "";
        public string Webhook { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            string result;
            if (path.EndsWith("getUpdates", StringComparison.OrdinalIgnoreCase))
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            if (path.EndsWith("getMe", StringComparison.OrdinalIgnoreCase))
                result = "{\"id\":123456,\"is_bot\":true,\"first_name\":\"Bot\",\"username\":\"examplebot\"}";
            else if (path.EndsWith("sendMessage", StringComparison.OrdinalIgnoreCase))
            {
                result = "{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}";
                Replied.TrySetResult();
            }
            else
            {
                if (path.EndsWith("setMyCommands", StringComparison.OrdinalIgnoreCase)) Commands += body;
                if (path.EndsWith("setWebhook", StringComparison.OrdinalIgnoreCase)) Webhook = body;
                result = "true";
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ok\":true,\"result\":{result}}}", Encoding.UTF8, "application/json") };
        }
    }
}
