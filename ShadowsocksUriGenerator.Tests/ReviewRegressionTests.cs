using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.CLI;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class ReviewRegressionTests
{
    [Test]
    public async Task SsmPullPersistsUnlinkedStatsForUnknownOrStatsOnlyUsers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-ssm-fk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        using var server = StartStubHttpServer(path => path switch
        {
            "/ssm" => """{"server":"ss-rust","apiVersion":"1"}""",
            "/ssm/users" => """{"users":[{"username":"alice","uPSK":"alice-psk"}]}""",
            "/ssm/stats?clear=true" => """{"downlinkPackets":10,"downlinkBytes":1000,"uplinkPackets":5,"uplinkBytes":500,"tcpSessions":1,"udpSessions":0,"users":[{"username":"alice","downlinkPackets":4,"downlinkBytes":400,"uplinkPackets":1,"uplinkBytes":100,"tcpSessions":1,"udpSessions":0},{"username":"bob","downlinkPackets":3,"downlinkBytes":300,"uplinkPackets":2,"uplinkBytes":200,"tcpSessions":0,"udpSessions":0},{"username":"deleted-user","downlinkPackets":3,"downlinkBytes":300,"uplinkPackets":2,"uplinkBytes":200,"tcpSessions":0,"udpSessions":0}]}""",
            _ => "{}",
        });
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.AddRange(
                    new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-secret" },
                    new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-secret" });
                db.Groups.Add(new GroupRecord
                {
                    Id = 1,
                    Name = "alpha",
                    SsmBaseUri = $"{server.BaseUrl}/ssm",
                    SsmServerMethod = "2022-blake3-aes-128-gcm",
                });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 3).SetProperty(x => x.NextGroupId, 2));
                return Task.CompletedTask;
            });

            var report = await new GroupSyncDatabase(store.Options).SyncAllAsync(pull: true);

            await Assert.That(report.FailedGroups.Count).IsEqualTo(0);
            var userSamples = await store.ReadAsync(db => db.SsmUserTrafficSamples.AsNoTracking().OrderBy(x => x.UserName).ToArrayAsync());
            await Assert.That(userSamples.Length).IsEqualTo(3);
            await Assert.That(userSamples.Single(x => x.UserName == "alice").UserId).IsEqualTo(1);
            await Assert.That(userSamples.Single(x => x.UserName == "bob").UserId).IsEqualTo(2);
            await Assert.That(userSamples.Single(x => x.UserName == "deleted-user").UserId).IsNull();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CliUserSetDataLimitAcceptsPerGroupOption()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-cli-limit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice"]);
            SqliteConnection.ClearAllPools();

            var cliAssembly = Path.Combine(
                Path.GetDirectoryName(typeof(UserCommand).Assembly.Location)!,
                "..", "..", "ShadowsocksUriGenerator.CLI", "debug", "ss-uri-gen.dll");
            var (exitCode, _) = await RunDotnetToolAsync(
                cliAssembly,
                directory,
                "user", "set-data-limit", "alice", "--per-group", "10G");

            await Assert.That(exitCode).IsEqualTo(0);
            var (invalidExitCode, invalidOutput) = await RunDotnetToolAsync(
                cliAssembly,
                directory,
                "user", "set-data-limit", "alice", "--global", "10G", "--groups", "team");
            await Assert.That(invalidExitCode).IsNotEqualTo(0);
            await Assert.That(invalidOutput).Contains("per-group");

            var reopened = await ApplicationDatabase.OpenAsync(directory);
            var alice = await new AdminDatabase(reopened.Options).GetUserAsync("alice");
            await Assert.That(alice!.PerGroupDataLimitInBytes).IsEqualTo(10UL * 1024UL * 1024UL * 1024UL);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RescueMigratesV0UsersJsonWithoutVersionField()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-v0-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var dbPath = Path.Combine(directory, "data.db");
        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Users.json"),
                """{"Users":{"alice":{"Uuid":"alice-secret","Credentials":{"alpha":{"Method":"aes-256-gcm","Password":"legacy-password"}}}}}""");
            await File.WriteAllTextAsync(
                Path.Combine(directory, "Nodes.json"),
                """{"Groups":{"alpha":{"Nodes":{"n1":{"Host":"example.test","Port":8388}}}}}""");

            var rescueAssembly = Path.Combine(
                Path.GetDirectoryName(typeof(UserCommand).Assembly.Location)!,
                "..", "..", "ShadowsocksUriGenerator.Rescue.CLI", "debug", "ss-uri-gen-rescue.dll");
            var (exitCode, _) = await RunDotnetToolAsync(rescueAssembly, directory, "migrate-json", "--source-dir", directory, "--database", dbPath);

            await Assert.That(exitCode).IsEqualTo(0);
            var store = await ApplicationDatabase.OpenAsync(directory);
            var membership = await store.ReadAsync(db => db.Memberships.AsNoTracking().SingleAsync());
            await Assert.That(membership.UserName).IsEqualTo("alice");
            await Assert.That(membership.Method).IsEqualTo("aes-256-gcm");
            await Assert.That(membership.Password).IsEqualTo("legacy-password");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task OwnedApiSerializesTotalBytesValidatesNullDetailsAndAuthenticatesBeforeTypeValidation()
    {
        var jsonOptions = new JsonOptions();
        jsonOptions.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
        jsonOptions.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        jsonOptions.SerializerOptions.IgnoreReadOnlyProperties = true;

        var view = new SsmTrafficCountersView(10, 1000, 20, 500, 3, 4, 1500);
        string json = JsonSerializer.Serialize(view, jsonOptions.SerializerOptions);
        await Assert.That(json).Contains("\"totalBytes\":1500");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-secret" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", OwnerUserId = 1 });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 2).SetProperty(x => x.NextGroupId, 2));
            return Task.CompletedTask;
        });
        var (token, hash) = ManagementToken.Generate();
        await new ManagementTokenStore(store.Options).CreateAsync("alice", "primary", hash);

        var config = new ConfigurationBuilder().Build();
        var endpoints = new OwnedResourceEndpoints(store.Options, new ManagementCredentials(config.GetSection("Management")), NullLogger<OwnedResourceEndpoints>.Instance);

        var unauthContext = new DefaultHttpContext();
        var typeResult = await endpoints.SetGroupType(unauthContext, 1, new GroupTypeRequest("invalid"), CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)typeResult).StatusCode).IsEqualTo(401);

        var authContext = new DefaultHttpContext();
        authContext.Request.Scheme = "https";
        authContext.Features.Set(new OriginalTransport(true, IPAddress.Loopback));
        authContext.Request.Headers.Authorization = $"Bearer {token}";
        var missingDetails = JsonSerializer.Deserialize<CreateNodeRequest>("""{"name":"n1"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var createResult = await endpoints.CreateNode(authContext, 1, missingDetails, CancellationToken.None);
        await Assert.That(((IStatusCodeHttpResult)createResult).StatusCode).IsEqualTo(400);
    }

    [Test]
    public async Task TelegramVisibilityQuotingReportingAndMarkdownEscapingWorkAsExpected()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id", PerGroupDataLimitInBytes = 1024 },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
            db.Groups.AddRange(
                new GroupRecord { Id = 1, Name = "bobPrivate", IsPublic = false, OwnerUserId = 2 },
                new GroupRecord { Id = 2, Name = "VIP", OwnerUserId = 1, PerUserDataLimitInBytes = 2048 },
                new GroupRecord { Id = 3, Name = "\"VIP\"", OwnerUserId = 1 });
            db.Memberships.AddRange(
                new MembershipRecord { UserName = "bob", GroupId = 1 },
                new MembershipRecord { UserName = "alice", GroupId = 2 });
            var ts = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            db.SsmTrafficSamples.AddRange(
                new SsmTrafficSampleRecord { GroupId = 2, CollectedAt = ts, DownlinkBytes = 100 },
                new SsmTrafficSampleRecord { GroupId = 3, CollectedAt = ts, DownlinkBytes = 200 });
            db.BotSettings.Add(new BotSettingsRecord
            {
                Id = 1,
                ServiceName = "UDA-Airlines.v2",
                UsersCanSeeAllUsers = true,
                UsersCanSeeAllGroups = false,
                UsersCanSeeGroupDataUsage = true,
                UsersCanSeeGroupDataLimit = true,
            });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 3).SetProperty(x => x.NextGroupId, 4));
            return Task.CompletedTask;
        });
        await new TelegramStore(store.Options).LinkByUserIdAsync(1, 1);

        var replies = await SendTelegramCommandsAsync(
            store.Options,
            1,
            "/start",
            "/list_group_members bobPrivate",
            "/delete_group_data_usage \"\"\"VIP\"\"\" from=2026-06-01 to=2026-06-02",
            "/get_user_data_limit",
            "/get_group_data_limit VIP",
            "/group_generate_credentials VIP aes-256-gcm alice");

        await Assert.That(replies[0]).Contains(@"UDA\-Airlines\.v2");
        await Assert.That(replies[1]).Contains("not authorized");
        await Assert.That(replies[1]).DoesNotContain("bob");
        await Assert.That(replies[2]).Contains(@"sample\(s\)");
        await Assert.That(replies[3]).Contains(@"Per\-group data limit:");
        await Assert.That(replies[4]).Contains(@"Per\-user data limit:");
        await Assert.That(replies[5]).Contains(@"/group\_credentials to view the result\.");

        int vipRemaining = await store.ReadAsync(db => db.SsmTrafficSamples.CountAsync(x => x.GroupId == 2));
        int quotedVipRemaining = await store.ReadAsync(db => db.SsmTrafficSamples.CountAsync(x => x.GroupId == 3));
        await Assert.That(vipRemaining).IsEqualTo(1);
        await Assert.That(quotedVipRemaining).IsEqualTo(0);

        await Assert.That(ChatHelper.EscapeMarkdownV2Plaintext(@"abc\_def")).IsEqualTo(@"abc\\\_def");

        await store.ExecuteAsync(db => db.BotSettings.Where(x => x.Id == 1).ExecuteUpdateAsync(s => s.SetProperty(x => x.UsersCanSeeAllGroups, true)));
        var reportReplies = await SendTelegramCommandsAsync(store.Options, 1, "/report");
        await Assert.That(reportReplies[0]).DoesNotContain("Remaining");
    }

    [Test]
    public async Task GroupNodeTrafficAndUpgradeEdgeCasesSucceedCleanly()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await new AdminDatabase(store.Options).AddUsersAsync(["alice", "bob"]);
        var groups = new GroupDatabase(store.Options);
        await groups.AddAsync(["team"], null, false, null, null);

        await Assert.That(await groups.AddMembersAsync("team", ["alice", "alice"], allUsers: false)).IsEqualTo(0);
        await Assert.That(await groups.SetCredentialAsync("team", "aes-256-gcm", "secret", ["bob", "bob"], allUsers: false, generate: false, overwrite: false)).IsEqualTo(0);

        await store.WriteAsync(db =>
        {
            db.OutlineKeys.AddRange(
                new OutlineKeyRecord { GroupId = 1, Position = 0, Id = "0", Name = "alice", Password = "p0", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://0" },
                new OutlineKeyRecord { GroupId = 1, Position = 1, Id = "1", Name = "alice", Password = "p1", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://1" });
            db.OutlineUsage.AddRange(
                new OutlineUsageRecord { GroupId = 1, KeyId = 0, Bytes = 200 },
                new OutlineUsageRecord { GroupId = 1, KeyId = 1, Bytes = 300 });
            return Task.CompletedTask;
        });

        var members = await groups.ListMembersAsync("team");
        await Assert.That(members.Single(x => x.UserName == "alice").BytesUsed).IsEqualTo(500UL);

        var traffic = new TrafficDatabase(store.Options);
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(1, "alice")).IsEqualTo(500UL);
        await Assert.That((await traffic.GetUserUsageAsync(1, "alice", TrafficRange.All)).Single().OutlineBytes).IsEqualTo(500UL);
        await Assert.That((await traffic.ListGroupUsageAsync(TrafficRange.All)).Single().Members.Single(x => x.UserName == "alice").OutlineBytes).IsEqualTo(500UL);

        var nodes = new NodeDatabase(store.Options);
        await nodes.AddAsync("team", "n1", "example.test", 8388, null, null, null, null, null, ["us"], []);
        await nodes.EditTagsAsync(["team"], false, ["n1"], false, clear: false, add: ["us", "hk", "hk"], remove: ["us"]);
        var node = await nodes.GetAsync("team", "n1");
        await Assert.That(node!.Tags).Contains("us");
        await Assert.That(node.Tags.Count(x => x == "hk")).IsEqualTo(1);

        await Assert.That(TrafficRange.TryParseRange(null, "0001-01-01T00:00:00", out var minRange)).IsTrue();
        await Assert.That(minRange.Describe()).Contains("exclusive end");

        await Assert.That(InteractionHelper.TryParseDataLimitString("16E", out _)).IsFalse();
        await Assert.That(InteractionHelper.TryParseDataLimitString("15E", out ulong fifteenEiB)).IsTrue();
        await Assert.That(fifteenEiB).IsEqualTo(15UL * 1024UL * 1024UL * 1024UL * 1024UL * 1024UL * 1024UL);

        await Assert.That(await new OwnedResourceDatabase(store.Options).UnlinkAsync(99999)).IsEqualTo(TelegramAssociationResult.NotLinked);
    }

    [Test]
    public async Task UpgradeAsyncRepairsLowercaseGuidAfterConcurrentWriterCommits()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-v9-busy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var lowerGuid = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
            await store.WriteAsync(db =>
            {
                db.Groups.Add(new GroupRecord { Id = 1, Name = "g" });
                db.Nodes.Add(new NodeRecord { GroupId = 1, Name = "n1", Uuid = lowerGuid, Host = "example.test", Port = 8388 });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextGroupId, 2));
                return Task.CompletedTask;
            });

            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE Nodes SET Uuid = @u WHERE Name = 'n1'";
                cmd.Parameters.AddWithValue("@u", lowerGuid.ToString("D").ToLowerInvariant());
                await cmd.ExecuteNonQueryAsync();
            }

            await using var writerConn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await writerConn.OpenAsync();
            await using var writerTx = writerConn.BeginTransaction(deferred: false);
            await using (var bump = writerConn.CreateCommand())
            {
                bump.Transaction = writerTx;
                bump.CommandText = "UPDATE Revisions SET Revision = Revision + 1 WHERE Id = 1";
                await bump.ExecuteNonQueryAsync();
            }

            var secondStore = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=5;Pooling=False")
                .Options);

            var upgradeTask = Task.Run(() => secondStore.UpgradeAsync());
            await Task.Delay(150);
            await writerTx.CommitAsync();
            await upgradeTask;

            await Assert.That(await secondStore.ReadAsync(db => db.Nodes.AsNoTracking().AnyAsync(x => x.Uuid == lowerGuid))).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<List<string>> SendTelegramCommandsAsync(DbContextOptions<StorageContext> options, long senderId, params string[] commands)
    {
        var replies = new CaptureReplyHandler();
        using var http = new HttpClient(replies);
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, options);
        var updates = Channel.CreateUnbounded<Update>();
        foreach (string text in commands)
        {
            updates.Writer.TryWrite(new Update
            {
                Message = new Message
                {
                    Id = 1,
                    Chat = new Chat { Id = senderId, Type = ChatType.Private },
                    From = new Telegram.Bot.Types.User { Id = senderId, FirstName = "Test" },
                    Text = text,
                },
            });
        }
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        return replies.Replies;
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetToolAsync(string assemblyPath, string workingDirectory, params string[] args)
    {
        var dotnetPath = Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", "dotnet.exe");
        string fileName = File.Exists(dotnetPath) ? dotnetPath : "dotnet";
        var info = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.GetFullPath(assemblyPath));
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start process.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static StubHttpServer StartStubHttpServer(Func<string, string> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return new StubHttpServer(port, handler);
    }

    private sealed class StubHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public StubHttpServer(int port, Func<string, string> handler)
        {
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add($"{BaseUrl}/");
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token);
                    }
                    catch
                    {
                        break;
                    }
                    string pathAndQuery = ctx.Request.RawUrl ?? "/";
                    byte[] payload = Encoding.UTF8.GetBytes(handler(pathAndQuery));
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = payload.Length;
                    await ctx.Response.OutputStream.WriteAsync(payload);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _listener.Close();
            _loop.Wait(TimeSpan.FromSeconds(2));
            _cts.Dispose();
        }
    }

    private sealed class CaptureReplyHandler : HttpMessageHandler
    {
        public List<string> Replies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            using var json = JsonDocument.Parse(body);
            Replies.Add(json.RootElement.GetProperty("text").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true,"result":{"message_id":1,"date":0,"chat":{"id":1,"type":"private"}}}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
