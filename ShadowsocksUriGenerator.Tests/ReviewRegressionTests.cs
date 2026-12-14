using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Regression tests for defects found while reviewing the SQLite storage migration.</summary>
public class ReviewRegressionTests
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);

    // SSMv1 pull

    [Test]
    public async Task SsmPullPersistsUnlinkedStatsForUnknownOrStatsOnlyUsers()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-ssm-fk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await using var server = await StubHttpServer.StartAsync(path => path switch
            {
                "/ssm" => """{"server":"ss-rust","apiVersion":"1"}""",
                "/ssm/users" => """{"users":[{"username":"alice","uPSK":"alice-psk"}]}""",
                "/ssm/stats?clear=true" => """{"downlinkPackets":10,"downlinkBytes":1000,"uplinkPackets":5,"uplinkBytes":500,"tcpSessions":1,"udpSessions":0,"users":[{"username":"alice","downlinkPackets":4,"downlinkBytes":400,"uplinkPackets":1,"uplinkBytes":100,"tcpSessions":1,"udpSessions":0},{"username":"bob","downlinkPackets":3,"downlinkBytes":300,"uplinkPackets":2,"uplinkBytes":200,"tcpSessions":0,"udpSessions":0},{"username":"deleted-user","downlinkPackets":3,"downlinkBytes":300,"uplinkPackets":2,"uplinkBytes":200,"tcpSessions":0,"udpSessions":0}]}""",
                _ => "{}",
            });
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
                    SsmEndpointExempt = true,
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

    // CLI and rescue tools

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

            var cliAssembly = ToolAssemblyPath("ShadowsocksUriGenerator.CLI", "ss-uri-gen.dll");
            var (exitCode, output) = await RunDotnetToolAsync(cliAssembly, directory, "user", "set-data-limit", "alice", "--per-group", "10G");
            await Assert.That(exitCode).IsEqualTo(0).Because(output);

            var (invalidExitCode, invalidOutput) = await RunDotnetToolAsync(cliAssembly, directory, "user", "set-data-limit", "alice", "--global", "10G", "--groups", "team");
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

            var rescueAssembly = ToolAssemblyPath("ShadowsocksUriGenerator.Rescue.CLI", "ss-uri-gen-rescue.dll");
            var (exitCode, output) = await RunDotnetToolAsync(rescueAssembly, directory, "migrate-json", "--source-dir", directory, "--database", dbPath);

            await Assert.That(exitCode).IsEqualTo(0).Because(output);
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

    // Owner management API

    [Test]
    public async Task CreateNodeRejectsMissingDetailsWithBadRequest()
    {
        await using var fixture = await OwnedApiFixture.CreateAsync();
        var request = JsonSerializer.Deserialize<CreateNodeRequest>("""{"name":"n1"}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        var result = await fixture.Endpoints.CreateNode(fixture.AuthenticatedContext(), 1, request, CancellationToken.None);

        await Assert.That(((IStatusCodeHttpResult)result).StatusCode).IsEqualTo(400);
        await Assert.That(await fixture.Store.ReadAsync(db => db.Nodes.CountAsync())).IsEqualTo(0);
    }

    [Test]
    public async Task SetGroupTypeAuthenticatesBeforeValidatingType()
    {
        await using var fixture = await OwnedApiFixture.CreateAsync();

        var unauthenticated = await fixture.Endpoints.SetGroupType(new DefaultHttpContext(), 1, new GroupTypeRequest("invalid"), CancellationToken.None);
        var invalidType = await fixture.Endpoints.SetGroupType(fixture.AuthenticatedContext(), 1, new GroupTypeRequest("invalid"), CancellationToken.None);

        await Assert.That(((IStatusCodeHttpResult)unauthenticated).StatusCode).IsEqualTo(401);
        await Assert.That(((IStatusCodeHttpResult)invalidType).StatusCode).IsEqualTo(400);
    }

    // Telegram bot

    [Test]
    public async Task TelegramStartEscapesServiceName()
    {
        await using var fixture = await TelegramFixture.CreateAsync();

        string reply = await fixture.SendAsync("/start");

        await Assert.That(reply).Contains(@"Thank you for flying UDA\-Airlines\.v2\.");
    }

    [Test]
    public async Task TelegramListGroupMembersRejectsInvisibleGroup()
    {
        await using var fixture = await TelegramFixture.CreateAsync(usersCanSeeAllGroups: false);

        string reply = await fixture.SendAsync("/list_group_members bobPrivate");

        await Assert.That(reply).Contains("not authorized");
        await Assert.That(reply).DoesNotContain("bob");
    }

    [Test]
    public async Task TelegramListGroupMembersListsVisibleGroup()
    {
        await using var fixture = await TelegramFixture.CreateAsync(usersCanSeeAllGroups: true);

        string reply = await fixture.SendAsync("/list_group_members bobPrivate");

        await Assert.That(reply).Contains(@"\- bob");
    }

    [Test]
    public async Task TelegramDeleteGroupDataUsageUsesTokenizedGroupName()
    {
        await using var fixture = await TelegramFixture.CreateAsync();

        string reply = await fixture.SendAsync("/delete_group_data_usage \"\"\"VIP\"\"\" from=2026-06-01 to=2026-06-02");

        await Assert.That(reply).Contains(@"Deleted 1 traffic sample\(s\) for *""VIP""*");
        await Assert.That(await fixture.Store.ReadAsync(db => db.SsmTrafficSamples.CountAsync(x => x.GroupId == TelegramFixture.QuotedVipGroupId))).IsEqualTo(0);
        await Assert.That(await fixture.Store.ReadAsync(db => db.SsmTrafficSamples.CountAsync(x => x.GroupId == TelegramFixture.VipGroupId))).IsEqualTo(1);
    }

    [Test]
    public async Task TelegramUserDataLimitReplyEscapesHyphen()
    {
        await using var fixture = await TelegramFixture.CreateAsync();

        string reply = await fixture.SendAsync("/get_user_data_limit");

        await Assert.That(reply).Contains(@"Per\-group data limit:");
    }

    [Test]
    public async Task TelegramGroupDataLimitReplyEscapesHyphen()
    {
        await using var fixture = await TelegramFixture.CreateAsync();

        string reply = await fixture.SendAsync("/get_group_data_limit VIP");

        await Assert.That(reply).Contains(@"Per\-user data limit:");
    }

    [Test]
    public async Task TelegramGenerateCredentialsReplyEscapesCommandName()
    {
        await using var fixture = await TelegramFixture.CreateAsync();

        string reply = await fixture.SendAsync("/group_generate_credentials VIP aes-256-gcm alice");

        await Assert.That(reply).Contains(@"/group\_credentials to view the result\.");
    }

    [Test]
    public async Task TelegramReportOmitsRemainingColumnWhenNoLimitIsSet()
    {
        await using var fixture = await TelegramFixture.CreateAsync(usersCanSeeAllGroups: true);

        string reply = await fixture.SendAsync("/report");

        await Assert.That(reply).Contains("*Data usage by group*");
        await Assert.That(reply).Contains("*Data usage by user*");
        await Assert.That(reply).Contains("VIP");
        await Assert.That(reply).Contains("alice");
        await Assert.That(reply).DoesNotContain("Remaining");
    }

    [Test]
    public async Task TelegramReportShowsRemainingColumnWhenAUserLimitIsSet()
    {
        await using var fixture = await TelegramFixture.CreateAsync(usersCanSeeAllGroups: true, aliceDataLimitInBytes: 1UL << 30);

        string reply = await fixture.SendAsync("/report");

        await Assert.That(reply).Contains("*Data usage by user*");
        await Assert.That(reply).Contains("Remaining");
    }

    [Test]
    public async Task MarkdownV2PlaintextEscapeEscapesBackslash()
    {
        await Assert.That(ChatHelper.EscapeMarkdownV2Plaintext(@"abc\_def")).IsEqualTo(@"abc\\\_def");
    }

    [Test]
    public async Task UnlinkWithoutBotSettingsReportsNotLinked()
    {
        await using var fixture = await InMemoryStore.CreateAsync();

        var result = await new OwnedResourceDatabase(fixture.Store.Options).UnlinkAsync(99999);

        await Assert.That(result).IsEqualTo(TelegramAssociationResult.NotLinked);
    }

    // Groups, nodes, traffic and parsing

    [Test]
    public async Task GroupAddMembersIgnoresDuplicateNames()
    {
        await using var fixture = await CreateTeamFixtureAsync();
        var groups = new GroupDatabase(fixture.Store.Options);

        var addResult = await groups.AddMembersAsync("team", ["alice", "alice"], allUsers: false);
        await Assert.That(addResult.Status).IsEqualTo(GroupMembershipBatchStatus.Success);
        await Assert.That(addResult.MissingUsers.Count).IsEqualTo(0);

        await Assert.That(await fixture.Store.ReadAsync(db => db.Memberships.CountAsync(x => x.UserName == "alice"))).IsEqualTo(1);
    }

    [Test]
    public async Task GroupSetCredentialIgnoresDuplicateNames()
    {
        await using var fixture = await CreateTeamFixtureAsync();
        var groups = new GroupDatabase(fixture.Store.Options);

        var credResult = await groups.SetCredentialAsync("team", "aes-256-gcm", "secret", ["bob", "bob"], allUsers: false, generate: false, overwrite: false);
        await Assert.That(credResult.Status).IsEqualTo(GroupCredentialBatchStatus.Success);
        await Assert.That(credResult.Users.Single().Status).IsEqualTo(GroupCredentialUserStatus.Applied);

        var bob = await fixture.Store.ReadAsync(db => db.Memberships.AsNoTracking().SingleAsync(x => x.UserName == "bob"));
        await Assert.That(bob.Method).IsEqualTo("aes-256-gcm");
        await Assert.That(bob.Password).IsEqualTo("secret");
    }

    [Test]
    public async Task OutlineUsageSumsEveryKeyNamedForUserIncludingKeyZero()
    {
        await using var fixture = await CreateTeamFixtureAsync();
        var groups = new GroupDatabase(fixture.Store.Options);
        await groups.AddMembersAsync("team", ["alice"], allUsers: false);
        await fixture.Store.WriteAsync(db =>
        {
            db.OutlineKeys.AddRange(
                new OutlineKeyRecord { GroupId = 1, Position = 0, Id = "0", Name = "alice", Password = "p0", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://0" },
                new OutlineKeyRecord { GroupId = 1, Position = 1, Id = "1", Name = "alice", Password = "p1", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://1" },
                // A non-numeric ID has no usage counter and must not borrow key 0's usage.
                new OutlineKeyRecord { GroupId = 1, Position = 2, Id = "x1", Name = "alice", Password = "p2", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://2" });
            db.OutlineUsage.AddRange(
                new OutlineUsageRecord { GroupId = 1, KeyId = 0, Bytes = 200 },
                new OutlineUsageRecord { GroupId = 1, KeyId = 1, Bytes = 300 });
            return Task.CompletedTask;
        });
        var traffic = new TrafficDatabase(fixture.Store.Options);

        await Assert.That((await groups.ListMembersAsync("team")).Single(x => x.UserName == "alice").BytesUsed).IsEqualTo(500UL);
        await Assert.That(await traffic.GetLifetimeUserBytesAsync(1, "alice")).IsEqualTo(500UL);
        await Assert.That((await traffic.GetUserUsageAsync(1, "alice", TrafficRange.All)).Single().OutlineBytes).IsEqualTo(500UL);
        await Assert.That((await traffic.ListGroupUsageAsync(TrafficRange.All)).Single().Members.Single(x => x.UserName == "alice").OutlineBytes).IsEqualTo(500UL);
    }

    [Test]
    public async Task NodeEditTagsDeduplicatesAddedTags()
    {
        await using var fixture = await CreateTeamFixtureAsync();
        var nodes = new NodeDatabase(fixture.Store.Options);
        await nodes.AddAsync("team", "n1", "example.test", 8388, null, null, null, null, null, ["us"], []);

        // Removals apply before additions, matching NodeDatabase.EditAsync.
        await nodes.EditTagsAsync(["team"], false, ["n1"], false, clear: false, add: ["us", "hk", "hk"], remove: ["us"]);

        var node = await nodes.GetAsync("team", "n1");
        await Assert.That(node!.Tags.Count).IsEqualTo(2);
        await Assert.That(node.Tags).Contains("us");
        await Assert.That(node.Tags.Count(x => x == "hk")).IsEqualTo(1);
    }

    [Test]
    public async Task TrafficRangeDescribeHandlesMinimumExclusiveEnd()
    {
        await Assert.That(TrafficRange.TryParseRange(null, "0001-01-01T00:00:00", out var range)).IsTrue();

        await Assert.That(range.Describe()).Contains("exclusive end");
    }

    [Test]
    public async Task DataLimitStringRejectsMultiplicationOverflow()
    {
        await Assert.That(InteractionHelper.TryParseDataLimitString("16E", out _)).IsFalse();
        await Assert.That(InteractionHelper.TryParseDataLimitString("15E", out ulong fifteenEiB)).IsTrue();
        await Assert.That(fifteenEiB).IsEqualTo(15UL * 1024UL * 1024UL * 1024UL * 1024UL * 1024UL * 1024UL);
    }

    // Schema upgrade

    [Test]
    public async Task UpgradeAsyncRepairsLowercaseGuidUnderWriterLockWhileAnotherWriterIsActive()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-reg-v9-busy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var nodeId = Guid.Parse("00112233-4455-4677-8899-aabbccddeeff");
            await store.WriteAsync(db =>
            {
                db.Groups.Add(new GroupRecord { Id = 1, Name = "g" });
                db.Nodes.Add(new NodeRecord { GroupId = 1, Name = "n1", Uuid = nodeId, Host = "example.test", Port = 8388 });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextGroupId, 2));
                return Task.CompletedTask;
            });

            var dbPath = Path.Combine(directory, ApplicationDatabase.DefaultFileName);
            await using (var raw = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await raw.OpenAsync();
                await using var cmd = raw.CreateCommand();
                cmd.CommandText = "UPDATE Nodes SET Uuid = @u WHERE Name = 'n1'";
                cmd.Parameters.AddWithValue("@u", nodeId.ToString("D").ToLowerInvariant());
                await cmd.ExecuteNonQueryAsync();
            }

            // Another process holds the writer lock for the whole read phase of the upgrade.
            await using var writerConnection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
            await writerConnection.OpenAsync();
            await using var writerTransaction = writerConnection.BeginTransaction(deferred: false);
            await using (var bump = writerConnection.CreateCommand())
            {
                bump.Transaction = writerTransaction;
                bump.CommandText = "UPDATE Revisions SET Revision = Revision + 1 WHERE Id = 1";
                await bump.ExecuteNonQueryAsync();
            }

            var writerStarting = new TransactionStartingSignal();
            var upgradingStore = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>()
                .UseSqlite($"Data Source={dbPath};Default Timeout=30;Pooling=False")
                .AddInterceptors(writerStarting)
                .Options);
            var upgrade = Task.Run(() => upgradingStore.UpgradeAsync());

            // The repair must wait for its own writer transaction. Writing inside the read transaction
            // instead fails with SQLITE_BUSY, which completes the upgrade task first.
            var first = await Task.WhenAny(writerStarting.Starting.Task, upgrade).WaitAsync(ToolTimeout);
            if (first == upgrade)
                await upgrade;
            await Assert.That(writerStarting.Starting.Task.IsCompleted).IsTrue();
            await Assert.That(upgrade.IsCompleted).IsFalse();

            await writerTransaction.CommitAsync();
            await upgrade.WaitAsync(ToolTimeout);

            await Assert.That(await upgradingStore.ReadAsync(db => db.Nodes.AsNoTracking().AnyAsync(x => x.Uuid == nodeId))).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    // Helpers

    private static async Task<InMemoryStore> CreateTeamFixtureAsync()
    {
        var fixture = await InMemoryStore.CreateAsync();
        await new AdminDatabase(fixture.Store.Options).AddUsersAsync(["alice", "bob"]);
        await new GroupDatabase(fixture.Store.Options).AddAsync(["team"], null, false, null, null);
        return fixture;
    }

    /// <summary>Locates a sibling tool built in the same configuration as the test assembly.</summary>
    private static string ToolAssemblyPath(string project, string assembly)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", project, configuration, assembly));
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetToolAsync(string assemblyPath, string workingDirectory, params string[] args)
    {
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException("The tool assembly was not built.", assemblyPath);
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(assemblyPath);
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start process.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(ToolTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException($"{Path.GetFileName(assemblyPath)} did not exit within {ToolTimeout}.{Environment.NewLine}{await stdout}{await stderr}");
        }
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>Keeps an in-memory SQLite database alive for the lifetime of a test.</summary>
    private sealed class InMemoryStore : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private InMemoryStore(SqliteConnection connection, StorageDatabase store)
        {
            _connection = connection;
            Store = store;
        }

        public StorageDatabase Store { get; }

        public static async Task<InMemoryStore> CreateAsync(Func<StorageContext, Task>? seed = null)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
            await store.InitializeAsync();
            if (seed is not null)
                await store.WriteAsync(seed);
            return new(connection, store);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private sealed class OwnedApiFixture : IAsyncDisposable
    {
        private readonly InMemoryStore _database;
        private readonly string _token;

        private OwnedApiFixture(InMemoryStore database, string token)
        {
            _database = database;
            _token = token;
            Endpoints = new OwnedResourceEndpoints(
                database.Store.Options,
                new ManagementCredentials(new ConfigurationBuilder().Build().GetSection("Management")),
                NullLogger<OwnedResourceEndpoints>.Instance);
        }

        public StorageDatabase Store => _database.Store;

        public OwnedResourceEndpoints Endpoints { get; }

        public static async Task<OwnedApiFixture> CreateAsync()
        {
            var database = await InMemoryStore.CreateAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-secret" });
                db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", OwnerUserId = 1 });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 2).SetProperty(x => x.NextGroupId, 2));
                return Task.CompletedTask;
            });
            var (token, hash) = ManagementToken.Generate();
            await new ManagementTokenStore(database.Store.Options).CreateAsync("alice", "primary", hash);
            return new(database, token);
        }

        public DefaultHttpContext AuthenticatedContext()
        {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "https";
            context.Features.Set(new OriginalTransport(true, IPAddress.Loopback));
            context.Request.Headers.Authorization = $"Bearer {_token}";
            return context;
        }

        public ValueTask DisposeAsync() => _database.DisposeAsync();
    }

    /// <summary>A linked user alice (Telegram ID 1) who owns VIP and "VIP"; bob owns the private group bobPrivate.</summary>
    private sealed class TelegramFixture : IAsyncDisposable
    {
        public const int VipGroupId = 2;
        public const int QuotedVipGroupId = 3;
        private const long AliceTelegramId = 1;
        private readonly InMemoryStore _database;
        private readonly BotConfig _botConfig;

        private TelegramFixture(InMemoryStore database, BotConfig botConfig)
        {
            _database = database;
            _botConfig = botConfig;
        }

        public StorageDatabase Store => _database.Store;

        public static async Task<TelegramFixture> CreateAsync(bool usersCanSeeAllGroups = false, ulong aliceDataLimitInBytes = 0)
        {
            var database = await InMemoryStore.CreateAsync(db =>
            {
                db.Users.AddRange(
                    new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id", DataLimitInBytes = aliceDataLimitInBytes, PerGroupDataLimitInBytes = 1024 },
                    new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
                db.Groups.AddRange(
                    new GroupRecord { Id = 1, Name = "bobPrivate", IsPublic = false, OwnerUserId = 2 },
                    new GroupRecord { Id = VipGroupId, Name = "VIP", OwnerUserId = 1, PerUserDataLimitInBytes = 2048 },
                    new GroupRecord { Id = QuotedVipGroupId, Name = "\"VIP\"", OwnerUserId = 1 });
                db.Memberships.AddRange(
                    new MembershipRecord { UserName = "bob", GroupId = 1 },
                    new MembershipRecord { UserName = "alice", GroupId = VipGroupId });
                var collectedAt = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
                db.SsmTrafficSamples.AddRange(
                    new SsmTrafficSampleRecord { GroupId = VipGroupId, CollectedAt = collectedAt, DownlinkBytes = 100 },
                    new SsmTrafficSampleRecord { GroupId = QuotedVipGroupId, CollectedAt = collectedAt, DownlinkBytes = 200 });
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 3).SetProperty(x => x.NextGroupId, 4));
                return Task.CompletedTask;
            });
            await new TelegramStore(database.Store.Options).LinkByUserIdAsync(AliceTelegramId, 1);
            var botConfig = new BotConfig
            {
                ServiceName = "UDA-Airlines.v2",
                UsersCanSeeAllUsers = true,
                UsersCanSeeAllGroups = usersCanSeeAllGroups,
                UsersCanSeeGroupDataUsage = true,
                UsersCanSeeGroupDataLimit = true,
            };
            return new(database, botConfig);
        }

        /// <summary>Handles one command from alice in a private chat and returns the single reply text.</summary>
        public async Task<string> SendAsync(string command)
        {
            var replies = new CaptureReplyHandler();
            using var http = new HttpClient(replies);
            var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
            var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, Store.Options, _botConfig);
            var updates = Channel.CreateUnbounded<Update>();
            updates.Writer.TryWrite(new Update
            {
                Message = new Message
                {
                    Id = 1,
                    Chat = new Chat { Id = AliceTelegramId, Type = ChatType.Private },
                    From = new Telegram.Bot.Types.User { Id = AliceTelegramId, FirstName = "Test" },
                    Text = command,
                },
            });
            updates.Writer.Complete();
            await handler.RunAsync(updates.Reader);
            return replies.Replies.Single();
        }

        public ValueTask DisposeAsync() => _database.DisposeAsync();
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

    /// <summary>Signals when EF Core is about to begin a transaction on the intercepted context.</summary>
    private sealed class TransactionStartingSignal : DbTransactionInterceptor
    {
        public TaskCompletionSource Starting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result)
        {
            Starting.TrySetResult();
            return result;
        }

        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            Starting.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>A loopback HTTP stub on a port chosen by Kestrel, so no port is reserved ahead of binding.</summary>
    private sealed class StubHttpServer : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private StubHttpServer(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public string BaseUrl { get; }

        public static async Task<StubHttpServer> StartAsync(Func<string, string> handler)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            app.Run(context =>
            {
                context.Response.ContentType = "application/json";
                return context.Response.WriteAsync(handler($"{context.Request.Path}{context.Request.QueryString}"), context.RequestAborted);
            });
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
            return new(app, address.TrimEnd('/'));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
