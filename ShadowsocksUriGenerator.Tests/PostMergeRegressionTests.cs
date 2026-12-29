using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class PostMergeRegressionTests
{
    [Test]
    public async Task TelegramBotHttpClientPipelineNeverLogsBotTokenInServerOrLongPolling()
    {
        const string fakeToken = "999888777:AAFakeSecretBotTokenForHttpClientLogLeakRegression";

        // Positive control: a default named HttpClient without RemoveAllLoggers logs the /bot<token>/... path at Information.
        var controlLogProvider = new CapturingLoggerProvider();
        var controlServices = new ServiceCollection();
        controlServices.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Trace);
            logging.AddProvider(controlLogProvider);
        });
        controlServices.AddHttpClient("UnprotectedControl")
            .ConfigurePrimaryHttpMessageHandler(() => new StubTelegramGetMeTransport());
        using (var controlProvider = controlServices.BuildServiceProvider())
        {
            var controlClient = controlProvider.GetRequiredService<IHttpClientFactory>().CreateClient("UnprotectedControl");
            var controlBot = new TelegramBotClient(new TelegramBotClientOptions(fakeToken), controlClient);
            _ = await controlBot.GetMe();
        }
        await Assert.That(controlLogProvider.Entries.Any(line => line.Contains(fakeToken, StringComparison.Ordinal))).IsTrue();

        // Both production pipelines (Server webhook and LongPolling) must emit zero log entries containing the bot token even at Trace level.
        foreach (Action<IHttpClientBuilder> configureProductionPipeline in new Action<IHttpClientBuilder>[]
        {
            builder => TelegramBotWebhookService.ConfigureHttpClient(builder),
            builder => LongPollingBotService.ConfigureHttpClient(builder),
        })
        {
            var logProvider = new CapturingLoggerProvider();
            var services = new ServiceCollection();
            services.AddLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddProvider(logProvider);
            });
            var builder = services.AddHttpClient(BotService.HttpClientName);
            configureProductionPipeline(builder);
            builder.ConfigurePrimaryHttpMessageHandler(() => new StubTelegramGetMeTransport());

            using var provider = services.BuildServiceProvider();
            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(BotService.HttpClientName);
            var bot = new TelegramBotClient(new TelegramBotClientOptions(fakeToken), httpClient);
            var me = await bot.GetMe();

            await Assert.That(me.Username).IsEqualTo("examplebot");
            await Assert.That(logProvider.Entries.Any(line => line.Contains(fakeToken, StringComparison.Ordinal))).IsFalse();
        }
    }

    [Test]
    public async Task LongPollingStartAsyncDoesNotBlockWhenTelegramIsUnreachable()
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
        services.Configure<BotConfig>(config => config.BotToken = "123456:placeholder");
        services.AddSingleton<LongPollingBotService>();
        using var provider = services.BuildServiceProvider();
        var bot = provider.GetRequiredService<LongPollingBotService>();

        // StartAsync must return promptly so systemd Type=notify sends READY=1 during transient outages.
        await bot.StartAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        try
        {
            await transport.FirstAttempt.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await bot.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        await Assert.That(bot.UpdateWriter.TryWrite(new Update { Id = 1 })).IsFalse();
    }

    [Test]
    public async Task LongPollingAndWebhookStartAsyncFailFastWhenBotTokenIsMissing()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        using var httpClient = new HttpClient(new FailingTelegramTransport());
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddSingleton(store.Options);
        services.AddSingleton<IHttpClientFactory>(new FakeClientFactory(httpClient));
        services.Configure<BotConfig>(config => config.BotToken = "");
        services.AddSingleton(Options.Create(new TelegramBotWebhookOptions
        {
            Url = "https://example.com/webhook",
            SecretToken = new string('s', 32),
        }));
        services.AddSingleton<LongPollingBotService>();
        services.AddSingleton<TelegramBotWebhookService>();
        using var provider = services.BuildServiceProvider();

        var pollingBot = provider.GetRequiredService<LongPollingBotService>();
        await Assert.That(() => pollingBot.StartAsync(CancellationToken.None)).Throws<InvalidOperationException>();

        var webhookBot = provider.GetRequiredService<TelegramBotWebhookService>();
        await Assert.That(() => webhookBot.StartAsync(CancellationToken.None)).Throws<InvalidOperationException>();

        // Verify standard configuration binding (e.g., from TelegramBot__BotToken) works cleanly.
        var configRoot = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("TelegramBot:BotToken", "123456:bound-token")])
            .Build();
        var boundServices = new ServiceCollection();
        boundServices.Configure<BotConfig>(configRoot.GetSection(BotConfig.SectionName));
        using var boundProvider = boundServices.BuildServiceProvider();
        var boundOptions = boundProvider.GetRequiredService<IOptions<BotConfig>>().Value;
        await Assert.That(BotService.ValidateBotToken(boundOptions.BotToken)).IsEqualTo("123456:bound-token");
    }

    [Test]
    [Arguments("https://api.example.com/secret-prefix/", "https://api.example.com", "secret-prefix", "https://api.example.com/secret-prefix/ooc/v1/alice-secret")]
    [Arguments("https://api.example.com/", "https://api.example.com", "", "https://api.example.com/ooc/v1/alice-secret")]
    public async Task TelegramGetOnlineConfigLinksSupportsSubpathAndRootBaseUrls(
        string configuredBaseUrl,
        string expectedTokenBaseUrl,
        string expectedTokenSecret,
        string expectedOocUrl)
    {
        var token = ShadowsocksUriGenerator.OnlineConfig.OOCv1ApiToken.Create(configuredBaseUrl, "alice-secret");
        await Assert.That(token.BaseUrl).IsEqualTo(expectedTokenBaseUrl);
        await Assert.That(token.Secret).IsEqualTo(expectedTokenSecret);
        await Assert.That(token.UserId).IsEqualTo("alice-secret");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(async db =>
        {
            var alice = new UserRecord { Name = "alice", DeliverySecret = "alice-secret" };
            db.Users.Add(alice);
            await db.SaveChangesAsync();
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 2001, UserId = alice.Id });
            await db.SaveChangesAsync();
        });
        await new SettingsDatabase(store.Options).SetAsync(s => s.ApiServerBaseUrl = configuredBaseUrl);

        var captureTransport = new CapturingSendMessageTransport();
        using var httpClient = new HttpClient(captureTransport);
        var botClient = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), httpClient);
        var handler = new UpdateHandler(
            "examplebot",
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            botClient,
            store.Options,
            new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }));

        var channel = Channel.CreateUnbounded<Update>();
        await channel.Writer.WriteAsync(new Update
        {
            Id = 1,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = 2001, Type = ChatType.Private },
                From = new User { Id = 2001, FirstName = "Alice" },
                Text = "/get_online_config_links",
            },
        });
        channel.Writer.Complete();
        await handler.RunAsync(channel.Reader, CancellationToken.None);

        await Assert.That(captureTransport.SentBodies.Count).IsEqualTo(1);
        string unescaped = captureTransport.SentBodies[0].Replace("\\", "", StringComparison.Ordinal);
        await Assert.That(unescaped).Contains(expectedOocUrl);
        await Assert.That(unescaped).DoesNotContain("//ooc/v1/");
    }

    [Test]
    public async Task CliOutlineServerAddAppliesExplicitDefaultUserAndDataLimitOptions()
    {
        string? keyZeroRenamedTo = null;
        long? configuredServerDataLimit = null;

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var stub = builder.Build();
        stub.MapGet("/server", () => Results.Text("""{"name":"outline","serverId":"0194b1d2-0000-7000-8000-000000000001","metricsEnabled":true,"createdTimestampMs":1700000000000,"version":"1.9.0","portForNewAccessKeys":8388,"hostnameForAccessKeys":"outline.example.com"}""", "application/json"));
        stub.MapGet("/access-keys", () => Results.Text($$"""{"accessKeys":[{"id":"0","name":"{{keyZeroRenamedTo ?? ""}}","password":"pw0","port":8388,"method":"chacha20-ietf-poly1305","accessUrl":"ss://0"}]}""", "application/json"));
        stub.MapGet("/metrics/transfer", () => Results.Text("""{"bytesTransferredByUserId":{"0":100}}""", "application/json"));
        stub.MapPut("/access-keys/0/name", async (HttpContext ctx) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
            keyZeroRenamedTo = doc.RootElement.GetProperty("name").GetString();
            return Results.NoContent();
        });
        stub.MapPut("/server/access-key-data-limit", async (HttpContext ctx) =>
        {
            using var doc = await System.Text.Json.JsonDocument.ParseAsync(ctx.Request.Body);
            configuredServerDataLimit = doc.RootElement.GetProperty("limit").GetProperty("bytes").GetInt64();
            return Results.NoContent();
        });
        await stub.StartAsync();
        var baseUrl = stub.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var apiKeyJson = $$"""{"apiUrl":"{{baseUrl}}"}""";

        var directory = Path.Combine(Path.GetTempPath(), $"ss-outline-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            var groupDb = new GroupDatabase(store.Options);
            await groupDb.AddAsync(["alpha"], null, false, null, null);
            await groupDb.SetDataLimitAsync(["alpha"], null, 2048, []);

            int exitCode = await ShadowsocksUriGenerator.CLI.OutlineServerCommand.Add(
                "alpha",
                apiKeyJson,
                defaultUser: "alice",
                applyDataLimit: true,
                store);
            await Assert.That(exitCode).IsEqualTo(0);
            await Assert.That(keyZeroRenamedTo).IsEqualTo("alice");
            await Assert.That(configuredServerDataLimit).IsEqualTo(2048L);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TestDirectory.Delete(directory, recursive: true);
        }

        // Verify pinned-certificate OutlineApiClient preserves the caller HttpClient's Timeout.
        using var callerClient = new HttpClient { Timeout = TimeSpan.FromSeconds(17) };
        var pinnedKey = new ShadowsocksUriGenerator.Outline.OutlineApiKey(
            new Uri("https://outline.example.com/prefix"),
            new string('a', 64));
        using var pinnedClient = new ShadowsocksUriGenerator.Outline.OutlineApiClient(callerClient, pinnedKey);
        await Assert.That(pinnedClient.Timeout).IsEqualTo(TimeSpan.FromSeconds(17));
    }

    [Test]
    public async Task TelegramGetGroupDataUsageHidesOtherMembersWhenUsersCanSeeAllUsersIsFalse()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        int aliceId = 0;
        int bobId = 0;
        int groupId = 0;
        await store.WriteAsync(async db =>
        {
            var alice = new UserRecord { Name = "alice", DeliverySecret = "alice-secret" };
            var bob = new UserRecord { Name = "bob", DeliverySecret = "bob-secret" };
            db.Users.AddRange(alice, bob);
            await db.SaveChangesAsync();
            aliceId = alice.Id;
            bobId = bob.Id;

            var group = new GroupRecord { Name = "shared", IsPublic = true, OwnerUserId = aliceId };
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            groupId = group.Id;

            db.Memberships.AddRange(
                new MembershipRecord { UserId = aliceId, GroupId = groupId, RemoteUserName = "alice" },
                new MembershipRecord { UserId = bobId, GroupId = groupId, RemoteUserName = "bob" });
            db.BotAssociations.AddRange(
                new BotAssociationRecord { TelegramUserId = 1001, UserId = aliceId },
                new BotAssociationRecord { TelegramUserId = 1002, UserId = bobId });

            var sample = new SsmTrafficSampleRecord
            {
                GroupId = groupId,
                CollectedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                DownlinkBytes = 3000,
                UplinkBytes = 1000,
            };
            db.SsmTrafficSamples.Add(sample);
            await db.SaveChangesAsync();
            db.SsmUserTrafficSamples.AddRange(
                new SsmUserTrafficSampleRecord { SampleId = sample.Id, UserId = aliceId, DownlinkBytes = 2000, UplinkBytes = 500 },
                new SsmUserTrafficSampleRecord { SampleId = sample.Id, UserId = bobId, DownlinkBytes = 1000, UplinkBytes = 500 });
            await db.SaveChangesAsync();
        });

        var config = new BotConfig
        {
            BotToken = "123456:placeholder",
            UsersCanSeeAllUsers = false,
            UsersCanSeeAllGroups = false,
            UsersCanSeeGroupDataUsage = true,
        };
        var captureTransport = new CapturingSendMessageTransport();
        using var httpClient = new HttpClient(captureTransport);
        var botClient = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), httpClient);
        var handler = new UpdateHandler(
            "examplebot",
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            botClient,
            store.Options,
            new StaticOptionsMonitor<BotConfig>(config));

        var channel = Channel.CreateUnbounded<Update>();
        await channel.Writer.WriteAsync(new Update
        {
            Id = 1,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = 1002, Type = ChatType.Private },
                From = new User { Id = 1002, FirstName = "Bob" },
                Text = "/get_group_data_usage shared",
            },
        });
        await channel.Writer.WriteAsync(new Update
        {
            Id = 2,
            Message = new Message
            {
                Id = 2,
                Chat = new Chat { Id = 1001, Type = ChatType.Private },
                From = new User { Id = 1001, FirstName = "Alice" },
                Text = "/get_group_data_usage shared",
            },
        });
        channel.Writer.Complete();
        await handler.RunAsync(channel.Reader, CancellationToken.None);

        await Assert.That(captureTransport.SentBodies.Count).IsEqualTo(2);
        // Non-owner bob must see his own row and group totals, but must NOT see alice.
        await Assert.That(captureTransport.SentBodies[0]).Contains("bob");
        await Assert.That(captureTransport.SentBodies[0]).DoesNotContain("alice");
        // Group owner alice sees all members in her owned group.
        await Assert.That(captureTransport.SentBodies[1]).Contains("alice");
        await Assert.That(captureTransport.SentBodies[1]).Contains("bob");
    }

    [Test]
    public async Task OwnedRenameUserRejectsReservedKeyNamesAndKeepsRemoteNames()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        int aliceId = 0;
        int malloryId = 0;
        int vipGroupId = 0;
        int malloryGroupId = 0;
        await store.WriteAsync(async db =>
        {
            var alice = new UserRecord { Name = "alice", DeliverySecret = "alice-secret" };
            var mallory = new UserRecord { Name = "mallory", DeliverySecret = "mallory-secret" };
            db.Users.AddRange(alice, mallory);
            await db.SaveChangesAsync();
            aliceId = alice.Id;
            malloryId = mallory.Id;

            var vipGroup = new GroupRecord { Name = "vip", IsPublic = false, OwnerUserId = aliceId };
            var malloryGroup = new GroupRecord { Name = "mallory-group", IsPublic = false, OwnerUserId = malloryId };
            db.Groups.AddRange(vipGroup, malloryGroup);
            await db.SaveChangesAsync();
            vipGroupId = vipGroup.Id;
            malloryGroupId = malloryGroup.Id;

            db.Memberships.Add(new MembershipRecord { UserId = malloryId, GroupId = malloryGroupId, RemoteUserName = "mallory" });
            db.OutlineKeys.AddRange(
                new OutlineKeyRecord { GroupId = vipGroupId, Position = 0, Id = "1", Name = "reserved-outline-key", Password = "p1", Port = 8388, Method = "chacha20-ietf-poly1305" },
                new OutlineKeyRecord { GroupId = vipGroupId, Position = 1, Id = "2", Name = "mallory", Password = "p2", Port = 8388, Method = "chacha20-ietf-poly1305" },
                new OutlineKeyRecord { GroupId = malloryGroupId, Position = 0, Id = "1", Name = "mallory", Password = "p3", Port = 8388, Method = "chacha20-ietf-poly1305" });
            await db.SaveChangesAsync();
        });

        var ownedDb = new OwnedResourceDatabase(store.Options);
        // Self-service rename must reject colliding with an existing cached Outline key name.
        await Assert.That(await ownedDb.RenameUserAsync(malloryId, "reserved-outline-key")).IsEqualTo(OwnedResourceResult.Conflict);

        // Self-service rename preserves cached Outline key names and immutable RemoteUserName.
        await Assert.That(await ownedDb.RenameUserAsync(malloryId, "mallory-renamed")).IsEqualTo(OwnedResourceResult.Success);
        var (vipName, ownName, remoteUserName) = await store.ReadAsync(async db =>
        {
            var vipKey = await db.OutlineKeys.SingleAsync(x => x.GroupId == vipGroupId && x.Id == "2");
            var ownKey = await db.OutlineKeys.SingleAsync(x => x.GroupId == malloryGroupId && x.Id == "1");
            var membership = await db.Memberships.SingleAsync(x => x.UserId == malloryId && x.GroupId == malloryGroupId);
            return (vipKey.Name, ownKey.Name, membership.RemoteUserName);
        });
        await Assert.That(vipName).IsEqualTo("mallory");
        await Assert.That(ownName).IsEqualTo("mallory");
        await Assert.That(remoteUserName).IsEqualTo("mallory");

        var adminRename = await new AdminDatabase(store.Options).RenameUserAsync("alice", "alicia");
        await Assert.That(adminRename.Changed).IsTrue();
    }

    [Test]
    public async Task TrafficGetUserUsageIncludesHistoricalSsmUsageFromFormerGroups()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        int aliceId = 0;
        await store.WriteAsync(async db =>
        {
            var alice = new UserRecord { Name = "alice", DeliverySecret = "alice-secret" };
            var formerGroup = new GroupRecord { Name = "former-group", IsPublic = false };
            db.Users.Add(alice);
            db.Groups.Add(formerGroup);
            await db.SaveChangesAsync();
            aliceId = alice.Id;

            var sample = new SsmTrafficSampleRecord
            {
                GroupId = formerGroup.Id,
                CollectedAt = DateTimeOffset.UtcNow,
                DownlinkBytes = 7000,
                UplinkBytes = 3000,
            };
            db.SsmTrafficSamples.Add(sample);
            await db.SaveChangesAsync();
            db.SsmUserTrafficSamples.Add(new SsmUserTrafficSampleRecord
            {
                SampleId = sample.Id,
                UserId = aliceId,
                DownlinkBytes = 7000,
                UplinkBytes = 3000,
            });
            await db.SaveChangesAsync();
        });

        // User has zero current memberships, yet has historical SSMv1 usage tied to UserId.
        var usage = await new TrafficDatabase(store.Options).GetUserUsageAsync(aliceId, TrafficRange.All);
        await Assert.That(usage.Count).IsEqualTo(1);
        await Assert.That(usage[0].Group).IsEqualTo("former-group");
        await Assert.That(usage[0].TotalBytes).IsEqualTo(10000L);
        await Assert.That(usage[0].LifetimeBytesUsed).IsEqualTo(10000L);
    }

    [Test]
    public async Task OutlinePullDoesNotFreezeUserPerGroupDataLimitIntoMembershipOverride()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var stub = builder.Build();
        stub.MapGet("/server", () => Results.Text("""{"name":"outline","serverId":"0194b1d2-0000-7000-8000-000000000001","metricsEnabled":true,"createdTimestampMs":1700000000000,"version":"1.9.0","portForNewAccessKeys":8388,"hostnameForAccessKeys":"outline.example.com"}""", "application/json"));
        stub.MapGet("/access-keys", () => Results.Text("""{"accessKeys":[{"id":"1","name":"alice","password":"pw","port":8388,"method":"chacha20-ietf-poly1305","accessUrl":"ss://abc","dataLimit":{"bytes":1000000}},{"id":"2","name":"bob","password":"pw2","port":8388,"method":"chacha20-ietf-poly1305","accessUrl":"ss://def"}]}""", "application/json"));
        stub.MapGet("/metrics/transfer", () => Results.Text("""{"bytesTransferredByUserId":{"1":1234,"2":5678}}""", "application/json"));
        await stub.StartAsync();
        var baseUrl = stub.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        int aliceId = 0;
        int bobId = 0;
        int groupId = 0;
        await store.WriteAsync(async db =>
        {
            var alice = new UserRecord { Name = "alice", DeliverySecret = "alice-secret", PerGroupDataLimitInBytes = 1000000L };
            var bob = new UserRecord { Name = "bob", DeliverySecret = "bob-secret", PerGroupDataLimitInBytes = 0L };
            var group = new GroupRecord { Name = "outline-g", OutlineApiUrl = baseUrl };
            db.Users.AddRange(alice, bob);
            db.Groups.Add(group);
            await db.SaveChangesAsync();
            aliceId = alice.Id;
            bobId = bob.Id;
            groupId = group.Id;
            db.Memberships.AddRange(
                new MembershipRecord { UserId = aliceId, GroupId = groupId, RemoteUserName = "alice", DataLimitInBytes = 0L },
                new MembershipRecord { UserId = bobId, GroupId = groupId, RemoteUserName = "bob", DataLimitInBytes = 5000000L });
            await db.SaveChangesAsync();
        });

        var report = await new GroupSyncDatabase(store.Options).SyncAllAsync(pull: true);
        await Assert.That(report.FailedGroups.Count).IsEqualTo(0);

        var aliceMembership = await store.ReadAsync(db => db.Memberships.AsNoTracking().SingleAsync(x => x.UserId == aliceId && x.GroupId == groupId));
        var bobMembership = await store.ReadAsync(db => db.Memberships.AsNoTracking().SingleAsync(x => x.UserId == bobId && x.GroupId == groupId));
        // Matching user's PerGroupDataLimitInBytes must stay 0 (inherited) instead of freezing as a per-membership override.
        await Assert.That(aliceMembership!.DataLimitInBytes).IsEqualTo(0L);
        // Remote null dataLimit must NOT wipe an explicit local membership override that has not been deployed yet.
        await Assert.That(bobMembership!.DataLimitInBytes).IsEqualTo(5000000L);
    }

    [Test]
    public async Task UpgradeAsyncRejectsCorruptedV12DatabaseMissingExpectedColumns()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        // Corrupt the schema while keeping SchemaVersion = 12.
        await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Users\" ADD COLUMN \"BytesUsed\" INTEGER NOT NULL DEFAULT 0;"));
        await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();
    }

    [Test]
    public async Task CliGroupEditMethodOnlyUnsetMutexAndMissingGroupExitCodesWorkCorrectly()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-postmerge-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await Assert.That((await RunCli(directory, "user", "add", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await RunCli(directory, "group", "add", "ssm", "--ssmv1-base-uri", "http://127.0.0.1:8080/")).ExitCode).IsEqualTo(0);
            await Assert.That((await RunCli(directory, "group", "add", "pub", "--type", "public")).ExitCode).IsEqualTo(0);

            // Changing only --ssmv1-server-method on an SSMv1-configured group must succeed and preserve exemption.
            var methodOnly = await RunCli(directory, "group", "edit", "ssm", "--ssmv1-server-method", "2022-blake3-aes-256-gcm");
            await Assert.That(methodOnly.ExitCode).IsEqualTo(0);
            var store = await ApplicationDatabase.OpenAsync(directory);
            var ssmGroup = await store.FindGroupAsync("ssm");
            await Assert.That(ssmGroup!.SsmServerMethod).IsEqualTo("2022-blake3-aes-256-gcm");
            await Assert.That(ssmGroup.SsmEndpointExempt).IsTrue();

            // Mutually exclusive --unset-ssmv1-base-uri with --ssmv1-base-uri (valid or invalid) or --ssmv1-server-method must fail.
            var mutex = await RunCli(directory, "group", "edit", "ssm", "--ssmv1-base-uri", "http://127.0.0.1:8080/", "--unset-ssmv1-base-uri");
            await Assert.That(mutex.ExitCode).IsNotEqualTo(0);
            var mutexMethod = await RunCli(directory, "group", "edit", "ssm", "--ssmv1-server-method", "2022-blake3-aes-256-gcm", "--unset-ssmv1-base-uri");
            await Assert.That(mutexMethod.ExitCode).IsNotEqualTo(0);
            var mutexInvalidUri = await RunCli(directory, "group", "edit", "ssm", "--ssmv1-base-uri", "not-a-uri", "--unset-ssmv1-base-uri");
            await Assert.That(mutexInvalidUri.ExitCode).IsNotEqualTo(0);
            await Assert.That(mutexInvalidUri.Output).Contains("Cannot specify --unset-ssmv1-base-uri");

            // Adding users to a public group must fail with a non-zero exit code.
            var addToPublic = await RunCli(directory, "group", "add-users", "pub", "alice");
            await Assert.That(addToPublic.ExitCode).IsNotEqualTo(0);
            await Assert.That(addToPublic.Output).Contains("public");

            // Nonexistent groups in list-users, list-user-psks, and user get-ss-links --groups must fail with non-zero exit code.
            await Assert.That((await RunCli(directory, "group", "list-users", "missing-group")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await RunCli(directory, "group", "list-user-psks", "missing-group")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await RunCli(directory, "user", "get-ss-links", "alice", "--groups", "missing-group")).ExitCode).IsNotEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> RunCli(string directory, params string[] arguments)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        return (process.ExitCode, (await stdout) + (await stderr));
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

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class CapturingSendMessageTransport : HttpMessageHandler
    {
        public List<string> SentBodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            SentBodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}",
                    Encoding.UTF8,
                    "application/json"),
            };
        }
    }

    private sealed class StubTelegramGetMeTransport : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"ok\":true,\"result\":{\"id\":123456,\"is_bot\":true,\"first_name\":\"Example\",\"username\":\"examplebot\"}}",
                    Encoding.UTF8,
                    "application/json"),
            });
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new EntryLogger(categoryName, Entries);

        public void Dispose()
        {
        }

        private sealed class EntryLogger(string category, System.Collections.Concurrent.ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                entries.Enqueue($"[{category}:Scope] {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                entries.Enqueue($"[{category}:{logLevel}] {formatter(state, exception)} {exception}");
            }
        }
    }
}
