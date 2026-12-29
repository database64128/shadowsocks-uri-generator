using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.SSMv1;
using ShadowsocksUriGenerator.Storage;
using System.Net;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>
/// SSMv1 outbound SSRF policy. Base URIs set through the CLI, and those configured before the policy,
/// are exempt; base URIs set by a group owner through the API or the Telegram bot must be public HTTPS.
/// Every test is offline: only loopback Kestrel stubs are used.
/// </summary>
public class Ssmv1SecurityTests
{
    private const string ServerMethod = "2022-blake3-aes-128-gcm";
    private const string OtherServerMethod = "2022-blake3-aes-256-gcm";
    private const int OwnerId = 1;
    private const int AliceId = 2;
    private const int OwnedGroupId = 1;
    private const int PlainGroupId = 2;

    // Base URIs set by group owners

    [Test]
    [Arguments("http://ssm.example.com/")]
    [Arguments("https://user:pass@ssm.example.com/")]
    [Arguments("https://127.0.0.1/")]
    [Arguments("https://127.1.2.3:8443/ssm")]
    [Arguments("https://2130706433/")]
    [Arguments("https://[::1]/")]
    [Arguments("https://[::ffff:127.0.0.1]/")]
    [Arguments("https://localhost/")]
    [Arguments("https://LOCALHOST./")]
    [Arguments("https://api.localhost/")]
    [Arguments("https://0.0.0.0/")]
    [Arguments("https://10.0.0.1/")]
    [Arguments("https://172.16.0.1/")]
    [Arguments("https://172.31.255.254/")]
    [Arguments("https://192.168.1.1/")]
    [Arguments("https://169.254.169.254/latest/meta-data/")]
    [Arguments("https://[fe80::1]/")]
    [Arguments("https://[fd00::1]/")]
    [Arguments("https://224.0.0.1/")]
    [Arguments("ftp://ssm.example.com/")]
    public async Task OwnerCannotSetUnsafeBaseUri(string baseUri)
    {
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store);
            var result = await new OwnedResourceDatabase(store.Options).SetSsmv1Async(OwnerId, OwnedGroupId, baseUri, ServerMethod);

