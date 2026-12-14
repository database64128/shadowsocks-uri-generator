using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Chatbot.Telegram.LongPolling;
using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.SSMv1;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class Pr305ReviewRegressionTests
{
    // Server & Security

    [Test]
    public async Task ManagementCredentialsRejectsTlsBackendDowngradedByTrustedProxy()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Management:TrustedProxies:0"] = "127.0.0.1" })
            .Build();
        var credentials = new ManagementCredentials(config.GetSection("Management"));

        var context = new DefaultHttpContext();
        context.Features.Set(new OriginalTransport(IsHttps: true, RemoteAddress: IPAddress.Loopback));
        context.Request.Scheme = "http"; // ForwardedHeadersMiddleware set X-Forwarded-Proto: http
        await Assert.That(credentials.IsSecure(context)).IsFalse();

        context.Request.Scheme = "https";
        await Assert.That(credentials.IsSecure(context)).IsTrue();

        var untrusted = new DefaultHttpContext();
        untrusted.Features.Set(new OriginalTransport(IsHttps: true, RemoteAddress: IPAddress.Parse("198.51.100.10")));
        untrusted.Request.Scheme = "http";
        await Assert.That(credentials.IsSecure(untrusted)).IsTrue();
    }

    [Test]
    [Arguments("https://127.0.0.1./")]
    [Arguments("https://169.254.169.254./latest/meta-data/")]
    [Arguments("https://10.0.0.1./ssm")]
    public async Task Ssmv1PolicyRejectsTrailingDotPrivateIpv4Literals(string baseUri)
    {
        await Assert.That(SSMv1EndpointPolicy.IsAllowedOwnedBaseUri(new Uri(baseUri))).IsFalse();
    }

    [Test]
    public async Task SetSsmv1PreservesPercentEncodedPath()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice-secret" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", OwnerUserId = 1 });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 2).SetProperty(x => x.NextGroupId, 2));
            return Task.CompletedTask;
        });

        var owned = new OwnedResourceDatabase(fixture.Store.Options);
        var result = await owned.SetSsmv1Async(1, 1, "https://ssm.example.com/a%2Fb/", ShadowsocksMethods.DefaultSsmv1ServerMethod);
        await Assert.That(result).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That((await fixture.Store.FindGroupAsync("alpha"))!.SsmBaseUri).IsEqualTo("https://ssm.example.com/a%2Fb/");
    }

    [Test]
    public async Task OnlineConfigLookupMatchesTagsCaseInsensitively()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice-secret" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha" });
            db.Memberships.Add(new MembershipRecord { UserName = "alice", GroupId = 1, Method = "aes-256-gcm", Password = "secret" });
            db.Nodes.Add(new NodeRecord { GroupId = 1, Name = "n1", Uuid = Guid.CreateVersion7(), Host = "example.com", Port = 8388 });
            db.NodeValues.Add(new NodeValueRecord { GroupId = 1, NodeName = "n1", IsIdentityPsk = false, Position = 0, Value = "US-West" });
            return Task.CompletedTask;
        });

        var lookup = await new OnlineConfigDatabase(fixture.Store.Options).LookupAsync("alice-secret", [], ["us-west"], [], []);
        await Assert.That(lookup.Status).IsEqualTo(OnlineConfigLookupStatus.Success);
        await Assert.That(lookup.Servers!.Count).IsEqualTo(1);
        await Assert.That(lookup.Servers[0].Name).IsEqualTo("n1");
    }

    [Test]
    public async Task TelegramWebhookReturns415ForNonJsonAnd400ForInvalidCharset()
    {
        string secret = new('a', 32);
        var auth = new WebhookAuthentication(secret);
        var channel = Channel.CreateBounded<Update>(4);
        var endpoint = new TelegramWebhookEndpoint(auth, channel.Writer, NullLogger.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTelegramWebhookJsonOptions();
        await using var provider = services.BuildServiceProvider();

        DefaultHttpContext MakeContext(string contentType, string body)
        {
            var ctx = new DefaultHttpContext { RequestServices = provider };
            ctx.Request.Headers["X-Telegram-Bot-Api-Secret-Token"] = secret;
            ctx.Request.ContentType = contentType;
            ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            return ctx;
        }

        var nonJson = await endpoint.HandleAsync(MakeContext("text/plain", "{}"), CancellationToken.None);
        var nonJsonHttp = new DefaultHttpContext { RequestServices = provider };
        await nonJson.ExecuteAsync(nonJsonHttp);
        await Assert.That(nonJsonHttp.Response.StatusCode).IsEqualTo(StatusCodes.Status415UnsupportedMediaType);

        var badCharset = await endpoint.HandleAsync(MakeContext("application/json; charset=not-a-real-charset", "{}"), CancellationToken.None);
        var badCharsetHttp = new DefaultHttpContext { RequestServices = provider };
        await badCharset.ExecuteAsync(badCharsetHttp);
        await Assert.That(badCharsetHttp.Response.StatusCode).IsEqualTo(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task OwnedResourceEndpointsLogsResolvedClientIpAndUnauthorizedAttempts()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Management:TrustedProxies:0"] = "127.0.0.1" })
            .Build();
        var credentials = new ManagementCredentials(config.GetSection("Management"));
        var logger = new RecordingLogger<OwnedResourceEndpoints>();
        var endpoints = new OwnedResourceEndpoints(fixture.Store.Options, credentials, logger);

        var ctx = new DefaultHttpContext();
        ctx.Request.Method = HttpMethods.Post;
        ctx.Features.Set(new OriginalTransport(IsHttps: false, RemoteAddress: IPAddress.Loopback));
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.42");

        _ = await endpoints.CreateGroup(ctx, new CreateGroupRequest("alpha"), CancellationToken.None);
        await Assert.That(logger.Messages.Count).IsEqualTo(1);
        await Assert.That(logger.Messages[0]).Contains("203.0.113.42");
        await Assert.That(logger.Messages[0]).Contains("unauthorized");
    }

    // Storage, Sync & Data Limits

    [Test]
    public async Task GroupDatabaseDefaultsSsmServerMethodAndClearsSamplesOnUnset()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        var groups = new GroupDatabase(fixture.Store.Options);

        await groups.AddAsync(["alpha"], null, false, new Uri("http://127.0.0.1:6001"), null);
        var alpha = await fixture.Store.FindGroupAsync("alpha");
        await Assert.That(alpha!.SsmServerMethod).IsEqualTo(ShadowsocksMethods.DefaultSsmv1ServerMethod);

        await fixture.Store.WriteAsync(db =>
        {
            db.SsmTrafficSamples.Add(new SsmTrafficSampleRecord { GroupId = alpha.Id, CollectedAt = DateTimeOffset.UtcNow, DownlinkBytes = 100 });
            return Task.CompletedTask;
        });

        await groups.EditAsync(["alpha"], null, null, null, null, unsetOwner: false, unsetSsmv1BaseUri: true);
        await Assert.That(await fixture.Store.ReadAsync(db => db.SsmTrafficSamples.CountAsync())).IsEqualTo(0);

        await groups.EditAsync(["alpha"], null, null, new Uri("http://127.0.0.1:6002"), null, unsetOwner: false, unsetSsmv1BaseUri: false);
        await Assert.That((await fixture.Store.FindGroupAsync("alpha"))!.SsmServerMethod).IsEqualTo(ShadowsocksMethods.DefaultSsmv1ServerMethod);
    }

    [Test]
    public async Task GroupListMembersSumsSplitSsmBucketsAndHonorsUserPerGroupLimit()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "a", PerGroupDataLimitInBytes = 1000 });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", PerUserDataLimitInBytes = 5000 });
            db.Memberships.Add(new MembershipRecord { UserName = "alice", GroupId = 1, Method = "aes-256-gcm", Password = "pw" });
            var sample = new SsmTrafficSampleRecord { GroupId = 1, CollectedAt = DateTimeOffset.UtcNow, DownlinkBytes = 800 };
            sample.Users.Add(new SsmUserTrafficSampleRecord { UserName = "alice", UserId = 1, DownlinkBytes = 100 });
            sample.Users.Add(new SsmUserTrafficSampleRecord { UserName = "alice-old", UserId = 1, DownlinkBytes = 200 });
            // Unlinked sample with UserId == null must NOT be attributed to user ID 1.
            sample.Users.Add(new SsmUserTrafficSampleRecord { UserName = "alice", UserId = null, DownlinkBytes = 500 });
            db.SsmTrafficSamples.Add(sample);
            return Task.CompletedTask;
        });

        var members = await new GroupDatabase(fixture.Store.Options).ListMembersAsync("alpha");
        await Assert.That(members.Single().BytesUsed).IsEqualTo(300UL);
        await Assert.That(members.Single().BytesRemaining).IsEqualTo(700UL);

        var userUsage = await new TrafficDatabase(fixture.Store.Options).GetUserUsageAsync(1, "alice", TrafficRange.All);
        await Assert.That(userUsage.Single().DataLimitInBytes).IsEqualTo(1000UL);
        await Assert.That(userUsage.Single().BytesRemaining).IsEqualTo(700UL);
    }

    [Test]
    public async Task OutlineAssociateDeployPullRotatePreserveKeyZeroAndAvoidZeroLimitOutage()
    {
        var requests = new List<string>();
        var keys = new List<object>
        {
            new { id = "0", name = "admin", password = "p0", port = 8388, method = "chacha20-ietf-poly1305", accessUrl = "ss://0" },
            new { id = "1", name = "alice", password = "p1", port = 8388, method = "chacha20-ietf-poly1305", accessUrl = "ss://1" },
        };
        int nextKeyId = 2;

        await using var server = await StubServer.StartAsync(async ctx =>
        {
            string entry = $"{ctx.Request.Method} {ctx.Request.Path}";
            string body = await new StreamReader(ctx.Request.Body).ReadToEndAsync();
            requests.Add(string.IsNullOrEmpty(body) ? entry : $"{entry} {body}");
            ctx.Response.ContentType = "application/json";
            if (entry == "GET /server")
            {
                await ctx.Response.WriteAsync("""{"name":"out","serverId":"00000000-0000-0000-0000-000000000001","metricsEnabled":false,"createdTimestampMs":1700000000000,"version":"1.0","portForNewAccessKeys":8388,"hostnameForAccessKeys":"example.com"}""");
                return;
            }
            if (entry == "GET /access-keys")
            {
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { accessKeys = keys }));
                return;
            }
            if (entry == "GET /metrics/transfer")
            {
                await ctx.Response.WriteAsync("""{"bytesTransferredByUserId":{"0":100,"1":200,"99":500}}""");
                return;
            }
            if (entry == "POST /access-keys")
            {
                string id = (nextKeyId++).ToString();
                var created = new { id, name = "", password = $"pw-{id}", port = 8388, method = "chacha20-ietf-poly1305", accessUrl = $"ss://{id}" };
                keys.Add(created);
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(created));
                return;
            }
            if (ctx.Request.Method == "DELETE" && ctx.Request.Path.Value!.StartsWith("/access-keys/", StringComparison.Ordinal))
            {
                string id = ctx.Request.Path.Value["/access-keys/".Length..].Split('/')[0];
                keys.RemoveAll(k => JsonSerializer.SerializeToElement(k).GetProperty("id").GetString() == id);
                ctx.Response.StatusCode = 204;
                return;
            }
            ctx.Response.StatusCode = 204;
        });

        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Id = 1, Name = "alice", DeliverySecret = "a", PerGroupDataLimitInBytes = 2048 },
                new UserRecord { Id = 2, Name = "bob", DeliverySecret = "b" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", PerUserDataLimitInBytes = 0 });
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 3).SetProperty(x => x.NextGroupId, 2));
            return Task.CompletedTask;
        });

        var sync = new GroupSyncDatabase(fixture.Store.Options);
        // Malformed API key returns InvalidApiKey instead of NRE.
        var badKeyResult = await sync.AssociateOutlineServerAsync("alpha", "{}", false, null, true);
        await Assert.That(badKeyResult.Status).IsEqualTo(OutlineAssociationStatus.InvalidApiKey);
        await Assert.That(badKeyResult.Detail).Contains("apiUrl");

        string apiKey = JsonSerializer.Serialize(new { apiUrl = $"http://127.0.0.1:{server.Port}" });
        var assocResult = await sync.AssociateOutlineServerAsync("alpha", apiKey, applyDefaultUser: false, defaultUser: null, applyDataLimit: true);
        await Assert.That(assocResult.Status).IsEqualTo(OutlineAssociationStatus.Success);
        // Must NEVER send PUT /server/access-key-data-limit with 0 bytes!
        await Assert.That(requests.Any(r => r.Contains("/server/access-key-data-limit", StringComparison.Ordinal) && r.Contains("\"bytes\":0", StringComparison.Ordinal))).IsFalse();
        // Existing local user alice is enrolled on pull, and deleted key 99 usage is preserved.
        await Assert.That(await fixture.Store.FindMembershipAsync("alice", "alpha")).IsNotNull();
        await Assert.That(await fixture.Store.ReadAsync(db => db.OutlineUsage.AnyAsync(x => x.KeyId == 99 && x.Bytes == 500))).IsTrue();

        // Deploy with group PerUserDataLimitInBytes = 4096 and user PerGroupDataLimitInBytes = 2048 (alice) / 0 (bob).
        await fixture.Store.WriteAsync(async db =>
        {
            var g = await db.Groups.SingleAsync(x => x.Id == 1);
            g.PerUserDataLimitInBytes = 4096;
            db.Memberships.Add(new MembershipRecord { UserName = "bob", GroupId = 1 });
        });
        requests.Clear();
        var deployReport = await sync.SyncAsync(["alpha"], pull: false);
        await Assert.That(deployReport.FailedGroups.Count).IsEqualTo(0);
        // Key "0" must still be present in OutlineKeys after deploy!
        await Assert.That(await fixture.Store.ReadAsync(db => db.OutlineKeys.AnyAsync(x => x.GroupId == 1 && x.Id == "0"))).IsTrue();
        // Alice gets per-key limit 2048 (from User.PerGroupDataLimitInBytes), bob does NOT get 4096 stamped as per-key limit.
        await Assert.That(requests.Any(r => r.StartsWith("PUT /access-keys/1/data-limit", StringComparison.Ordinal) && r.Contains("2048", StringComparison.Ordinal))).IsTrue();
        await Assert.That(requests.Any(r => r.Contains("/data-limit", StringComparison.Ordinal) && r.Contains("4096", StringComparison.Ordinal) && r.StartsWith("PUT /access-keys/", StringComparison.Ordinal))).IsFalse();

        // Rotate only alice: key "0" preserved.
        var rotateReport = await sync.RotatePasswordsAsync(allGroups: false, ["alpha"], ["alice"]);
        await Assert.That(rotateReport.Failures.Count).IsEqualTo(0);
        await Assert.That(await fixture.Store.ReadAsync(db => db.OutlineKeys.AnyAsync(x => x.GroupId == 1 && x.Id == "0"))).IsTrue();
    }

    [Test]
    public async Task PullGroupPersistsClearedSsmStatsEvenWhenOutlineFails()
    {
        await using var ssmServer = await StubServer.StartAsync(async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            string path = $"{ctx.Request.Method} {ctx.Request.Path}{ctx.Request.QueryString}";
            await ctx.Response.WriteAsync(path switch
            {
                "GET /ssm" => """{"server":"ss-rust","apiVersion":"1"}""",
                "GET /ssm/users" => """{"users":[{"username":"alice","uPSK":"psk1"}]}""",
                "GET /ssm/stats?clear=true" => """{"downlinkPackets":1,"downlinkBytes":512,"uplinkPackets":1,"uplinkBytes":256,"tcpSessions":1,"udpSessions":0,"users":[{"username":"alice","downlinkPackets":1,"downlinkBytes":512,"uplinkPackets":1,"uplinkBytes":256,"tcpSessions":1,"udpSessions":0}]}""",
                _ => "{}",
            });
        });
        await using var brokenOutline = await StubServer.StartAsync(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        });

        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "a" });
            db.Groups.Add(new GroupRecord
            {
                Id = 1,
                Name = "dual",
                OutlineApiUrl = $"http://127.0.0.1:{brokenOutline.Port}",
                SsmBaseUri = $"http://127.0.0.1:{ssmServer.Port}/ssm",
                SsmEndpointExempt = true,
                SsmServerMethod = ShadowsocksMethods.DefaultSsmv1ServerMethod,
            });
            return Task.CompletedTask;
        });

        var report = await new GroupSyncDatabase(fixture.Store.Options).SyncAsync(["dual"], pull: true);
        await Assert.That(report.FailedGroups).Contains("dual");
        // SSM traffic sample was still persisted despite Outline failing!
        await Assert.That(await fixture.Store.ReadAsync(db => db.SsmTrafficSamples.CountAsync())).IsEqualTo(1);
    }

    // Telegram Bot

    [Test]
    public async Task TelegramDeleteGroupDataUsageRejectsMissingOrEmptyBounds()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await SeedBotFixtureAsync(fixture.Store);
        await fixture.Store.WriteAsync(db =>
        {
            db.SsmTrafficSamples.Add(new SsmTrafficSampleRecord { GroupId = 1, CollectedAt = DateTimeOffset.UtcNow.AddDays(-1), DownlinkBytes = 100 });
            return Task.CompletedTask;
        });

        var replies = await RunBotAsync(fixture.Store, new BotConfig(),
            (1, ChatType.Private, "/delete_group_data_usage alpha"),
            (1, ChatType.Private, "/delete_group_data_usage alpha from= to=2026-06-02"));

        await Assert.That(replies[0]).Contains("Both from and to are required");
        await Assert.That(replies[1]).Contains("Invalid range");
        await Assert.That(await fixture.Store.ReadAsync(db => db.SsmTrafficSamples.CountAsync())).IsEqualTo(1);
    }

    [Test]
    public async Task TelegramHidesInvisiblePrivateGroupsInUserUsageLimitsAndOracles()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await SeedBotFixtureAsync(fixture.Store);
        await fixture.Store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Id = 2, Name = "secretGroup", OwnerUserId = 2 });
            db.Memberships.Add(new MembershipRecord { UserName = "bob", GroupId = 2, DataLimitInBytes = 1024 });
            return Task.CompletedTask;
        });

        var config = new BotConfig
        {
            UsersCanSeeAllUsers = true,
            UsersCanSeeAllGroups = false,
            UsersCanSeeGroupDataUsage = true,
            UsersCanSeeGroupDataLimit = true,
        };
        var replies = await RunBotAsync(fixture.Store, config,
            (1, ChatType.Private, "/get_user_data_usage bob"),
            (1, ChatType.Private, "/get_user_data_limit bob"),
            (1, ChatType.Private, "/get_group_data_usage secretGroup"),
            (1, ChatType.Private, "/get_group_data_usage nonexistentGroup"),
            (1, ChatType.Private, "/get_group_data_limit secretGroup"),
            (1, ChatType.Private, "/get_group_data_limit nonexistentGroup"),
            (1, ChatType.Private, "/list_group_members secretGroup"),
            (1, ChatType.Private, "/list_group_members nonexistentGroup"),
            (1, ChatType.Private, "/get_ss_links secretGroup"),
            (1, ChatType.Private, "/get_ss_links nonexistentGroup"));

        await Assert.That(replies[0]).DoesNotContain("secretGroup");
        await Assert.That(replies[1]).DoesNotContain("secretGroup");
        // Oracle closed: existing invisible group and nonexistent group produce identical responses.
        await Assert.That(replies[2]).IsEqualTo(replies[3]);
        await Assert.That(replies[4]).IsEqualTo(replies[5]);
        await Assert.That(replies[6]).IsEqualTo(replies[7]);
        await Assert.That(replies[8]).IsEqualTo(replies[9]);
    }

    [Test]
    public async Task TrafficDatabaseMatchesSsmSamplesStrictlyByUserId()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await fixture.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice-1" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha" });
            db.Memberships.Add(new MembershipRecord { UserName = "alice", GroupId = 1 });
            var sample = new SsmTrafficSampleRecord
            {
                GroupId = 1,
                CollectedAt = DateTimeOffset.UtcNow.AddHours(-1),
                DownlinkBytes = 500,
                UplinkBytes = 100,
            };
            sample.Users.Add(new SsmUserTrafficSampleRecord
            {
                UserName = "alice",
                UserId = 1,
                DownlinkBytes = 500,
                UplinkBytes = 100,
            });
            db.SsmTrafficSamples.Add(sample);
            db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 2).SetProperty(x => x.NextGroupId, 2));
            return Task.CompletedTask;
        });

        var admin = new AdminDatabase(fixture.Store.Options);
        var removed = await admin.RemoveUsersAsync(["alice"]);
        await Assert.That(removed.Single().Changed).IsTrue();

        var recreated = await admin.AddUsersAsync(["alice"]);
        await Assert.That(recreated.Single().Changed).IsTrue();
        var newAlice = await admin.GetUserAsync("alice");
        await Assert.That(newAlice!.Id).IsEqualTo(2);
        await admin.JoinGroupAsync("alice", "alpha");

        var trafficDb = new TrafficDatabase(fixture.Store.Options);
        await Assert.That((await trafficDb.GetSsmUserAsync(newAlice.Id, TrafficRange.All)).Count).IsEqualTo(0);
        await Assert.That(await trafficDb.GetLifetimeUserBytesAsync(newAlice.Id, newAlice.Name)).IsEqualTo(0UL);
        var userUsage = await trafficDb.GetUserUsageAsync(newAlice.Id, newAlice.Name, TrafficRange.All);
        await Assert.That(userUsage.Single().TotalBytes).IsEqualTo(0UL);
        await Assert.That(userUsage.Single().LifetimeBytesUsed).IsEqualTo(0UL);

        var groupUsage = (await trafficDb.ListGroupUsageAsync(TrafficRange.All)).Single();
        await Assert.That(groupUsage.TotalBytes).IsEqualTo(600UL);
        var memberRow = groupUsage.Members.Single(x => x.UserName == "alice");
        await Assert.That(memberRow.TotalBytes).IsEqualTo(0UL);
        await Assert.That(memberRow.LifetimeBytesUsed).IsEqualTo(0UL);

        var members = await new GroupDatabase(fixture.Store.Options).ListMembersAsync("alpha");
        await Assert.That(members.Single(x => x.UserName == "alice").BytesUsed).IsEqualTo(0UL);
    }

    [Test]
    public async Task TelegramOwnerCanListMembersInGroupChatAndFlagParsingIgnoresGroupName()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await SeedBotFixtureAsync(fixture.Store);
        await fixture.Store.WriteAsync(db =>
        {
            db.Groups.Add(new GroupRecord { Id = 2, Name = "--all", OwnerUserId = 1 });
            return Task.CompletedTask;
        });

        var replies = await RunBotAsync(fixture.Store, new BotConfig { UsersCanSeeAllUsers = false },
            (1, ChatType.Group, "/list_group_members alpha"),
            (1, ChatType.Private, "/group_generate_credentials --all aes-256-gcm alice"));

        await Assert.That(replies[0]).Contains("Group: alpha");
        await Assert.That(replies[1]).Contains("Credentials generated");
        // Only alice got a credential in group "--all", NOT bob!
        await Assert.That(await fixture.Store.FindMembershipAsync("alice", "--all")).IsNotNull();
        await Assert.That(await fixture.Store.FindMembershipAsync("bob", "--all")).IsNull();
    }

    [Test]
    public async Task TelegramCommandParsingSupportsQuotedEmptyTokensSpacesAndCaseInsensitiveMention()
    {
        await Assert.That(CommandArguments.TryTokenize("\"\"", out var tokens, out _)).IsTrue();
        await Assert.That(tokens.Count).IsEqualTo(1);
        await Assert.That(tokens[0]).IsEqualTo("");

        var (cmd1, arg1) = ChatHelper.ParseMessageIntoCommandAndArgument("/start@EXAMPLEBOT\nhello", "examplebot");
        await Assert.That(cmd1).IsEqualTo("start");
        await Assert.That(arg1).IsEqualTo("hello");

        var (cmd2, _) = ChatHelper.ParseMessageIntoCommandAndArgument("/start@", "examplebot");
        await Assert.That(cmd2).IsNull();

        await using var fixture = await InMemoryStore.CreateAsync();
        var regToken = await new RegistrationTokenStore(fixture.Store.Options).IssueRegistrationAsync();
        var replies = await RunBotAsync(fixture.Store, new BotConfig { AllowChatAssociation = true },
            (99, ChatType.Private, $"/register \"John Doe\" {regToken.Token}"));
        await Assert.That(replies[0]).Contains("Registration complete");
        await Assert.That(await fixture.Store.FindUserAsync("John Doe")).IsNotNull();
    }

    [Test]
    public async Task TelegramGetSsLinksFallsBackToDocumentWhenLong()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        await SeedBotFixtureAsync(fixture.Store);
        await fixture.Store.WriteAsync(db =>
        {
            db.Memberships.Add(new MembershipRecord { UserName = "alice", GroupId = 1, Method = "aes-256-gcm", Password = "super-secret-password" });
            for (int i = 0; i < 60; i++)
                db.Nodes.Add(new NodeRecord { GroupId = 1, Name = $"long-node-name-number-{i:D3}", Uuid = Guid.CreateVersion7(), Host = $"node-{i:D3}.very-long-example-domain.test", Port = 8388 });
            return Task.CompletedTask;
        });

        var methods = new List<string>();
        using var http = new HttpClient(new DelegateHandler(req =>
        {
            methods.Add(req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json"),
            };
        }));
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, fixture.Store.Options);
        var updates = Channel.CreateUnbounded<Update>();
        updates.Writer.TryWrite(new Update { Message = new Message { Id = 1, Chat = new Chat { Id = 1, Type = ChatType.Private }, From = new Telegram.Bot.Types.User { Id = 1, FirstName = "A" }, Text = "/get_ss_links" } });
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        await Assert.That(methods.Any(m => m.EndsWith("sendDocument", StringComparison.OrdinalIgnoreCase))).IsTrue();
    }

    [Test]
    public async Task LongPollingBotServiceStopsCleanlyWithoutChannelClosedWarning()
    {
        await using var fixture = await InMemoryStore.CreateAsync();
        var logger = new RecordingLogger<LongPollingBotService>();
        using var http = new HttpClient(new DelegateHandler(async (req, ct) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("getUpdates", StringComparison.OrdinalIgnoreCase))
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            string result = path.EndsWith("getMe", StringComparison.OrdinalIgnoreCase)
                ? "{\"id\":1,\"is_bot\":true,\"first_name\":\"B\",\"username\":\"examplebot\"}"
                : "true";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{{\"ok\":true,\"result\":{result}}}", Encoding.UTF8, "application/json") };
        }));
        var bot = new LongPollingBotService(
            logger,
            new StaticOptionsMonitor<BotConfig>(new BotConfig { BotToken = "123456:placeholder" }),
            new FakeClientFactory(http),
            fixture.Store.Options);

        await bot.StartAsync(CancellationToken.None);
        await bot.StopAsync(CancellationToken.None);
        await Assert.That(logger.Messages.Any(m => m.Contains("Failed to get updates", StringComparison.Ordinal))).IsFalse();
    }

    // CLI & Rescue CLI

    [Test]
    public async Task CliFixesReturnCodesClearTagsWithAddTagsAndOutlineUsageTables()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-pr305-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await RunCli(directory, "user", "add", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await RunCli(directory, "group", "add", "alpha")).ExitCode).IsEqualTo(0);
            await Assert.That((await RunCli(directory, "node", "add", "alpha", "n1", "example.com", "8388", "--tags", "old")).ExitCode).IsEqualTo(0);

            // --clear-tags + --add-tags replaces tags cleanly
            await Assert.That((await RunCli(directory, "node", "edit", "alpha", "n1", "--clear-tags", "--add-tags", "fresh")).ExitCode).IsEqualTo(0);
            var node = await new NodeDatabase(store.Options).GetAsync("alpha", "n1");
            await Assert.That(node!.Tags.ToArray()).IsEquivalentTo(["fresh"]);

            // Invalid --owner on node edit fails with exit code 1 instead of silently discarding edits with 0
            var badOwnerEdit = await RunCli(directory, "node", "edit", "alpha", "n1", "--host", "changed.example.com", "--owner", "nobody");
            await Assert.That(badOwnerEdit.ExitCode).IsEqualTo(1);
            await Assert.That((await new NodeDatabase(store.Options).GetAsync("alpha", "n1"))!.Host).IsEqualTo("example.com");

            // Missing user / group disambiguation
            var badJoin = await RunCli(directory, "user", "join", "nobody", "alpha");
            await Assert.That(badJoin.ExitCode).IsEqualTo(1);
            await Assert.That(badJoin.Output).Contains("User not found: nobody");

            var badLeave = await RunCli(directory, "user", "leave", "alice", "nogroup");
            await Assert.That(badLeave.ExitCode).IsEqualTo(1);
            await Assert.That(badLeave.Output).Contains("Group not found: nogroup");

            var badRemoveCred = await RunCli(directory, "user", "remove-credentials", "nobody", "alpha");
            await Assert.That(badRemoveCred.ExitCode).IsEqualTo(1);

            // group add-credential with 2 missing users must not say group doesn't exist
            var badGroupCred = await RunCli(directory, "group", "add-credential", "alpha", "aes-256-gcm", "pass", "missing1", "missing2");
            await Assert.That(badGroupCred.ExitCode).IsEqualTo(1);
            await Assert.That(badGroupCred.Output).DoesNotContain("Group alpha doesn't exist");
            await Assert.That(badGroupCred.Output).Contains("missing1");

            // group delete-ssm-traffic on nonexistent group exits 1
            var badTrafficDelete = await RunCli(directory, "group", "delete-ssm-traffic", "nogroup", "--from", "2026-01-01", "--to", "2026-01-02");
            await Assert.That(badTrafficDelete.ExitCode).IsEqualTo(1);

            // group get-data-limit shows custom limits table
            await Assert.That((await RunCli(directory, "user", "join", "alice", "alpha")).ExitCode).IsEqualTo(0);
            await Assert.That((await RunCli(directory, "group", "set-data-limit", "alpha", "--per-user", "10G", "--usernames", "alice")).ExitCode).IsEqualTo(0);
            var groupLimits = await RunCli(directory, "group", "get-data-limit", "alpha");
            await Assert.That(groupLimits.ExitCode).IsEqualTo(0);
            await Assert.That(groupLimits.Output).Contains("Custom Data Limit");
            await Assert.That(groupLimits.Output).Contains("alice");

            // Outline usage appears in user/group get-data-usage tables (not 0 B)
            await store.WriteAsync(db =>
            {
                db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = 1, Position = 0, Id = "1", Name = "alice", Password = "p", Port = 8388, Method = "chacha20-ietf-poly1305", AccessUrl = "ss://1" });
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = 1, KeyId = 1, Bytes = 1024UL * 1024UL });
                return Task.CompletedTask;
            });
            var userUsage = await RunCli(directory, "user", "get-data-usage", "alice");
            await Assert.That(userUsage.Output).Contains("1 MiB");
            var groupUsage = await RunCli(directory, "group", "get-data-usage", "alpha");
            await Assert.That(groupUsage.Output).Contains("1 MiB");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RescueCliHandlesDefaultSsmMethodEncodedUrlsEmptyServerIdAndNullFieldsCleanly()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-pr305-rescue-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string srcGood = Path.Combine(directory, "src-good");
            Directory.CreateDirectory(srcGood);
            await File.WriteAllTextAsync(Path.Combine(srcGood, "Users.json"), """{"Version":4,"NextUserId":2,"Users":{"alice":{"Id":1,"Uuid":"alice-secret"}}}""");
            await File.WriteAllTextAsync(Path.Combine(srcGood, "Nodes.json"), """
                {
                  "Version": 2,
                  "Groups": {
                    "alpha": {
                      "OwnerId": 1,
                      "OutlineApiKey": { "ApiUrl": "https://outline.example.com:8443/a%23b" },
                      "OutlineServerInfo": { "Name": "out", "ServerId": "" },
                      "SSMv1Server": { "BaseUri": "https://ssm.example.com/x%2Fy/" },
                      "Nodes": {}
                    }
                  }
                }
                """);
            string dbGood = Path.Combine(directory, "good.db");
            var ok = await RunRescue(directory, "migrate-json", "--source-dir", srcGood, "--database", dbGood);
            await Assert.That(ok.ExitCode).IsEqualTo(0);

            var store = await ApplicationDatabase.OpenAsync(dbGood, directory);
            var alpha = await store.FindGroupAsync("alpha");
            await Assert.That(alpha!.SsmServerMethod).IsEqualTo(ShadowsocksMethods.DefaultSsmv1ServerMethod);
            await Assert.That(alpha.OutlineApiUrl).IsEqualTo("https://outline.example.com:8443/a%23b");
            await Assert.That(alpha.SsmBaseUri).IsEqualTo("https://ssm.example.com/x%2Fy/");
            await Assert.That(alpha.OutlineServerId).IsNull();

            // Malformed null nested field & dangling numeric OwnerId fail cleanly with exit 1 (no NRE)
            string srcBad = Path.Combine(directory, "src-bad");
            Directory.CreateDirectory(srcBad);
            await File.WriteAllTextAsync(Path.Combine(srcBad, "Users.json"), """{"Version":4,"NextUserId":2,"Users":{"alice":{"Id":1,"Uuid":"alice-secret"}}}""");
            await File.WriteAllTextAsync(Path.Combine(srcBad, "Nodes.json"), """{"Version":2,"Groups":{"alpha":{"OwnerId":999,"Nodes":{}}}}""");
            var badOwner = await RunRescue(directory, "migrate-json", "--source-dir", srcBad, "--database", Path.Combine(directory, "bad1.db"));
            await Assert.That(badOwner.ExitCode).IsEqualTo(1);
            await Assert.That(badOwner.Output).Contains("owner ID 999");

            await File.WriteAllTextAsync(Path.Combine(srcBad, "Nodes.json"), """{"Version":2,"Groups":{"alpha":{"SSMv1Server":{},"Nodes":{}}}}""");
            var badSsm = await RunRescue(directory, "migrate-json", "--source-dir", srcBad, "--database", Path.Combine(directory, "bad2.db"));
            await Assert.That(badSsm.ExitCode).IsEqualTo(1);
            await Assert.That(badSsm.Output).Contains("SSMv1Server.BaseUri");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    // Helpers

    private static Task SeedBotFixtureAsync(StorageDatabase store) => store.WriteAsync(db =>
    {
        db.Users.AddRange(
            new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice-id" },
            new UserRecord { Id = 2, Name = "bob", DeliverySecret = "bob-id" });
        db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", OwnerUserId = 1 });
        db.BotAssociations.AddRange(
            new BotAssociationRecord { TelegramUserId = 1, UserId = 1 },
            new BotAssociationRecord { TelegramUserId = 2, UserId = 2 });
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(s => s.SetProperty(x => x.NextUserId, 3).SetProperty(x => x.NextGroupId, 2));
        return Task.CompletedTask;
    });

    private static async Task<List<string>> RunBotAsync(StorageDatabase store, BotConfig config, params (long user, ChatType chat, string text)[] commands)
    {
        var replies = new List<string>();
        using var http = new HttpClient(new DelegateHandler(async (req, ct) =>
        {
            using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            replies.Add(json.RootElement.GetProperty("text").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json"),
            };
        }));
        var client = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), http);
        var handler = new UpdateHandler("examplebot", NullLogger.Instance, client, store.Options, config);
        var updates = Channel.CreateUnbounded<Update>();
        foreach (var (user, chat, text) in commands)
            updates.Writer.TryWrite(new Update { Message = new Message { Id = 1, Chat = new Chat { Id = chat == ChatType.Private ? user : -10, Type = chat }, From = new Telegram.Bot.Types.User { Id = user, FirstName = "Test" }, Text = text } });
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
        return replies;
    }

    private static Task<(int ExitCode, string Output)> RunCli(string directory, params string[] arguments) =>
        RunExecutable(directory, "ShadowsocksUriGenerator.CLI", "ss-uri-gen.dll", arguments);

    private static Task<(int ExitCode, string Output)> RunRescue(string directory, params string[] arguments) =>
        RunExecutable(directory, "ShadowsocksUriGenerator.Rescue.CLI", "ss-uri-gen-rescue.dll", arguments);

    private static async Task<(int ExitCode, string Output)> RunExecutable(string directory, string project, string dllName, string[] arguments)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", project, configuration, dllName));
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Failed to start {dllName}.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, (await stdout) + (await stderr));
    }

    private sealed class InMemoryStore : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public StorageDatabase Store { get; }

        private InMemoryStore(SqliteConnection connection, StorageDatabase store)
        {
            _connection = connection;
            Store = store;
        }

        public static async Task<InMemoryStore> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
            await connection.OpenAsync();
            var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
            await store.InitializeAsync();
            return new InMemoryStore(connection, store);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }

    private sealed class FakeClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = (req, _) => Task.FromResult(handler(req));
        public DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _handler(request, cancellationToken);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class StubServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private StubServer(WebApplication app) => _app = app;
        public int Port { get; private set; }

        public static async Task<StubServer> StartAsync(Func<HttpContext, Task> handler)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var server = new StubServer(app);
            app.Run(context => handler(context));
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.Single();
            server.Port = new Uri(address).Port;
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
