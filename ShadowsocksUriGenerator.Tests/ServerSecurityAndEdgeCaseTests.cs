using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Tests;

public class ServerSecurityAndEdgeCaseTests
{
    [Test]
    [Arguments(true, "unix")]
    [Arguments(true, "127.0.0.1", "UNIX")]
    [Arguments(false)]
    [Arguments(false, "127.0.0.1")]
    public async Task UnixSocketForwardingRequiresExplicitTrust(bool trusted, params string[] proxies)
    {
        var credentials = CreateCredentials(proxies);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var store = await InitializeAsync(connection);
        var (token, hash) = ManagementToken.Generate();
        var tokens = new ManagementTokenStore(store.Options);
        await Assert.That(await tokens.CreateAsync("alice", "primary", hash)).IsEqualTo(ManagementTokenStatus.Success);
        var owned = new OwnedResourceEndpoints(store.Options, credentials, NullLogger<OwnedResourceEndpoints>.Instance);

        var socketPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
            await using var app = builder.Build();
            credentials.UseTrustedProxyForwarding(app);
            app.MapGet("/transport", (HttpContext context) => new TransportInfo(
                credentials.IsSecure(context), context.Request.Scheme,
                context.Connection.RemoteIpAddress?.ToString(), context.Request.Host.ToString(), context.Request.PathBase.ToString()));
            app.MapGet("/manage/v1/groups", (Delegate)owned.ListGroups);
            await app.StartAsync();

            using var client = CreateUnixSocketClient(socketPath);
            using var groups = new HttpRequestMessage(HttpMethod.Get, "/manage/v1/groups");
            groups.Headers.Authorization = new("Bearer", token);
            groups.Headers.Add("X-Forwarded-Proto", "https");
            using var response = await client.SendAsync(groups);
            await Assert.That(response.StatusCode).IsEqualTo(trusted ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
            if (trusted)
                await Assert.That((await response.Content.ReadFromJsonAsync<OwnedGroupView[]>())?.Length).IsEqualTo(0);

            client.DefaultRequestHeaders.Add("X-Forwarded-Host", "spoof.example");
            client.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.21, 192.0.2.10");
            client.DefaultRequestHeaders.Add("X-Forwarded-Prefix", "/nested/demo/");
            await CheckTransportAsync("https", true);
            await CheckTransportAsync("http", false);
            await CheckTransportAsync("https, http", false);
            await app.StopAsync();

            async Task CheckTransportAsync(string proto, bool secureIfTrusted)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "/transport");
                request.Headers.Add("X-Forwarded-Proto", proto);
                using var result = await client.SendAsync(request);
                var transport = await result.Content.ReadFromJsonAsync<TransportInfo>();
                var expected = trusted
                    ? new TransportInfo(secureIfTrusted, secureIfTrusted ? "https" : "http", "192.0.2.10", "api.example", "/nested/demo")
                    : new TransportInfo(false, "http", null, "api.example", "");
                await Assert.That(transport).IsEqualTo(expected);
            }
        }
        finally
        {
            File.Delete(socketPath);
        }
    }

    private sealed record TransportInfo(bool IsSecure, string Scheme, string? RemoteIp, string Host, string PathBase);

    private static HttpClient CreateUnixSocketClient(string socketPath) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, cancellationToken) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    })
    { BaseAddress = new Uri("http://api.example") };

    [Test]
    [Arguments(null, "127.0.0.1")]
    [Arguments("192.0.2.10", "127.0.0.1")]
    [Arguments("unix", "127.0.0.1")]
    [Arguments("unix", null)]
    public async Task UntrustedPeerCannotChangeTransport(string? trustedProxy, string? peerIp)
    {
        var credentials = CreateCredentials(trustedProxy);
        var context = new DefaultHttpContext();
        var peer = peerIp is null ? null : IPAddress.Parse(peerIp);
        context.Connection.RemoteIpAddress = peer;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("api.example");
        context.Request.Headers["X-Forwarded-Prefix"] = "/spoof";
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.11";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "spoof.example";

        await RunForwardingAsync(credentials, context);

        await Assert.That(credentials.IsSecure(context)).IsFalse();
        await Assert.That(context.Request.Scheme).IsEqualTo("http");
        await Assert.That(context.Request.Host.Value).IsEqualTo("api.example");
        await Assert.That(context.Request.PathBase.HasValue).IsFalse();
        await Assert.That(context.Connection.RemoteIpAddress).IsEqualTo(peer);
        context.Request.Scheme = "https";
        await Assert.That(credentials.IsSecure(context)).IsFalse();
    }

    [Test]
    [Arguments("2001:db8::10", "2001:db8::10")]
    [Arguments("198.51.100.10, 192.0.2.20", "192.0.2.20")]
    public async Task TrustedProxySuppliesSchemeAndClientAddress(string forwardedFor, string expectedIp)
    {
        var credentials = CreateCredentials("192.0.2.10");
        var peer = IPAddress.Parse("192.0.2.10").MapToIPv6();
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("api.example");
        context.Request.Headers["X-Real-IP"] = "203.0.113.99"; // Must not override X-Forwarded-For.
        context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        context.Request.Headers["X-Forwarded-Prefix"] = "/nested/demo/";
        context.Request.Headers["X-Forwarded-Proto"] = "https";
        context.Request.Headers["X-Forwarded-Host"] = "spoof.example";

        await RunForwardingAsync(credentials, context);

        await Assert.That(credentials.IsSecure(context)).IsTrue();
        await Assert.That(context.Request.Scheme).IsEqualTo("https");
        await Assert.That(context.Request.Host.Value).IsEqualTo("api.example");
        await Assert.That(context.Request.PathBase.Value).IsEqualTo("/nested/demo");
        await Assert.That(context.Connection.RemoteIpAddress).IsEqualTo(IPAddress.Parse(expectedIp));
        await Assert.That(context.Features.Get<OriginalTransport>()).IsEqualTo(new OriginalTransport(false, IPAddress.Parse("192.0.2.10"), HasForwardingHeaders: true));
    }

    [Test]
    public async Task TrustedProxyProcessesOnlyTheNearestHop()
    {
        var credentials = CreateCredentials("192.0.2.10");
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        context.Request.Scheme = "http";
        // The nearest forwarded address is also known, so the one-hop limit is what stops processing.
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.10, 192.0.2.10";
        context.Request.Headers["X-Forwarded-Proto"] = "https, http";
        context.Request.Headers["X-Forwarded-Prefix"] = "/spoof, /nearest";

        await RunForwardingAsync(credentials, context);

        await Assert.That(credentials.IsSecure(context)).IsFalse();
        await Assert.That(context.Request.Scheme).IsEqualTo("http");
        await Assert.That(context.Request.PathBase.Value).IsEqualTo("/nearest");
        await Assert.That(context.Connection.RemoteIpAddress).IsEqualTo(IPAddress.Parse("192.0.2.10"));
    }

    [Test]
    [Arguments(0, null)]
    [Arguments(50, 0)]
    [Arguments(100, 50)]
    public async Task DeliveryFormatsDistinguishExhaustedAndUnlimitedQuotas(int limit, int? expectedRemaining)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var store = await InitializeAsync(connection, limit);
        await store.WriteAsync(db =>
        {
            AddOutlineUsage(db, 1, "alpha", 50);
            return Task.CompletedTask;
        });
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault;
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, OnlineConfigSnakeCaseJsonSerializerContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, OnlineConfigCamelCaseJsonSerializerContext.Default);
        });
        using var provider = services.BuildServiceProvider();
        await using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Response.Body = body;
        var endpoints = new OnlineConfigEndpoints(store.Options, NullLogger<OnlineConfigEndpoints>.Instance);

        var ooc = await endpoints.GetOOCv1(context, "alice-id", null, null, null, null);
        await AssertQuotaAsync(ooc, "bytesRemaining");
        body.SetLength(0);
        var sip008 = await endpoints.GetSIP008(context, "alice-id", null, null, null, null);
        await AssertQuotaAsync(sip008, "bytes_remaining");

        async Task AssertQuotaAsync(IResult result, string property)
        {
            await result.ExecuteAsync(context);
            await Assert.That(context.Response.StatusCode).IsEqualTo(StatusCodes.Status200OK);
            body.Position = 0;
            using var json = await JsonDocument.ParseAsync(body);
            bool present = json.RootElement.TryGetProperty(property, out var remaining);
            await Assert.That(present).IsEqualTo(expectedRemaining.HasValue);
            if (present)
                await Assert.That(remaining.GetInt32()).IsEqualTo(expectedRemaining!.Value);
        }
    }

    [Test]
    [Arguments(5)]
    [Arguments(6)]
    public async Task OwnerMutationHandlesWrappedSqliteBusyAndLocked(int errorCode)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var store = await InitializeAsync(connection);
        var (token, hash) = ManagementToken.Generate();
        var tokens = new ManagementTokenStore(store.Options);
        await Assert.That(await tokens.CreateAsync("alice", "primary", hash)).IsEqualTo(ManagementTokenStatus.Success);
        var options = new DbContextOptionsBuilder<StorageContext>(store.Options)
            .AddInterceptors(new BusySaveInterceptor(errorCode))
            .Options;
        var endpoints = new OwnedResourceEndpoints(options, CreateCredentials(), NullLogger<OwnedResourceEndpoints>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Headers.Authorization = $"Bearer {token}";
        context.Features.Set(new OriginalTransport(true, IPAddress.Loopback));

        var result = await endpoints.CreateGroup(context, new CreateGroupRequest("alpha"), CancellationToken.None);

        await Assert.That(((IStatusCodeHttpResult)result).StatusCode).IsEqualTo(StatusCodes.Status503ServiceUnavailable);
        await Assert.That(context.Response.Headers.RetryAfter.ToString()).IsEqualTo("30");
    }

    [Test]
    public async Task GroupMembersQueryScopesTrafficToTheRequestedGroup()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        var store = await InitializeAsync(connection);
        await store.WriteAsync(db =>
        {
            AddOutlineUsage(db, 1, "alpha", 50);
            AddOutlineUsage(db, 2, "beta", 75);
            return Task.CompletedTask;
        });
        var trafficQueries = new TrafficQueryInterceptor();
        var options = new DbContextOptionsBuilder<StorageContext>(store.Options)
            .AddInterceptors(trafficQueries)
            .Options;

        var details = await new OwnedResourceDatabase(options).GetGroupMembersAsync(1, 1);

        var member = details!.Members.Single();
        await Assert.That(member.BytesUsed).IsEqualTo(50L);
        await Assert.That(member.BytesRemaining).IsEqualTo(50L);
        await Assert.That(trafficQueries.Commands.Count).IsEqualTo(4);
        foreach (var command in trafficQueries.Commands)
            await Assert.That(command).Contains("WHERE").And.Contains("\"GroupId\" =");
    }

    private static ManagementCredentials CreateCredentials(params string?[] proxies)
    {
        using var configuration = new ConfigurationManager();
        for (var i = 0; i < proxies.Length; i++)
        {
            if (proxies[i] is string proxy)
                configuration[$"Management:TrustedProxies:{i}"] = proxy;
        }
        return new ManagementCredentials(configuration.GetSection("Management"));
    }

    private static async Task RunForwardingAsync(ManagementCredentials credentials, HttpContext context)
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        credentials.UseTrustedProxyForwarding(app);
        app.Run(_ => Task.CompletedTask);
        await app.Build()(context);
    }

    private static async Task<StorageDatabase> InitializeAsync(SqliteConnection connection, long limit = 0)
    {
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id", DataLimitInBytes = limit });
            return Task.CompletedTask;
        });
        return store;
    }

    private static void AddOutlineUsage(StorageContext db, int groupId, string groupName, long bytes)
    {
        db.Groups.Add(new GroupRecord { Id = groupId, Name = groupName, OwnerUserId = 1, PerUserDataLimitInBytes = 100 });
        db.Memberships.Add(new MembershipRecord { GroupId = groupId, UserId = 1, RemoteUserName = "alice" });
        db.OutlineKeys.Add(new OutlineKeyRecord { GroupId = groupId, Id = "0", Name = "alice" });
        db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = groupId, KeyId = 0, Bytes = bytes });
    }

    private sealed class BusySaveInterceptor(int errorCode) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("Write failed.", new SqliteException("Database busy or locked.", errorCode));
    }

    private sealed class TrafficQueryInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM \"Outline", StringComparison.Ordinal) ||
                command.CommandText.Contains("FROM \"Ssm", StringComparison.Ordinal))
                Commands.Add(command.CommandText);
            return new(result);
        }
    }
}
