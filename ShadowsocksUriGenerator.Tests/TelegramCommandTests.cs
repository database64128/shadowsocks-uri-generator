using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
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

public class TelegramCommandTests
{
    [Test]
    public async Task BotLookupDistinguishesCaseSensitiveDeliverySecrets()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "secretA" },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "secreta" });
            return Task.CompletedTask;
        });
        var database = new OnlineConfigDatabase(store.Options);
        await Assert.That((await database.LookupAsync("secretA", [], [], [], [])).UserName).IsEqualTo("alice");
        await Assert.That((await database.LookupAsync("secreta", [], [], [], [])).UserName).IsEqualTo("bob");
        await Assert.That((await database.LookupAsync("SECRETA", [], [], [], [])).Status).IsEqualTo(OnlineConfigLookupStatus.UserNotFound);
    }

    [Test]
    public async Task ListCommandsUseDirectVisibilityAndDropLegacyCounts()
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
            db.Groups.AddRange(
                new GroupRecord { Id = 1, Name = "shared", IsPublic = true },
                new GroupRecord { Id = 2, Name = "aliceTeam", OwnerUserId = 1 },
                new GroupRecord { Id = 3, Name = "bobTeam", OwnerUserId = 2 });
            db.Memberships.AddRange(
                new MembershipRecord { UserId = 1, GroupId = 2, RemoteUserName = "alice" },
                new MembershipRecord { UserId = 2, GroupId = 3, RemoteUserName = "bob" });
            return Task.CompletedTask;
        });

        var telegram = new TelegramStore(store.Options);
        await Assert.That(await telegram.LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options, new BotConfig { UsersCanSeeAllUsers = true });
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
        await Assert.That(responses.Replies[0]).DoesNotContain("bobTeam");
        await Assert.That(responses.Replies[0]).DoesNotContain("Nodes:");
        await Assert.That(responses.Replies[1]).Contains("Users: 2");
        await Assert.That(responses.Replies[1]).Contains("alice");
        await Assert.That(responses.Replies[1]).Contains("bob");
        await Assert.That(responses.Replies[1]).DoesNotContain("Associated Groups");
    }

    [Test]
    public async Task ReportEscapesParenthesesForMarkdownV2()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
            return Task.CompletedTask;
        });
        await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options, new BotConfig
        {
            UsersCanSeeAllUsers = true,
            UsersCanSeeAllGroups = true,
            UsersCanSeeGroupDataUsage = true,
        });
        var updates = Channel.CreateUnbounded<Update>();
        updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Test" }, Text = "/report" },
        });
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(1);
        await Assert.That(responses.Replies[0]).Contains(@"In the last 30 days \(UTC\):");
        await Assert.That(responses.Replies[0]).DoesNotContain("(UTC)");
    }

    [Test]
    public async Task QuotedGroupNameCanBeUsedForDataUsage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "My Group", OwnerUserId = 1 });
            db.Memberships.Add(new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice" });
            return Task.CompletedTask;
        });
        await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options, new BotConfig
        {
            UsersCanSeeAllUsers = true,
            UsersCanSeeAllGroups = true,
            UsersCanSeeGroupDataUsage = true,
        });
        var updates = Channel.CreateUnbounded<Update>();
        updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Test" }, Text = "/get_group_data_usage \"My Group\"" },
        });
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(1);
        await Assert.That(responses.Replies[0]).Contains("My Group");
        await Assert.That(responses.Replies[0]).DoesNotContain("invalid arguments");
    }

    [Test]
    public async Task PrivateCommandsUseCurrentDatabaseAssociationsAndEnforceOwnership()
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
            return Task.CompletedTask;
        });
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
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        var originalNode = (await store.FindNodeAsync("My group", "n"))!;
        updates = Channel.CreateUnbounded<Update>();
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
        var node = await store.FindNodeAsync("My group", "n2");
        await Assert.That(node!.Id).IsEqualTo(originalNode.Id);
        await Assert.That(node.Uuid).IsEqualTo(originalNode.Uuid);
        await Assert.That(node.Host).IsEqualTo("example.com");
        await Assert.That(node.Port).IsEqualTo(8390);
        await Assert.That(node.Deactivated).IsTrue();
        await Assert.That(node.EndpointVersion).IsEqualTo(1L);
        var values = await store.ReadAsync(db => db.NodeValues.AsNoTracking()
            .Where(x => x.NodeId == node.Id)
            .ToArrayAsync());
        await Assert.That(values.Count(x => !x.IsIdentityPsk)).IsEqualTo(2);
        await Assert.That(values.Count(x => x.IsIdentityPsk)).IsEqualTo(1);
        await Assert.That((await store.FindGroupAsync("My group"))!.SsmBaseUri).IsNull();
        await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().CountAsync(x => x.TelegramUserId == 1))).IsEqualTo(0);
        await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 2))).IsNotNull();
    }

    [Test]
    public async Task NodeCommandsSetPreserveAndClearTcpFastOpen()
    {
        await using var fixture = await ProbeFixture.CreateAsync();
        await fixture.AddGroupAsync(owner: "alice");
        var store = fixture.Store;
        await Assert.That(await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);
        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        void Add(string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "Test" }, Text = text },
        });
        await fixture.AddProbeAsync();
        await new TagRuleDatabase(store.Options).AddAsync("managed", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyUp] = ["probe"] });
        Add("/node_create alpha one host=example.com port=8388 tcp_fast_open=true");
        Add("/node_update alpha one tags=fast");
        Add("/node_update alpha one tcp_fast_open=false");
        Add("/node_update alpha one tcp_fast_open=invalid");
        Add("/node_update alpha one tcp_fast_open=true");
        Add("/node_update alpha one tags=");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies[0]).Contains("TFO: true");
        await Assert.That(responses.Replies[1]).Contains("TFO: true");
        await Assert.That(responses.Replies[2]).Contains("TFO: false");
        await Assert.That(responses.Replies[3]).Contains("must be true or false");
        await Assert.That(responses.Replies[4]).Contains("TFO: true");
        await Assert.That(responses.Replies[0]).Contains("managed");
        await Assert.That(responses.Replies[1]).Contains("managed").And.Contains("fast");
        await Assert.That((await fixture.Nodes.GetAsync("alpha", "one"))!.Tags.Single()).IsEqualTo("managed");
        var node = (await store.FindNodeAsync("alpha", "one"))!;
        await Assert.That((node.TcpFastOpen, node.EndpointVersion)).IsEqualTo((true, 2L));
    }

    [Test]
    public async Task PrivateCommandsPreserveLiteralQuotesInGroupNames()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        const string oldGroupName = "Blue\"Desk";
        const string newGroupName = "New \"Desk\"";
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
            db.Groups.AddRange(
                new GroupRecord { Name = oldGroupName, OwnerUserId = 1 },
                new GroupRecord { Name = "BlueDesk", OwnerUserId = 1 });
            return Task.CompletedTask;
        });
        await Assert.That(await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);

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
        await Assert.That(await store.FindGroupAsync(oldGroupName)).IsNull();
        await Assert.That(await store.FindGroupAsync(newGroupName)).IsNotNull();
        await Assert.That(await store.FindGroupAsync("BlueDesk")).IsNotNull();
    }

    [Test]
    public async Task PrivateCommandsManageGroupVisibilityMembersAndOwnedSync()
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
            return Task.CompletedTask;
        });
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

        await Assert.That((await store.FindGroupAsync("public"))!.IsPublic).IsFalse();
        await Assert.That(await store.FindMembershipAsync("bob", "public")).IsNull();
    }

    [Test]
    public async Task PrivateCommandsManageGroupMemberCredentials()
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
            return Task.CompletedTask;
        });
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

        var membership = await store.FindMembershipAsync("bob", "team");
        await Assert.That(membership!.Method).IsEqualTo("");
        await Assert.That(membership.Password).IsEqualTo("");
    }

    [Test]
    public async Task DisabledChatAssociationRejectsRegisterLinkAndUnlinkWithoutConsumingTokens()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        var tokens = new RegistrationTokenStore(store.Options);
        var registration = await tokens.IssueRegistrationAsync();
        var web = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "alice");
        await Assert.That(web.Status).IsEqualTo(RegistrationTokenStatus.Success);
        var link = await tokens.IssueBotLinkAuthorizedAsync(web.ManagementToken!);
        await Assert.That(await new TelegramStore(store.Options).LinkByUserIdAsync(42, web.UserId!.Value)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var disabledHandler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options, new BotConfig { AllowChatAssociation = false });
        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message { Id = 1, Chat = new Chat { Id = sender, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" }, Text = text },
        });
        Add(99, $"/register bob {registration.Token}");
        Add(99, $"/link {link.Value!.Token}");
        Add(42, "/unlink");
        updates.Writer.Complete();
        await disabledHandler.RunAsync(updates.Reader);

        await Assert.That(responses.Replies.Count).IsEqualTo(3);
        await Assert.That(responses.Replies[0]).Contains("disabled Telegram association");
        await Assert.That(responses.Replies[1]).Contains("disabled Telegram association");
        await Assert.That(responses.Replies[2]).Contains("disabled Telegram association");
        await Assert.That(await store.FindUserAsync("bob")).IsNull();
        await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().AnyAsync(x => x.TelegramUserId == 42))).IsTrue();

        // Tokens were not consumed while AllowChatAssociation was false.
        var registered = await tokens.RedeemRegistrationAsync(registration.Token, "bob", 99);
        await Assert.That(registered.Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task PrivateUserRenameCommandValidatesInputEnforcesPrivacyAndRenamesUser()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(async db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
            var group = new GroupRecord { Name = "team", OwnerUserId = 1 };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = group.Id, Position = 0, Id = "1", Name = "alice" });
        });
        await Assert.That(await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1)).IsEqualTo(TelegramAssociationResult.Success);

        var responses = new ReplyHandler();
        using var http = new HttpClient(responses);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options);

        await Assert.That(handler.CreateBotCommands(includePrivateOnly: false).Any(c => c.Command == "user_rename")).IsFalse();
        await Assert.That(handler.CreateBotCommands(includePrivateOnly: true).Any(c => c.Command == "user_rename")).IsTrue();

        var updates = Channel.CreateUnbounded<Update>();
        void Add(long sender, ChatType chatType, string text) => updates.Writer.TryWrite(new Update
        {
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = chatType == ChatType.Private ? sender : -100, Type = chatType },
                From = new Telegram.Bot.Types.User { Id = sender, FirstName = "Test" },
                Text = text,
            },
        });

        Add(1, ChatType.Group, "/user_rename alicia");
        Add(99, ChatType.Private, "/user_rename alicia");
        Add(1, ChatType.Private, "/user_rename");
        Add(1, ChatType.Private, "/user_rename two words");
        Add(1, ChatType.Private, "/user_rename \"unterminated");
        Add(1, ChatType.Private, "/user_rename \"\"");
        Add(1, ChatType.Private, "/user_rename \"bad/name\"");
        Add(1, ChatType.Private, "/user_rename bob");
        Add(1, ChatType.Private, "/user_rename alice");
        Add(1, ChatType.Private, "/user_rename \"Alice \"\"Prime\"\"\"");
        Add(1, ChatType.Private, "/list_group_members team");
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);

        const string newUserName = "Alice \"Prime\"";
        await Assert.That(responses.Replies.Count).IsEqualTo(11);
        await Assert.That(responses.Replies[0]).IsEqualTo("This command must be used in a private chat.");
        await Assert.That(responses.Replies[1]).Contains("Link your Telegram account first");
        await Assert.That(responses.Replies[2]).Contains(@"Usage: /user\_rename <new\_name\>");
        await Assert.That(responses.Replies[3]).Contains(@"Usage: /user\_rename <new\_name\>");
        await Assert.That(responses.Replies[4]).Contains("Unbalanced quotes");
        await Assert.That(responses.Replies[5]).Contains("Invalid username");
        await Assert.That(responses.Replies[6]).Contains("Invalid username");
        await Assert.That(responses.Replies[7]).Contains("already in use");
        await Assert.That(responses.Replies[8]).Contains("already in use");
        await Assert.That(responses.Replies[9]).Contains("Username changed");
        await Assert.That(responses.Replies[9]).Contains("alice");
        await Assert.That(responses.Replies[9]).Contains(newUserName);
        await Assert.That(responses.Replies[10]).Contains("*Group: team*");

        await Assert.That(await store.FindUserAsync("alice")).IsNull();
        var renamed = await store.FindUserAsync(newUserName);
        await Assert.That(renamed).IsNotNull();
        await Assert.That(renamed!.Id).IsEqualTo(1);
        await Assert.That(await store.ReadAsync(db => db.OutlineKeys.AsNoTracking().Select(x => x.Name).SingleAsync())).IsEqualTo("alice");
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