            await Assert.That(result).IsEqualTo(OwnedResourceResult.InvalidInput);
            var group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsNull();
            await Assert.That(group.SsmEndpointExempt).IsFalse();
        });
    }

    [Test]
    [Arguments("https://ssm.example.com/")]
    [Arguments("https://ssm.example.com:8443/api/v1")]
    [Arguments("https://8.8.8.8/")]
    [Arguments("https://[2606:4700:4700::1111]/")]
    public async Task OwnerCanSetPublicHttpsBaseUriWithoutExemption(string baseUri)
    {
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store);
            var result = await new OwnedResourceDatabase(store.Options).SetSsmv1Async(OwnerId, OwnedGroupId, baseUri, ServerMethod);

            await Assert.That(result).IsEqualTo(OwnedResourceResult.Success);
            var group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsNotNull();
            await Assert.That(group.SsmEndpointExempt).IsFalse();
        });
    }

    // Address classification

    [Test]
    [Arguments("0.0.0.0", false)]
    [Arguments("127.0.0.1", false)]
    [Arguments("10.1.2.3", false)]
    [Arguments("100.64.0.1", false)]
    [Arguments("169.254.169.254", false)]
    [Arguments("172.16.0.1", false)]
    [Arguments("172.31.255.255", false)]
    [Arguments("192.168.0.1", false)]
    [Arguments("192.0.2.1", false)]
    [Arguments("198.18.0.1", false)]
    [Arguments("224.0.0.251", false)]
    [Arguments("255.255.255.255", false)]
    [Arguments("::", false)]
    [Arguments("::1", false)]
    [Arguments("::127.0.0.1", false)]
    [Arguments("::ffff:127.0.0.1", false)]
    [Arguments("::ffff:10.0.0.1", false)]
    [Arguments("::ffff:169.254.169.254", false)]
    [Arguments("64:ff9b::7f00:1", false)]
    [Arguments("fe80::1", false)]
    [Arguments("fc00::1", false)]
    [Arguments("fd12:3456::1", false)]
    [Arguments("ff02::1", false)]
    [Arguments("2001:db8::1", false)]
    [Arguments("2001::1", false)]
    [Arguments("2002:7f00:1::1", false)]
    [Arguments("8.8.8.8", true)]
    [Arguments("172.32.0.1", true)]
    [Arguments("::ffff:8.8.8.8", true)]
    [Arguments("2606:4700:4700::1111", true)]
    [Arguments("2002:808:808::1", true)]
    public async Task IsPublicAddressClassifiesTargets(string address, bool expected)
    {
        await Assert.That(SSMv1EndpointPolicy.IsPublicAddress(IPAddress.Parse(address))).IsEqualTo(expected);
    }

    // Outbound HTTP for base URIs set by group owners

    [Test]
    public async Task OwnedHandlerDisablesRedirectsAndProxyAndValidatesConnections()
    {
        using var handler = SSMv1EndpointPolicy.CreateOwnedHttpHandler();

        await Assert.That(handler.AllowAutoRedirect).IsFalse();
        await Assert.That(handler.UseProxy).IsFalse();
        await Assert.That(handler.ConnectCallback is not null).IsTrue();
    }

    [Test]
    [Arguments("localhost")]
    [Arguments("127.0.0.1")]
    [Arguments("[::1]")]
    [Arguments("[::ffff:127.0.0.1]")]
    public async Task OwnedClientRefusesToConnectToResolvedLoopback(string host)
    {
        await using var server = await StubServer.StartAsync(_ => Task.CompletedTask);
        using var client = SSMv1EndpointPolicy.CreateOwnedHttpClient();

        // The URI policy is bypassed on purpose: this checks the connect-time guard that also
        // covers DNS names (such as localhost or a rebinding domain) resolving to private addresses.
        Exception? caught = null;
        try
        {
            using var _ = await client.GetAsync($"https://{host}:{server.Port}/ssm");
        }
        catch (HttpRequestException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(FindInner<SSMv1ApiException>(caught!)).IsNotNull();
        await Assert.That(server.Hits).IsEqualTo(0);
    }

    [Test]
    [Arguments("http://127.0.0.1:{port}/ssm")]
    [Arguments("https://127.0.0.1:{port}/ssm")]
    [Arguments("https://localhost:{port}/ssm")]
    public async Task EverySyncPathRejectsStoredUnsafeBaseUriWithoutExemption(string template)
    {
        await using var server = await StubServer.StartAsync(RespondAsSsmServerAsync);
        await WithStoreAsync(async store =>
        {
            // Simulates an unsafe value that was never exempted, such as one written before the
            // configuration-time check existed and then replaced through the owner API.
            await SeedAsync(store, template.Replace("{port}", server.Port.ToString(), StringComparison.Ordinal), exempt: false);
            var database = new GroupSyncDatabase(store.Options);

            GroupSyncReport[] reports =
            [
                await database.SyncAllAsync(pull: true),
                await database.SyncAllAsync(pull: false),
                await database.SyncAsync(["owned"], pull: true),
                await database.SyncAsync(["owned"], pull: false),
                (await database.SyncForUserAsync(OwnerId, ["owned"], pull: true)).Report!,
                (await database.SyncForUserAsync(OwnerId, ["owned"], pull: false)).Report!,
                (await database.SyncForUserByIdsAsync(OwnerId, [OwnedGroupId], pull: true)).Report!,
                (await database.SyncForUserByIdsAsync(OwnerId, [OwnedGroupId], pull: false)).Report!,
            ];

            foreach (var report in reports)
            {
                await Assert.That(report.FailedGroups).Contains("owned");
                await Assert.That(report.Errors!["owned"]).Contains("public HTTPS");
            }
            await Assert.That(server.Hits).IsEqualTo(0);
        });
    }

    // Exempt base URIs set through the CLI

    [Test]
    public async Task CliBaseUriOnOwnedGroupIsExemptAndReachesPlainHttpLoopback()
    {
        await using var server = await StubServer.StartAsync(RespondAsSsmServerAsync);
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store);
            var groups = new GroupDatabase(store.Options);
            var baseUri = new Uri($"http://127.0.0.1:{server.Port}/ssm");

            var edited = await groups.EditAsync(["owned"], null, null, baseUri, ServerMethod, unsetOwner: false, unsetSsmv1BaseUri: false);
            await Assert.That(edited.Single().Status).IsEqualTo(GroupEditStatus.Success);
            var added = await groups.AddAsync(["added"], "owner", false, baseUri, ServerMethod);
            await Assert.That(added.Single().Added).IsTrue();

            foreach (string name in new[] { "owned", "added" })
            {
                var group = await store.FindGroupAsync(name);
                await Assert.That(group!.OwnerUserId).IsEqualTo(OwnerId);
                await Assert.That(group.SsmEndpointExempt).IsTrue();
            }

            var database = new GroupSyncDatabase(store.Options);
            GroupSyncReport[] reports =
            [
                await database.SyncAllAsync(pull: true),
                await database.SyncAsync(["owned"], pull: false),
                (await database.SyncForUserAsync(OwnerId, ["owned"], pull: true)).Report!,
                (await database.SyncForUserByIdsAsync(OwnerId, [OwnedGroupId], pull: false)).Report!,
            ];

            foreach (var report in reports)
                await Assert.That(report.FailedGroups.Count).IsEqualTo(0);
            await Assert.That(server.Hits).IsGreaterThan(0);
            await Assert.That((await store.FindGroupAsync("owned"))!.SsmServerName).IsEqualTo("ss-rust");
            await Assert.That((await store.FindMembershipAsync("owner", "owned"))!.Password).IsEqualTo("owner-psk");
            // Existing local users reported by the server are enrolled, as for any other group.
            await Assert.That((await store.FindMembershipAsync("alice", "owned"))!.Password).IsEqualTo("alice-psk");
        });
    }

    [Test]
    public async Task ExemptBaseUriDoesNotFollowRedirects()
    {
        int redirectTargetHits = 0;
        await using var server = await StubServer.StartAsync(context =>
        {
            switch (context.Request.Path.Value)
            {
                case "/ssm":
                    return WriteJsonAsync(context, """{"server":"ss-rust","apiVersion":"1"}""");
                case "/ssm/users":
                    context.Response.StatusCode = StatusCodes.Status302Found;
                    context.Response.Headers.Location = "/internal/users";
                    return Task.CompletedTask;
                default:
                    Interlocked.Increment(ref redirectTargetHits);
                    return WriteJsonAsync(context, """{"users":[{"username":"alice","uPSK":"stolen"}]}""");
            }
        });
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store, $"http://127.0.0.1:{server.Port}/ssm", exempt: true);

            var report = await new GroupSyncDatabase(store.Options).SyncAllAsync(pull: true);

            await Assert.That(report.FailedGroups).Contains("owned");
            await Assert.That(redirectTargetHits).IsEqualTo(0);
        });
    }

    [Test]
    public async Task OwnerMethodOnlyUpdateKeepsExemptionAndNewBaseUriClearsIt()
    {
        await using var server = await StubServer.StartAsync(RespondAsSsmServerAsync);
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store);
            string exemptUri = $"http://127.0.0.1:{server.Port}/ssm";
            await new GroupDatabase(store.Options).EditAsync(["owned"], null, null, new Uri(exemptUri), ServerMethod, unsetOwner: false, unsetSsmv1BaseUri: false);
            var owned = new OwnedResourceDatabase(store.Options);
            var sync = new GroupSyncDatabase(store.Options);

            await Assert.That(await owned.SetSsmv1Async(OwnerId, OwnedGroupId, baseUri: null, OtherServerMethod)).IsEqualTo(OwnedResourceResult.Success);
            var group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsEqualTo(exemptUri);
            await Assert.That(group.SsmServerMethod).IsEqualTo(OtherServerMethod);
            await Assert.That(group.SsmEndpointExempt).IsTrue();
            await Assert.That((await sync.SyncForUserByIdsAsync(OwnerId, [OwnedGroupId], pull: true)).Report!.FailedGroups.Count).IsEqualTo(0);

            // The owner cannot reuse the exemption to point the group at another internal endpoint.
            string otherInternalUri = $"http://127.0.0.1:{server.Port}/other";
            await Assert.That(await owned.SetSsmv1Async(OwnerId, OwnedGroupId, otherInternalUri, serverMethod: null)).IsEqualTo(OwnedResourceResult.InvalidInput);
            group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsEqualTo(exemptUri);
            await Assert.That(group.SsmEndpointExempt).IsTrue();

            await Assert.That(await owned.SetSsmv1Async(OwnerId, OwnedGroupId, "https://ssm.example.com/ssm", serverMethod: null)).IsEqualTo(OwnedResourceResult.Success);
            group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsEqualTo("https://ssm.example.com/ssm");
            await Assert.That(group.SsmServerMethod).IsEqualTo(OtherServerMethod);
            await Assert.That(group.SsmEndpointExempt).IsFalse();

            // A CLI change of the server method alone does not exempt an owner-set base URI either.
            await new GroupDatabase(store.Options).EditAsync(["owned"], null, null, null, ServerMethod, unsetOwner: false, unsetSsmv1BaseUri: false);
            await Assert.That((await store.FindGroupAsync("owned"))!.SsmEndpointExempt).IsFalse();
        });
    }

    [Test]
    public async Task RemovingSsmv1ResetsExemption()
    {
        await WithStoreAsync(async store =>
        {
            await SeedAsync(store, "http://127.0.0.1:1/ssm", exempt: true);
            await Assert.That(await new OwnedResourceDatabase(store.Options).RemoveSsmv1Async(OwnerId, OwnedGroupId)).IsEqualTo(OwnedResourceResult.Success);
            var group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsNull();
            await Assert.That(group.SsmServerMethod).IsNull();
            await Assert.That(group.SsmEndpointExempt).IsFalse();

            var groups = new GroupDatabase(store.Options);
            await groups.EditAsync(["owned"], null, null, new Uri("http://127.0.0.1:1/ssm"), ServerMethod, unsetOwner: false, unsetSsmv1BaseUri: false);
            await Assert.That((await store.FindGroupAsync("owned"))!.SsmEndpointExempt).IsTrue();
            await groups.EditAsync(["owned"], null, null, null, null, unsetOwner: false, unsetSsmv1BaseUri: true);
            group = await store.FindGroupAsync("owned");
            await Assert.That(group!.SsmBaseUri).IsNull();
            await Assert.That(group.SsmServerMethod).IsNull();
            await Assert.That(group.SsmEndpointExempt).IsFalse();
        });
    }

    // Schema upgrade

    [Test]
    public async Task UpgradeFromV9ExemptsExistingBaseUrisOfOwnedGroups()
    {
        await using var server = await StubServer.StartAsync(RespondAsSsmServerAsync);
        await WithStoreAsync(async (store, directory) =>
        {
            await SeedAsync(store, $"http://127.0.0.1:{server.Port}/ssm", exempt: false);
            await ExecuteSqlAsync(directory, $"""
                {TestDatabase.RecreateV14NodesSql}
                ALTER TABLE Groups DROP COLUMN SsmEndpointExempt;
                UPDATE Revisions SET SchemaVersion = 9 WHERE Id = 1;
                """);

            for (int i = 0; i < 2; i++)
            {
                var upgraded = await ApplicationDatabase.OpenAsync(directory);
                await Assert.That(await upgraded.ReadAsync(async db => (await db.Revisions.SingleAsync()).SchemaVersion)).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
                var owned = await upgraded.FindGroupAsync("owned");
                await Assert.That(owned!.OwnerUserId).IsEqualTo(OwnerId);
                await Assert.That(owned.SsmEndpointExempt).IsTrue();
                await Assert.That((await upgraded.FindGroupAsync("plain"))!.SsmEndpointExempt).IsFalse();
            }

            var database = new GroupSyncDatabase(store.Options);
            var pull = await database.SyncAllAsync(pull: true);
            var deploy = (await database.SyncForUserByIdsAsync(OwnerId, [OwnedGroupId], pull: false)).Report!;

            await Assert.That(pull.FailedGroups.Count).IsEqualTo(0);
            await Assert.That(deploy.FailedGroups.Count).IsEqualTo(0);
            await Assert.That(server.Hits).IsGreaterThan(0);
            await Assert.That((await store.FindGroupAsync("owned"))!.SsmServerName).IsEqualTo("ss-rust");
        });
    }

    [Test]
    public async Task ReplayedUpgradeKeepsPersistedExemptions()
    {
        await WithStoreAsync(async (store, directory) =>
        {
            await SeedAsync(store, "https://ssm.example.com/ssm", exempt: false);
            await store.WriteAsync(async db =>
            {
                var plain = await db.Groups.SingleAsync(x => x.Id == PlainGroupId);
                plain.SsmBaseUri = "http://127.0.0.1:1/ssm";
                plain.SsmServerMethod = ServerMethod;
                plain.SsmEndpointExempt = true;
            });

            // Revision rewound to v9 while the column already exists.
            await ExecuteSqlAsync(directory, TestDatabase.RecreateV14NodesSql + "UPDATE Revisions SET SchemaVersion = 9 WHERE Id = 1;");
            await store.UpgradeAsync();
            await AssertExemptionsAsync();

            // A damaged v12 schema (missing traffic tables / extra legacy column) must be rejected instead of silently passing.
            await ExecuteSqlAsync(directory, """
                DROP TRIGGER IF EXISTS TR_Users_PreserveTrafficUserName;
                DROP TABLE SsmUserTrafficSamples;
                DROP TABLE SsmTrafficSamples;
                ALTER TABLE Users ADD COLUMN BytesUsed TEXT NOT NULL DEFAULT '0';
                """);
            await Assert.That(() => store.UpgradeAsync()).Throws<InvalidDataException>();

            async Task AssertExemptionsAsync()
            {
                await Assert.That(await store.ReadAsync(async db => (await db.Revisions.SingleAsync()).SchemaVersion)).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
                await Assert.That((await store.FindGroupAsync("owned"))!.SsmEndpointExempt).IsFalse();
                await Assert.That((await store.FindGroupAsync("plain"))!.SsmEndpointExempt).IsTrue();
            }
        });
    }

    // Helpers

    private static Task WithStoreAsync(Func<StorageDatabase, Task> test) =>
        WithStoreAsync((store, _) => test(store));

    private static async Task WithStoreAsync(Func<StorageDatabase, string, Task> test)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-ssmv1-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await test(await ApplicationDatabase.OpenAsync(directory), directory);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// Seeds the users "owner" and "alice", the group "owned" owned by "owner" with the given SSMv1
    /// configuration, and the group "plain" also owned by "owner" without SSMv1.
    /// </summary>
    private static Task SeedAsync(StorageDatabase store, string? ssmBaseUri = null, bool exempt = false) =>
        store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Id = OwnerId, Name = "owner", DeliverySecret = "owner-secret" },
                new UserRecord { Id = AliceId, Name = "alice", DeliverySecret = "alice-secret" });
            db.Groups.AddRange(
                new GroupRecord
                {
                    Id = OwnedGroupId,
                    Name = "owned",
                    OwnerUserId = OwnerId,
                    SsmBaseUri = ssmBaseUri,
                    SsmEndpointExempt = exempt,
                    SsmServerMethod = ssmBaseUri is null ? null : ServerMethod,
                },
                new GroupRecord { Id = PlainGroupId, Name = "plain", OwnerUserId = OwnerId });
            db.Memberships.Add(new MembershipRecord { UserId = OwnerId, GroupId = OwnedGroupId, RemoteUserName = "owner", Method = ServerMethod, Password = "old-owner-psk" });
            return Task.CompletedTask;
        });

    private static async Task ExecuteSqlAsync(string directory, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(directory, ApplicationDatabase.DefaultFileName)};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static Task RespondAsSsmServerAsync(HttpContext context) =>
        WriteJsonAsync(context, $"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}" switch
        {
            "GET /ssm" => """{"server":"ss-rust","apiVersion":"1"}""",
            "GET /ssm/users" => """{"users":[{"username":"owner","uPSK":"owner-psk"},{"username":"alice","uPSK":"alice-psk"}]}""",
            "GET /ssm/stats" or "GET /ssm/stats?clear=true" => """{"downlinkPackets":1,"downlinkBytes":1,"uplinkPackets":1,"uplinkBytes":1,"tcpSessions":0,"udpSessions":0,"users":[]}""",
            _ => "{}",
        });

    private static Task WriteJsonAsync(HttpContext context, string json)
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync(json, context.RequestAborted);
    }

    private static T? FindInner<T>(Exception exception) where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is T match)
                return match;
        return null;
    }

    private sealed class StubServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _hits;

        private StubServer(WebApplication app) => _app = app;

        public int Port { get; private set; }

        public int Hits => Volatile.Read(ref _hits);

        public static async Task<StubServer> StartAsync(Func<HttpContext, Task> handler)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var server = new StubServer(app);
            app.Run(context =>
            {
                Interlocked.Increment(ref server._hits);
                return handler(context);
            });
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
