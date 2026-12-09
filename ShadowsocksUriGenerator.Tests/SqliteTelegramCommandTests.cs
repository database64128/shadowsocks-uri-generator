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
    public async Task ListCommandsUseDirectVisibilityAndDropLegacyCounts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.AddUser("alice");
            snapshot.Users.AddUser("bob");
            snapshot.Nodes.AddGroup("shared", (int?)null);
            snapshot.Nodes.Groups["shared"].IsPublic = true;
            snapshot.Nodes.AddGroup("aliceTeam", snapshot.Users.UserDict["alice"].Id);
            snapshot.Nodes.AddGroup("bobTeam", snapshot.Users.UserDict["bob"].Id);
            snapshot.Users.AddUserToGroup("alice", "aliceTeam");
            snapshot.Users.AddUserToGroup("bob", "bobTeam");
            snapshot.Bot = new BotData { UsersCanSeeAllUsers = true };
            await store.SaveAsync(snapshot);
        }

        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Test" }, Text = text },
        });
        Add("/list_groups");
        Add("/list_users");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(2);
        await Assert.That(responses.Replies[0]).Contains("shared");
        await Assert.That(responses.Replies[0]).Contains("aliceTeam");
        await Assert.That(responses.Replies[0]).Contains("Type: *public*");
        await Assert.That(responses.Replies[0]).Contains("Owner: alice");
        await Assert.That(responses.Replies[0]).DoesNotContain("bobTeam");
        await Assert.That(responses.Replies[0]).DoesNotContain("Nodes:");
        await Assert.That(responses.Replies[1]).Contains("Users: 2");
        await Assert.That(responses.Replies[1]).Contains("alice");
        await Assert.That(responses.Replies[1]).Contains("bob");
        await Assert.That(responses.Replies[1]).DoesNotContain("Associated Groups");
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
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, ChatType chatType, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = chatType == ChatType.Private ? sender : -10, Type = chatType }, From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" }, Text = text },
        });
        Add(1, ChatType.Group, "/link token");
        Add(1, ChatType.Private, "/group_create \"My group\"");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkByUserIdAsync(2, 2)).IsEqualTo(TelegramAssociationResult.Success);
        updates = Channel.CreateUnbounded<Update>();
        Add(1, ChatType.Private, "/group_create \"My group\"");
        Add(2, ChatType.Private, "/group_delete \"My group\"");
        Add(1, ChatType.Private, "/node_create \"My group\" n host=example.com port=8388 tags=tag1,tag2 ipsks=psk1");
        Add(1, ChatType.Private, "/node_update \"My group\" n port=8390 deactivated=true");
        Add(1, ChatType.Private, "/node_rename \"My group\" n n2");
        Add(1, ChatType.Private, "/ssmv1_set \"My group\" https://ssm.example.com/ method=2022-blake3-aes-256-gcm");
        Add(1, ChatType.Private, "/ssmv1_set \"My group\" method=2022-blake3-aes-128-gcm");
        Add(1, ChatType.Private, "/ssmv1_get \"My group\"");
        Add(1, ChatType.Private, "/ssmv1_remove \"My group\"");
        Add(1, ChatType.Private, "/unlink");
        Add(1, ChatType.Private, "/group_delete \"My group\"");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        await Assert.That(responses.Replies.Count).IsEqualTo(13);
        await Assert.That(responses.Replies[0]).Contains("private chat");
        await Assert.That(responses.Replies[1]).Contains("Link your Telegram account");
        await Assert.That(responses.Replies[2]).Contains("Group created");
        await Assert.That(responses.Replies[3]).Contains("do not own");
        await Assert.That(responses.Replies[4]).Contains("Node created");
        await Assert.That(responses.Replies[5]).Contains("Node updated");
        await Assert.That(responses.Replies[5]).Contains("8390");
        await Assert.That(responses.Replies[5]).Contains("🛑");
        await Assert.That(responses.Replies[6]).Contains("Node renamed");
        await Assert.That(responses.Replies[7]).Contains("SSMv1 server saved");
        await Assert.That(responses.Replies[8]).Contains("2022-blake3-aes-128-gcm");
        await Assert.That(responses.Replies[8]).Contains("ssm.example.com");
        await Assert.That(responses.Replies[9]).Contains("ssm.example.com");
        await Assert.That(responses.Replies[9]).Contains("2022-blake3-aes-128-gcm");
        await Assert.That(responses.Replies[10]).Contains("SSMv1 server removed");
        await Assert.That(responses.Replies[11]).Contains("unlinked");
        await Assert.That(responses.Replies[12]).Contains("Link your Telegram account");
        using var result = await store.LoadAsync();
        var node = result.Nodes.Groups["My group"].NodeDict["n2"];
        await Assert.That(node.Host).IsEqualTo("example.com");
        await Assert.That(node.Port).IsEqualTo(8390);
        await Assert.That(node.Deactivated).IsTrue();
        await Assert.That(node.Tags.Count).IsEqualTo(2);
        await Assert.That(node.IdentityPSKs.Count).IsEqualTo(1);
        await Assert.That(result.Nodes.Groups["My group"].SSMv1Server).IsNull();
        await Assert.That(result.Bot!.ChatAssociations.ContainsKey(1)).IsFalse();
        await Assert.That(result.Bot.ChatAssociations[2]).IsEqualTo(2);
    }

    [Test]
    public async Task PrivateCommandsPreserveLiteralQuotesInGroupNames()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        const string oldGroupName = "Blue\"Desk";
        const string newGroupName = "New \"Desk\"";
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.AddUser("alice");
            var ownerId = snapshot.Users.UserDict["alice"].Id;
            snapshot.Nodes.AddGroup(oldGroupName, ownerId);
            snapshot.Nodes.AddGroup("BlueDesk", ownerId);
            await store.SaveAsync(snapshot);
            await Assert.That(await new TelegramStore(store.Options).LinkByUserIdAsync(1, ownerId)).IsEqualTo(TelegramAssociationResult.Success);
        }

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Test" }, Text = text },
        });
        Add("/group_rename \"Blue\"\"Desk\" \"New \"\"Desk\"\"\"");
        Add("/list_group_members \"New \"\"Desk\"\"\"");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(2);
        await Assert.That(responses.Replies[0]).Contains(newGroupName);
        await Assert.That(responses.Replies[1]).Contains("Group:");
        using var result = await store.LoadAsync();
        await Assert.That(result.Nodes.Groups.ContainsKey(oldGroupName)).IsFalse();
        await Assert.That(result.Nodes.Groups.ContainsKey(newGroupName)).IsTrue();
        await Assert.That(result.Nodes.Groups.ContainsKey("BlueDesk")).IsTrue();
    }

    [Test]
    public async Task PrivateCommandsManageGroupVisibilityMembersAndOwnedSync()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.UserDict.Add("alice", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "bob-id" });
            await store.SaveAsync(snapshot);
        }
        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkByUserIdAsync(2, 2)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = sender, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" }, Text = text },
        });
        Add(1, "/group_create public");
        Add(1, "/group_type_set public public");
        Add(1, "/list_group_members public");
        Add(1, "/group_member_add public bob");
        Add(1, "/group_type_set public private");
        Add(1, "/group_member_add public bob");
        Add(1, "/group_member_remove public bob");
        Add(1, "/group_pull");
        Add(1, "/group_deploy public");
        Add(2, "/group_pull public");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(10);
        await Assert.That(responses.Replies[0]).Contains("Group created");
        await Assert.That(responses.Replies[1]).Contains("Type: *public*");
        await Assert.That(responses.Replies[2]).Contains("Type: *public*");
        await Assert.That(responses.Replies[2]).Contains("bob");
        await Assert.That(responses.Replies[3]).Contains("Public groups already include every user");
        await Assert.That(responses.Replies[4]).Contains("Type: *private*");
        await Assert.That(responses.Replies[5]).Contains("Group members updated");
        await Assert.That(responses.Replies[6]).Contains("Group members updated");
        await Assert.That(responses.Replies[7]).Contains("Pull completed");
        await Assert.That(responses.Replies[7]).Contains("public");
        await Assert.That(responses.Replies[8]).Contains("Deploy completed");
        await Assert.That(responses.Replies[9]).Contains("do not own");

        using var result = await store.LoadAsync();
        await Assert.That(result.Nodes.Groups["public"].IsPublic).IsFalse();
        await Assert.That(result.Users.UserDict["bob"].Memberships.ContainsKey("public")).IsFalse();
    }

    [Test]
    public async Task PrivateCommandsManageGroupMemberCredentials()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using (var snapshot = await store.LoadAsync())
        {
            snapshot.Users.UserDict.Add("alice", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new ShadowsocksUriGenerator.Data.User { DeliverySecret = "bob-id" });
            await store.SaveAsync(snapshot);
        }
        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = sender, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" }, Text = text },
        });
        Add(1, "/group_create team");
        Add(1, "/group_credential_set team bob aes-256-gcm botpassword");
        Add(1, "/group_credentials team");
        Add(1, "/group_generate_credentials team aes-128-gcm bob --force");
        Add(1, "/group_list_user_psks team");
        Add(1, "/group_credential_remove team bob");
        Add(1, "/group_credentials team");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(7);
        await Assert.That(responses.Replies[0]).Contains("Group created");
        await Assert.That(responses.Replies[1]).Contains("Credential saved");
        await Assert.That(responses.Replies[1]).Contains("botpassword");
        await Assert.That(responses.Replies[2]).Contains("Group credentials");
        await Assert.That(responses.Replies[2]).Contains("bob");
        await Assert.That(responses.Replies[2]).Contains("botpassword");
        await Assert.That(responses.Replies[3]).Contains("Credentials generated");
        await Assert.That(responses.Replies[4]).Contains("User PSKs");
        await Assert.That(responses.Replies[4]).Contains("bob");
        await Assert.That(responses.Replies[5]).Contains("Credential removed");
        await Assert.That(responses.Replies[6]).Contains("No member credentials");

        using var result = await store.LoadAsync();
        await Assert.That(result.Users.UserDict["bob"].Memberships["team"].HasCredential).IsFalse();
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
