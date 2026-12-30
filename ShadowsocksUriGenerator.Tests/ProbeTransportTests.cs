using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeTransportTests
{
    private const string Unix = "unix";

    [Test]
    // Direct connections without forwarding headers.
    [Arguments(null, "https", "198.51.100.1", null, true, true)]
    [Arguments(null, "http", "198.51.100.1", null, false, false)]
    [Arguments(null, "http", "127.0.0.1", null, true, false)]
    [Arguments(null, "http", "127.0.0.2", null, true, false)]
    [Arguments(null, "http", "::1", null, true, false)]
    [Arguments(null, "http", "::ffff:127.0.0.1", null, true, false)]
    [Arguments(null, "http", "::ffff:127.0.0.2", null, true, false)]
    [Arguments(null, "http", "::ffff:198.51.100.1", null, false, false)]
    [Arguments(null, "http", Unix, null, true, false)]
    [Arguments("127.0.0.1", "http", "127.0.0.1", null, true, false)]
    [Arguments(Unix, "http", Unix, null, true, false)]
    // Any forwarding header rules out a direct local client.
    [Arguments(null, "http", "127.0.0.1", "X-Forwarded-Proto: https", false, false)]
    [Arguments(null, "http", "::1", "X-Forwarded-For: 127.0.0.1", false, false)]
    [Arguments(null, "http", "::ffff:127.0.0.1", "X-Forwarded-Host: localhost", false, false)]
    [Arguments(null, "http", "127.0.0.1", "x-forwarded-prefix: /", false, false)]
    [Arguments(null, "http", "127.0.0.1", "X-Forwarded-Custom: 1", false, false)]
    [Arguments(null, "http", "127.0.0.1", "forwarded: proto=https", false, false)]
    [Arguments(null, "http", Unix, "X-Forwarded-Proto: https", false, false)]
    [Arguments("192.0.2.10", "http", "127.0.0.1", "X-Forwarded-Proto: https", false, false)]
    // Only a trusted proxy can vouch for HTTPS.
    [Arguments("127.0.0.1", "http", "127.0.0.1", "X-Forwarded-Proto: https", true, true)]
    [Arguments("127.0.0.1", "http", "::ffff:127.0.0.1", "X-Forwarded-Proto: https", true, true)]
    [Arguments("127.0.0.1", "http", "127.0.0.1", "X-Forwarded-Proto: http", false, false)]
    [Arguments("127.0.0.1", "http", "127.0.0.1", "X-Forwarded-For: 198.51.100.1", false, false)]
    [Arguments("127.0.0.1", "http", "127.0.0.1", "Forwarded: proto=https", false, false)]
    [Arguments(Unix, "http", Unix, "X-Forwarded-Proto: https", true, true)]
    [Arguments(Unix, "http", Unix, "X-Forwarded-Proto: http", false, false)]
    [Arguments("192.0.2.10", "http", "198.51.100.1", "X-Forwarded-Proto: https", false, false)]
    public async Task PlainHttpIsLimitedToDirectLocalProbes(string? trustedProxy, string scheme, string peer, string? header, bool probe, bool management)
    {
        var managementCredentials = CreateManagementCredentials(trustedProxy);
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        if (peer == Unix)
            context.Features.Set<IConnectionEndPointFeature>(new UnixEndPointFeature());
        else
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (header?.Split(": ") is [var name, var value])
            context.Request.Headers[name] = value;
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        managementCredentials.UseTrustedProxyForwarding(app);
        app.Run(_ => Task.CompletedTask);
        await app.Build()(context);

        var probeCredentials = new ProbeCredentials(managementCredentials, new ProbeDatabase(new DbContextOptions<StorageContext>()));
        await Assert.That(probeCredentials.IsSecure(context)).IsEqualTo(probe);
        await Assert.That(managementCredentials.IsSecure(context)).IsEqualTo(management);
    }

    [Test]
    public async Task ProbeConnectsOverAUnixSocketWithoutTls()
    {
        var directory = Directory.CreateTempSubdirectory();
        await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
        var (token, hash) = ManagementToken.Generate();
        await fixture.Probes.CreateAsync("alice", "probe", 3, hash);
        var (managementToken, managementHash) = ManagementToken.Generate();
        await new ManagementTokenStore(fixture.Store.Options).CreateAsync("alice", "primary", managementHash);
        string socketPath = Path.Combine(directory.FullName, "s");
        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
            builder.Services.AddSingleton(fixture.Store.Options);
            builder.AddProbing();
            await using var app = builder.Build();
            var managementCredentials = CreateManagementCredentials(null);
            managementCredentials.UseTrustedProxyForwarding(app);
            app.MapProbing(managementCredentials);
            await app.StartAsync();
            using var client = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, cancellationToken) =>
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                },
            })
            { BaseAddress = new Uri("http://localhost") };

            await Assert.That(await StartAsync(token, "X-Forwarded-Proto")).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That(await StartAsync(managementToken, null)).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That(await StartAsync(token, null)).IsEqualTo(HttpStatusCode.Created);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", managementToken);
            using (var probes = await client.GetAsync("/manage/v1/probes"))
                await Assert.That(probes.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await app.StopAsync();

            async Task<HttpStatusCode> StartAsync(string bearer, string? forwardedHeader)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/probe/v1/runs") { Content = JsonContent.Create(new { name = "probe", ipv4 = true, ipv6 = true }) };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                if (forwardedHeader is not null)
                    request.Headers.Add(forwardedHeader, "https");
                using var response = await client.SendAsync(request);
                return response.StatusCode;
            }
        }
        finally
        {
            File.Delete(socketPath);
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    private static ManagementCredentials CreateManagementCredentials(string? trustedProxy) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(trustedProxy is null ? [] : new Dictionary<string, string?> { ["Management:TrustedProxies:0"] = trustedProxy })
        .Build().GetSection("Management"));

    private sealed class UnixEndPointFeature : IConnectionEndPointFeature
    {
        public EndPoint? LocalEndPoint { get; set; } = new UnixDomainSocketEndPoint("probe.sock");
        public EndPoint? RemoteEndPoint { get; set; }
    }
}
