using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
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
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Users.UserDict.Add("alice", new ShadowsocksUriGenerator.Data.User { Uuid = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new ShadowsocksUriGenerator.Data.User { Uuid = "bob-id" });
            snapshot.Bot = new BotData { ChatAssociations = { [1] = "alice-id", [2] = "bob-id" } };
            return Task.FromResult(true);
        });
        var replies = new ReplyHandler();
        using var http = new HttpClient(replies);
        var logger = new RecordingLogger();
        var handler = new UpdateHandler("examplebot", logger, new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http), store);
        async Task Run(params (long user, ChatType chat, string text)[] commands)
        {
            var updates = Channel.CreateUnbounded<Update>();
            foreach (var (user, chat, text) in commands)
                updates.Writer.TryWrite(new Update { Message = new Message { Id = 1, Chat = new Chat { Id = chat == ChatType.Private ? user : -10, Type = chat }, From = new Telegram.Bot.Types.User { Id = user, FirstName = "Test" }, Text = text } });
            updates.Writer.Complete();
            await handler.RunAsync(updates.Reader);
        }
        var tokens = new ManagementTokenStore(store);
        var (_, hash) = ManagementToken.Generate();
        await Run((1, ChatType.Group, "/token_add shared " + hash),
                  (1, ChatType.Private, "/token_add shared " + hash),
                  (1, ChatType.Private, "/get_credentials"));
        await Assert.That(replies.Texts[0]).IsEqualTo("This command must be used in a private chat.");
        await Assert.That(replies.Texts[1]).Contains("verify");
        await Assert.That(replies.Texts[2]).Contains("link");
        await Assert.That(await tokens.SetTelegramApprovalAsync(1, "alice", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.SetTelegramApprovalAsync(2, "bob", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Run((1, ChatType.Private, "/token_generate novice"),
                  (1, ChatType.Private, "/token_add shared " + hash.ToUpperInvariant()),
                  (1, ChatType.Private, "/token_generate novice confirm"),
                  (2, ChatType.Private, "/token_revoke shared"),
                  (1, ChatType.Private, "/token_list"));
        await Assert.That(replies.Texts[3]).Contains("not end-to-end encrypted");
        await Assert.That(replies.Texts[4]).IsEqualTo("Done.");
        var generated = replies.Texts[5].Split('\n')[0]["Management token (shown once): ".Length..];
        var generatedHash = ManagementToken.HashBearer(generated);
        await Assert.That(generatedHash).IsNotNull();
        await Assert.That((await tokens.ExecuteAuthorizedAsync(generatedHash!, (_, user, _) => Task.FromResult((user, false)))).Value).IsEqualTo("alice");
        await Assert.That(replies.Texts[6]).IsEqualTo("Token not found.");
        await Assert.That(replies.Texts[7]).Contains("novice");
        await Assert.That(replies.Texts[7]).Contains("shared");
        replies.FailTokenDelivery = true;
        await Run((1, ChatType.Private, "/token_generate lost confirm"));
        await Assert.That(replies.FailedToken).IsNotNull();
        await Assert.That(replies.Texts[^1]).Contains("outcome is uncertain");
        await Run((1, ChatType.Private, "/token_revoke novice"), (1, ChatType.Private, "/token_revoke shared"), (1, ChatType.Private, "/token_revoke lost"));
        await Assert.That((await tokens.ExecuteAuthorizedAsync(generatedHash!, (_, _, _) => Task.FromResult((true, false)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        var logs = string.Join("\n", logger.Messages);
        await Assert.That(logs.Contains(hash, StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(logs.Contains(generated, StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains(replies.FailedToken!, StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs).Contains("Sensitive command failed");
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
            if (FailTokenDelivery && text.StartsWith("Management token (shown once): ", StringComparison.Ordinal))
            {
                FailTokenDelivery = false;
                FailedToken = text.Split('\n')[0]["Management token (shown once): ".Length..];
                throw new InvalidOperationException("Delivery failed: " + FailedToken);
            }
            Texts.Add(text);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json") };
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
