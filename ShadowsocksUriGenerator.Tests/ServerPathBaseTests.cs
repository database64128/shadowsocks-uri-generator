using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ServerPathBaseTests
{
    [Test]
    [Arguments(null, null)]
    [Arguments("", null)]
    [Arguments("/secret", "/secret")]
    [Arguments("/secret/", "/secret")]
    [Arguments("/nested/secret-Prefix", "/nested/secret-Prefix")]
    [Arguments("/nested/secret-Prefix/", "/nested/secret-Prefix")]
    [Arguments("/v1.0/ad304cf2-98f8-44d3-824d-b8931d5e724c", "/v1.0/ad304cf2-98f8-44d3-824d-b8931d5e724c")]
    public async Task LoadNormalizesValidPrefixes(string? configured, string? expected)
    {
        var pathBase = configured is null ? Load() : Load((ServerPathBase.ConfigurationKey, configured));
        await Assert.That(pathBase?.Prefix.Value).IsEqualTo(expected);
    }

    [Test]
    [Arguments(" ")]
    [Arguments("/")]
    [Arguments("//")]
    [Arguments("secret")]
    [Arguments(" /secret")]
    [Arguments("/secret ")]
    [Arguments("/a b")]
    [Arguments("/a//b")]
    [Arguments("/a//")]
    [Arguments("/.")]
    [Arguments("/..")]
    [Arguments("/a/./b")]
    [Arguments("/a/../b")]
    [Arguments("/a?b")]
    [Arguments("/a#b")]
    [Arguments("/a\\b")]
    [Arguments("/a%2Fb")]
    [Arguments("/a\nb")]
    public async Task LoadRejectsInvalidPrefixes(string configured)
    {
        await Assert.That(() => Load((ServerPathBase.ConfigurationKey, configured))).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task LoadRejectsNonScalarConfiguration()
    {
        await Assert.That(() => Load((ServerPathBase.ConfigurationKey, ""), ($"{ServerPathBase.ConfigurationKey}:0", "/secret")))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments("/")]
    [Arguments("secret")]
    [Arguments("/a/../b")]
    public async Task InvalidPathBasePreventsStartupBeforeDatabaseIsOpened(string configured)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var error = await Assert.That(() => ServerProcess.StartAsync(directory.FullName, $"--{ServerPathBase.ConfigurationKey}={configured}"))
                .Throws<InvalidOperationException>();
            await Assert.That(error!.Message).Contains("(exit code 1)");
            await Assert.That(error.Message).Contains(ServerPathBase.ConfigurationKey);
            await Assert.That(File.Exists(Path.Combine(directory.FullName, ApplicationDatabase.DefaultFileName))).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    [Arguments("/secret-Prefix/", "/secret-Prefix")]
    [Arguments("/nested/secret-Prefix", "/nested/secret-Prefix")]
    public async Task ConfiguredPathBaseMountsAllRoutesAndRejectsUnmatchedRequests(string configured, string expectedPrefix)
    {
        var directory = Directory.CreateTempSubdirectory();
        const string deliverySecret = "delivery-secret-value";
        const string webhookSecret = "webhook-secret-token-0123456789abcdef";
        string managementToken;
        string probeToken;
        string logs;
        try
        {
            using (var store = await ApplicationDatabase.OpenAsync(directory.FullName))
            {
                await store.WriteAsync(db =>
                {
                    db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = deliverySecret });
                    db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha", OwnerUserId = 1 });
                    db.Memberships.Add(new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "node-password" });
                    db.Nodes.Add(new NodeRecord { GroupId = 1, Name = "edge", Uuid = Guid.CreateVersion7(), Host = "edge.example", Port = 8388 });
                    return Task.CompletedTask;
                });

                var (token, hash) = ManagementToken.Generate();
                managementToken = token;
                await Assert.That(await new ManagementTokenStore(store.Options).CreateAsync("alice", "primary", hash)).IsEqualTo(ManagementTokenStatus.Success);

                var (generatedProbeToken, probeHash) = ManagementToken.Generate();
                probeToken = generatedProbeToken;
                var (probeStatus, _) = await new ProbeDatabase(store.Options).CreateAsync("alice", "local-probe", 3, probeHash);
                await Assert.That(probeStatus).IsEqualTo(ProbeMutationStatus.Success);
            }

            await using (var server = await ServerProcess.StartAsync(
                directory.FullName,
                $"--{ServerPathBase.ConfigurationKey}={configured}",
                "--Management:TrustedProxies:0=127.0.0.1",
                "--TelegramBot:BotToken=123456:test-token",
                "--TelegramBotWebhook:Url=https://127.0.0.1.invalid/webhook",
                $"--TelegramBotWebhook:SecretToken={webhookSecret}"))
            {
                var baseUri = new Uri(server.Addresses[0]);
                using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = baseUri };

                // OpenAPI and API docs work under the configured prefix.
                using (var openApi = await server.Client.GetAsync($"{expectedPrefix}/openapi/v1.json"))
                {
                    await Assert.That(openApi.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var document = JsonDocument.Parse(await openApi.Content.ReadAsStringAsync());
                    await Assert.That(document.RootElement.GetProperty("servers")[0].GetProperty("url").GetString())
                        .IsEqualTo($"http://127.0.0.1:{baseUri.Port}{expectedPrefix}");
                }

                await CheckDocsRedirectAsync(noRedirect, $"{expectedPrefix}/swagger", $"{expectedPrefix}/swagger/index.html");
                await CheckDocsRedirectAsync(noRedirect, $"{expectedPrefix}/api-docs", $"{expectedPrefix}/api-docs/index.html");
                using (var swaggerUi = await server.Client.GetAsync($"{expectedPrefix}/swagger/"))
                    await Assert.That(swaggerUi.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(await server.Client.GetStringAsync($"{expectedPrefix}/swagger/index.js")).Contains("../openapi/v1.json");
                using (var redoc = await server.Client.GetAsync($"{expectedPrefix}/api-docs/"))
                    await Assert.That(redoc.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(await server.Client.GetStringAsync($"{expectedPrefix}/api-docs/index.js")).Contains("../openapi/v1.json");

                // Online config delivery works under the prefix.
                using (var ooc = await server.Client.GetAsync($"{expectedPrefix}/ooc/v1/{deliverySecret}"))
                {
                    await Assert.That(ooc.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var doc = JsonDocument.Parse(await ooc.Content.ReadAsStringAsync());
                    await Assert.That(doc.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
                }
                using (var sip008 = await server.Client.GetAsync($"{expectedPrefix}/sip008/{deliverySecret}"))
                    await Assert.That(sip008.StatusCode).IsEqualTo(HttpStatusCode.OK);

                // Registration, management, probe, and Telegram webhook routes work under the prefix.
                using (var reg = await server.Client.PostAsJsonAsync($"{expectedPrefix}/registration/v1/users", new { username = "bob", token = "bad" }))
                    await Assert.That(reg.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

                using (var groups = new HttpRequestMessage(HttpMethod.Get, $"{expectedPrefix}/manage/v1/groups"))
                {
                    groups.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementToken);
                    groups.Headers.Add("X-Forwarded-Proto", "https");
                    using var response = await server.Client.SendAsync(groups);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                }

                using (var run = new HttpRequestMessage(HttpMethod.Post, $"{expectedPrefix}/probe/v1/runs"))
                {
                    run.Headers.Authorization = new AuthenticationHeaderValue("Bearer", probeToken);
                    run.Content = JsonContent.Create(new ProbeRunRequest { Name = "local-probe", Ipv4 = true, Ipv6 = false });
                    using var response = await server.Client.SendAsync(run);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Created);
                }

                using (var webhook = new HttpRequestMessage(HttpMethod.Post, $"{expectedPrefix}/flight-attendant"))
                {
                    webhook.Headers.Add("X-Telegram-Bot-Api-Secret-Token", webhookSecret);
                    webhook.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    using var response = await server.Client.SendAsync(webhook);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                }

                // Trusted X-Forwarded-Prefix composes ahead of PathBase but never bypasses PathBase.
                using (var composed = new HttpRequestMessage(HttpMethod.Get, $"{expectedPrefix}/openapi/v1.json"))
                {
                    composed.Headers.Add("X-Forwarded-Proto", "https");
                    composed.Headers.Add("X-Forwarded-Prefix", "/outer/");
                    using var response = await server.Client.SendAsync(composed);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                    await Assert.That(doc.RootElement.GetProperty("servers")[0].GetProperty("url").GetString())
                        .IsEqualTo($"https://127.0.0.1:{baseUri.Port}/outer{expectedPrefix}");
                }

                using (var bypassAttempt = new HttpRequestMessage(HttpMethod.Get, "/openapi/v1.json"))
                {
                    bypassAttempt.Headers.Add("X-Forwarded-Proto", "https");
                    bypassAttempt.Headers.Add("X-Forwarded-Prefix", expectedPrefix);
                    using var response = await server.Client.SendAsync(bypassAttempt);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                }

                // Requests outside the prefix, with wrong casing, or matching only a partial segment return 404.
                foreach (string rejected in new[]
                {
                    "/",
                    expectedPrefix,
                    $"{expectedPrefix}/",
                    "/openapi/v1.json",
                    "/swagger",
                    "/swagger/",
                    "/api-docs",
                    "/api-docs/",
                    $"/ooc/v1/{deliverySecret}",
                    $"/sip008/{deliverySecret}",
                    $"{expectedPrefix.ToLowerInvariant()}/openapi/v1.json",
                    $"{expectedPrefix.ToUpperInvariant()}/openapi/v1.json",
                    $"{expectedPrefix}2/openapi/v1.json",
                    $"{expectedPrefix}-extra/openapi/v1.json",
                })
                {
                    using var response = await noRedirect.GetAsync(rejected);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(rejected);
                }

                // Authenticated POST/GET endpoints outside the prefix still return 404, not 401/405.
                using (var unprefixedGroups = new HttpRequestMessage(HttpMethod.Get, "/manage/v1/groups"))
                {
                    unprefixedGroups.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementToken);
                    unprefixedGroups.Headers.Add("X-Forwarded-Proto", "https");
                    using var response = await server.Client.SendAsync(unprefixedGroups);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                }
                using (var unprefixedProbe = new HttpRequestMessage(HttpMethod.Post, "/probe/v1/runs"))
                {
                    unprefixedProbe.Headers.Authorization = new AuthenticationHeaderValue("Bearer", probeToken);
                    unprefixedProbe.Content = JsonContent.Create(new ProbeRunRequest { Name = "local-probe", Ipv4 = true, Ipv6 = false });
                    using var response = await server.Client.SendAsync(unprefixedProbe);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                }
                using (var unprefixedRegistration = await server.Client.PostAsJsonAsync("/registration/v1/users", new { username = "bob", token = "bad" }))
                    await Assert.That(unprefixedRegistration.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var unprefixedWebhook = new HttpRequestMessage(HttpMethod.Post, "/flight-attendant"))
                {
                    unprefixedWebhook.Headers.Add("X-Telegram-Bot-Api-Secret-Token", webhookSecret);
                    unprefixedWebhook.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    using var response = await server.Client.SendAsync(unprefixedWebhook);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                }

                // Dot-segment traversal in the raw request target must not escape the prefix.
                string rawResponse = await SendRawGetAsync(baseUri.Port, $"{expectedPrefix}/../openapi/v1.json");
                await Assert.That(rawResponse).StartsWith("HTTP/1.1 404 ");

                logs = await server.StopAsync();
            }

            // Neither the secret prefix nor the delivery secret may appear in request logs.
            await Assert.That(logs.Contains("secret-Prefix", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(logs.Contains(deliverySecret, StringComparison.Ordinal)).IsFalse();
            await Assert.That(logs.Contains("HTTP GET /ooc/v1/<redacted> by alice (user ID 1)", StringComparison.Ordinal)).IsTrue();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task MiddlewareRestoresPathAndPathBaseAfterExecutionAndOnException()
    {
        var pathBase = Load((ServerPathBase.ConfigurationKey, "/secret"))!;
        var app = new ApplicationBuilder(new EmptyServiceProvider());
        pathBase.Use(app);
        app.Run(context =>
        {
            if (context.Request.Path == "/boom")
                throw new InvalidOperationException("boom");
            if (context.Request.PathBase != "/outer/secret" || context.Request.Path != "/ok")
                throw new InvalidOperationException($"Unexpected path state: '{context.Request.PathBase}' + '{context.Request.Path}'.");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        var pipeline = app.Build();

        var ok = new DefaultHttpContext();
        ok.Request.PathBase = "/outer";
        ok.Request.Path = "/secret/ok";
        await pipeline(ok);
        await Assert.That(ok.Response.StatusCode).IsEqualTo(StatusCodes.Status204NoContent);
        await Assert.That(ok.Request.PathBase.Value).IsEqualTo("/outer");
        await Assert.That(ok.Request.Path.Value).IsEqualTo("/secret/ok");

        var boom = new DefaultHttpContext();
        boom.Request.PathBase = "/outer";
        boom.Request.Path = "/secret/boom";
        await Assert.That(() => pipeline(boom)).Throws<InvalidOperationException>();
        await Assert.That(boom.Request.PathBase.Value).IsEqualTo("/outer");
        await Assert.That(boom.Request.Path.Value).IsEqualTo("/secret/boom");
    }

    private static async Task CheckDocsRedirectAsync(HttpClient client, string path, string expectedTargetPath)
    {
        using var redirect = await client.GetAsync(path);
        await Assert.That(redirect.StatusCode).IsEqualTo(HttpStatusCode.MovedPermanently);
        await Assert.That(redirect.Headers.Location).IsNotNull();
        var resolved = new Uri(new Uri(client.BaseAddress!, path), redirect.Headers.Location!);
        await Assert.That(resolved.AbsolutePath).IsEqualTo(expectedTargetPath);
        using var page = await client.GetAsync(resolved);
        await Assert.That(page.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    private static async Task<string> SendRawGetAsync(int port, string rawTarget)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = tcp.GetStream();
        byte[] request = Encoding.ASCII.GetBytes($"GET {rawTarget} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return await reader.ReadToEndAsync();
    }

    private static ServerPathBase? Load(params (string Key, string? Value)[] entries) =>
        ServerPathBase.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)))
            .Build());

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
