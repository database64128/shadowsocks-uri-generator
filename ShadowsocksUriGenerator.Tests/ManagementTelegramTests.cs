using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementTelegramTests
{
    [Test]
    public async Task TokenOperationsRequirePrivateVerifiedAssociationAndNeverLogSecrets()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 3));
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = "token" });
            db.BotAssociations.AddRange(
                new BotAssociationRecord { TelegramUserId = 1, UserId = 1 },
                new BotAssociationRecord { TelegramUserId = 2, UserId = 2 });
            return Task.CompletedTask;
        });
        var replies = new ReplyHandler();
        using var http = new HttpClient(replies);
        var logger = new RecordingLogger();
        var handler = new UpdateHandler("examplebot", logger, new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http), store.Options);
        async Task Run(params (long user, ChatType chat, string text)[] commands)
        {
            var updates = Channel.CreateUnbounded<Update>();
            foreach (var (user, chat, text) in commands)
                updates.Writer.TryWrite(new Update { Message = new Message { Id = 1, Chat = new Chat { Id = chat == ChatType.Private ? user : -10, Type = chat }, From = new Telegram.Bot.Types.User { Id = user, FirstName = "Test" }, Text = text } });
            updates.Writer.Complete();
            await handler.RunAsync(updates.Reader);
        }
        var tokens = new ManagementTokenStore(store.Options);
        var (_, hash) = ManagementToken.Generate();
        var otherHash = new string('c', 64);
        await Run((1, ChatType.Group, "/token_add shared " + hash),
                  (1, ChatType.Private, "/token_add shared " + hash),
                  (1, ChatType.Private, "/get_credentials"));
        await Assert.That(replies.Texts[0]).IsEqualTo("This command must be used in a private chat.");
        await Assert.That(replies.Texts[1]).IsEqualTo("Done.");
        await Assert.That(replies.Texts[2]).DoesNotContain("link");
        await Run((1, ChatType.Private, "/token_generate novice"),
                  (1, ChatType.Private, "/token_add other " + otherHash),
                  (1, ChatType.Private, "/token_generate novice confirm"),
                  (2, ChatType.Private, "/token_revoke shared"),
                  (1, ChatType.Private, "/token_list"));
        await Assert.That(replies.Texts[3]).Contains("not end-to-end encrypted");
        await Assert.That(replies.Texts[3]).Contains("/token_add <name> <sha256>");
        await Assert.That(replies.Texts[4]).IsEqualTo("Done.");
        var generated = ExtractMarkdownCodeBlock(replies.Texts[5]);
        var generatedHash = ManagementToken.HashBearer(generated);
        await Assert.That(generatedHash).IsNotNull();
        await Assert.That((await tokens.ReadAuthorizedAsync(generatedHash!)).Value).IsEqualTo("alice");
        await Assert.That(replies.Texts[6]).IsEqualTo("Token not found.");
        await Assert.That(replies.Texts[7]).Contains("novice");
        await Assert.That(replies.Texts[7]).Contains("shared");
        replies.FailTokenDelivery = true;
        await Run((1, ChatType.Private, "/token_generate lost confirm"));
        await Assert.That(replies.FailedToken).IsNotNull();
        await Assert.That(replies.Texts[^1]).Contains("outcome is uncertain");
        await Run((1, ChatType.Private, "/token_revoke novice"), (1, ChatType.Private, "/token_revoke shared"), (1, ChatType.Private, "/token_revoke lost"));
        await Assert.That((await tokens.ReadAuthorizedAsync(generatedHash!)).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        var logs = string.Join("\n", logger.Messages);
        await Assert.That(logs.Contains(hash, StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(logs.Contains(generated, StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains(replies.FailedToken!, StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs).Contains("Sensitive command /token_generate failed");
    }

    private sealed class ReplyHandler : HttpMessageHandler
    {
        public List<string> Texts { get; } = [];
        public bool FailTokenDelivery { get; set; }
        public string? FailedToken { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var text = json.RootElement.GetProperty("text").GetString()!;
            if (FailTokenDelivery && text.Contains("Management token", StringComparison.Ordinal))
            {
                FailTokenDelivery = false;
                FailedToken = ExtractMarkdownCodeBlock(text);
                throw new InvalidOperationException("Delivery failed: " + FailedToken);
            }
            Texts.Add(text);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json") };
        }
    }

    private static string ExtractMarkdownCodeBlock(string text)
    {
        string firstLine = text.Split('\n')[0];
        int end = firstLine.LastIndexOf('`');
        int start = end > 0 ? firstLine.LastIndexOf('`', end - 1) : -1;
        if (start < 0 || end <= start)
            throw new InvalidOperationException("Expected a MarkdownV2 code span in the reply.");
        return firstLine[(start + 1)..end];
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
