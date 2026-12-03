using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class SqliteTelegramCommandTests
{
    [Test]
    public async Task BotLookupDistinguishesCaseSensitiveDeliverySecrets()
    {
        var users = new Users();
        users.UserDict.Add("alice", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "secretA" });
        users.UserDict.Add("bob", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "secreta" });

        await Assert.That(DataHelper.TryLocateUserFromUuid("secretA", users, out var alice)).IsTrue();
        await Assert.That(alice!.Value.Key).IsEqualTo("alice");
        await Assert.That(DataHelper.TryLocateUserFromUuid("secreta", users, out var bob)).IsTrue();
        await Assert.That(bob!.Value.Key).IsEqualTo("bob");
        await Assert.That(DataHelper.TryLocateUserFromUuid("SECRETA", users, out _)).IsFalse();
    }

    [Test]
    public async Task PrivateCommandsUseCurrentDatabaseAssociationsAndEnforceOwnership()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.UserDict.Add("alice", new ShadowsocksUriGenerator.Data.User { Uuid = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new ShadowsocksUriGenerator.Data.User { Uuid = "bob-id" });
            await store.SaveAsync(snapshot);
        }
        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, ChatType chatType, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = chatType == ChatType.Private ? sender : -10, Type = chatType }, From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" }, Text = text },
        });
        Add(1, ChatType.Group, "/link token");
        Add(1, ChatType.Private, "/create_group {\"group\":\"alpha\"}");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        var telegram = new TelegramStore(store);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkByUserIdAsync(2, 2)).IsEqualTo(TelegramAssociationResult.Success);
        updates = Channel.CreateUnbounded<Update>();
        Add(1, ChatType.Private, "/create_group {\"group\":\"alpha\"}");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        var tokens = new ManagementTokenStore(store);
        await Assert.That(await tokens.SetTelegramApprovalAsync(1, "alice", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.SetTelegramApprovalAsync(2, "bob", true)).IsEqualTo(ManagementTokenStatus.Success);
        updates = Channel.CreateUnbounded<Update>();
        Add(1, ChatType.Private, "/create_group {\"group\":\"alpha\"}");
        Add(2, ChatType.Private, "/delete_group {\"group\":\"alpha\"}");
        Add(1, ChatType.Private, "/create_node {\"group\":\"alpha\",\"node\":\"n\",\"details\":{\"host\":\"example.com\",\"port\":8388,\"tags\":[],\"identityPsks\":[]}}");
        Add(1, ChatType.Private, "/rename_node {\"group\":\"alpha\",\"node\":\"n\",\"name\":\"n2\"}");
        Add(1, ChatType.Private, "/unlink");
        Add(1, ChatType.Private, "/delete_group {\"group\":\"alpha\"}");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        await Assert.That(responses.Replies).IsEquivalentTo(["This command must be used in a private chat.", "Link your account first.", "Ask the administrator to verify your Telegram association first.", "Done.", "You do not own this resource.", "Done.", "Done.", "Your account is unlinked.", "Link your account first."]);
        using var result = await store.LoadAsync();
        await Assert.That(result.Nodes.Groups["alpha"].NodeDict["n2"].Host).IsEqualTo("example.com");
        await Assert.That(result.Bot!.ChatAssociations.ContainsKey(1)).IsFalse();
        await Assert.That(result.Bot.ChatAssociations[2]).IsEqualTo(2);
    }

    private sealed class ReplyHandler : HttpMessageHandler
    {
        public List<string> Replies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Replies.Add(json.RootElement.GetProperty("text").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
