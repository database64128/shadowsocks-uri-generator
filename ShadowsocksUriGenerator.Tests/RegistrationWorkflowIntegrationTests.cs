using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ShadowsocksUriGenerator.Tests;

public class RegistrationWorkflowIntegrationTests
{
    [Test]
    public async Task CliApiAndBotRegistrationLinkingAndRotationWorkEndToEnd()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"registration-workflow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var (Token, ExpiresAt) = await IssueRegistrationToken(directory);
            var botIssue = await IssueRegistrationToken(directory, "--hours", "6");
            await Assert.That((ExpiresAt - DateTimeOffset.UtcNow) > TimeSpan.FromHours(23)).IsTrue();
            await Assert.That((botIssue.ExpiresAt - DateTimeOffset.UtcNow) <= TimeSpan.FromHours(6)).IsTrue();
            await Assert.That((botIssue.ExpiresAt - DateTimeOffset.UtcNow) > TimeSpan.FromHours(5)).IsTrue();

            var port = GetPort();
            using var process = StartServer(directory, port);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string? apiManagementToken = null;
            string? botLinkToken = null;
            string? apiInitialSecret = null;
            var aliceId = 0;
            var bobId = 0;
            string? apiRotatedSecret = null;
            string? botManagementToken = null;
            string? botInitialSecret = null;
            string? botRotatedSecret = null;
            try
            {
                using var swaggerResponse = await WaitForServer(process, client, stderr, timeout.Token);
                using var swagger = JsonDocument.Parse(await swaggerResponse.Content.ReadAsStringAsync(timeout.Token));
                await VerifyRegistrationAndManagementOpenApi(swagger.RootElement);

                using (var insecure = await Send(client, HttpMethod.Post, "/registration/v1/users", null, false,
                    new { username = "alice", registrationToken = Token }, timeout.Token))
                {
                    await Assert.That(insecure.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(insecure);
                }

                using (var registered = await Send(client, HttpMethod.Post, "/registration/v1/users", null, true,
                    new { username = "alice", registrationToken = Token }, timeout.Token))
                {
                    await Assert.That(registered.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(registered);
                    using var json = JsonDocument.Parse(await registered.Content.ReadAsStringAsync(timeout.Token));
                    aliceId = json.RootElement.GetProperty("userId").GetInt32();
                    apiManagementToken = json.RootElement.GetProperty("accessToken").GetString();
                    await Assert.That(aliceId > 0).IsTrue();
                    await Assert.That(apiManagementToken).IsNotNullOrEmpty();
                }

                using (var replay = await Send(client, HttpMethod.Post, "/registration/v1/users", null, true,
                    new { username = "replay", registrationToken = Token }, timeout.Token))
                {
                    await Assert.That(replay.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(replay);
                }

                using (var insecureManagement = await Send(client, HttpMethod.Post, "/manage/v1/bot-link", apiManagementToken, false, null, timeout.Token))
                {
                    await Assert.That(insecureManagement.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(insecureManagement);
                }
                using (var unauthenticated = await Send(client, HttpMethod.Post, "/manage/v1/bot-link", null, true, null, timeout.Token))
                {
                    await Assert.That(unauthenticated.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(unauthenticated);
                }

                using (var issuedLink = await Send(client, HttpMethod.Post, "/manage/v1/bot-link", apiManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(issuedLink.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(issuedLink);
                    using var json = JsonDocument.Parse(await issuedLink.Content.ReadAsStringAsync(timeout.Token));
                    botLinkToken = json.RootElement.GetProperty("token").GetString();
                    await Assert.That(botLinkToken).IsNotNullOrEmpty();
                }

                var alice = await store.FindUserAsync("alice", timeout.Token);
                apiInitialSecret = alice!.DeliverySecret;
                await Assert.That(alice.Id).IsEqualTo(aliceId);
                using (var unauthGetSecret = await Send(client, HttpMethod.Get, "/manage/v1/delivery-secret", null, true, null, timeout.Token))
                {
                    await Assert.That(unauthGetSecret.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(unauthGetSecret);
                }
                using (var insecureGetSecret = await Send(client, HttpMethod.Get, "/manage/v1/delivery-secret", apiManagementToken, false, null, timeout.Token))
                {
                    await Assert.That(insecureGetSecret.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(insecureGetSecret);
                }
                using (var currentSecret = await Send(client, HttpMethod.Get, "/manage/v1/delivery-secret", apiManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(currentSecret.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(currentSecret);
                    using var json = JsonDocument.Parse(await currentSecret.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("deliverySecret").GetString()).IsEqualTo(apiInitialSecret);
                }
                using (var beforeRotation = await client.GetAsync($"/sip008/{apiInitialSecret}", timeout.Token))
                    await Assert.That(beforeRotation.StatusCode).IsEqualTo(HttpStatusCode.OK);

                var botReplies = new TelegramReplyHandler();
                using var telegramHttp = new HttpClient(botReplies);
                var logger = new RecordingLogger();
                var bot = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), telegramHttp);
                var handler = new UpdateHandler("examplebot", logger, bot, store.Options);
                await SendBotCommand(handler, 12345, $"/link {botLinkToken}");
                await Assert.That(botReplies.Texts[^1]).IsEqualTo("Your account is linked.");
                await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 12345, timeout.Token))).UserId).IsEqualTo(aliceId);

                using (var rotated = await Send(client, HttpMethod.Post, "/manage/v1/delivery-secret/rotate", apiManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(rotated.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(rotated);
                    using var json = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync(timeout.Token));
                    apiRotatedSecret = json.RootElement.GetProperty("deliverySecret").GetString();
                    await Assert.That(apiRotatedSecret).IsNotNullOrEmpty();
                }
                using (var afterRotateGetSecret = await Send(client, HttpMethod.Get, "/manage/v1/delivery-secret", apiManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(afterRotateGetSecret.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(afterRotateGetSecret);
                    using var json = JsonDocument.Parse(await afterRotateGetSecret.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("deliverySecret").GetString()).IsEqualTo(apiRotatedSecret);
                }
                using (var invalidated = await client.GetAsync($"/sip008/{apiInitialSecret}", timeout.Token))
                    await Assert.That(invalidated.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var replacement = await client.GetAsync($"/sip008/{apiRotatedSecret}", timeout.Token))
                    await Assert.That(replacement.StatusCode).IsEqualTo(HttpStatusCode.OK);
                alice = await store.FindUserAsync("alice", timeout.Token);
                await Assert.That(alice!.Id).IsEqualTo(aliceId);
                await Assert.That(alice.DeliverySecret).IsEqualTo(apiRotatedSecret);

                await SendBotCommand(handler, 67890, $"/register bob {botIssue.Token}");
                var registrationReply = botReplies.Texts[^1];
                await Assert.That(registrationReply).Contains("Registration complete; your account is linked");
                botManagementToken = ExtractMarkdownCodeBlock(registrationReply);
                var bob = await store.FindUserAsync("bob", timeout.Token);
                bobId = bob!.Id;
                botInitialSecret = bob.DeliverySecret;
                await Assert.That(bobId > 0).IsTrue();
                await Assert.That((await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 67890, timeout.Token))).UserId).IsEqualTo(bobId);
                using (var beforeBotRotation = await client.GetAsync($"/sip008/{botInitialSecret}", timeout.Token))
                    await Assert.That(beforeBotRotation.StatusCode).IsEqualTo(HttpStatusCode.OK);
                using (var botManagementLink = await Send(client, HttpMethod.Post, "/manage/v1/bot-link", botManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(botManagementLink.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(botManagementLink);
                }

                await SendBotCommand(handler, 67890, "/rotate_delivery");
                var rotationReply = botReplies.Texts[^1];
                botRotatedSecret = ExtractMarkdownCodeBlock(rotationReply);
                await Assert.That(rotationReply).Contains("Existing online config links no longer work");
                await Assert.That(botRotatedSecret).IsNotEqualTo(botInitialSecret);
                using (var invalidated = await client.GetAsync($"/sip008/{botInitialSecret}", timeout.Token))
                    await Assert.That(invalidated.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var replacement = await client.GetAsync($"/sip008/{botRotatedSecret}", timeout.Token))
                    await Assert.That(replacement.StatusCode).IsEqualTo(HttpStatusCode.OK);
                bob = await store.FindUserAsync("bob", timeout.Token);
                await Assert.That(bob!.Id).IsEqualTo(bobId);
                await Assert.That(bob.DeliverySecret).IsEqualTo(botRotatedSecret);

                using (var insecureRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, false, new { name = "alicia" }, timeout.Token))
                {
                    await Assert.That(insecureRename.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(insecureRename);
                }
                using (var unauthRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", null, true, new { name = "alicia" }, timeout.Token))
                {
                    await Assert.That(unauthRename.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(unauthRename);
                }
                using (var invalidRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, true, new { name = "bad/name" }, timeout.Token))
                {
                    await Assert.That(invalidRename.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                    await AssertNoStore(invalidRename);
                }
                using (var missingNameRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, true, new { }, timeout.Token))
                {
                    await Assert.That(missingNameRename.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                    await AssertNoStore(missingNameRename);
                }
                using (var conflictRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, true, new { name = "bob" }, timeout.Token))
                {
                    await Assert.That(conflictRename.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
                    await AssertNoStore(conflictRename);
                }
                using (var sameNameRename = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, true, new { name = "alice" }, timeout.Token))
                {
                    await Assert.That(sameNameRename.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
                    await AssertNoStore(sameNameRename);
                }
                using (var renamedAlice = await Send(client, HttpMethod.Patch, "/manage/v1/user", apiManagementToken, true, new { name = "alicia" }, timeout.Token))
                {
                    await Assert.That(renamedAlice.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                    await AssertNoStore(renamedAlice);
                }
                await Assert.That(await store.FindUserAsync("alice", timeout.Token)).IsNull();
                var alicia = await store.FindUserAsync("alicia", timeout.Token);
                await Assert.That(alicia).IsNotNull();
                await Assert.That(alicia!.Id).IsEqualTo(aliceId);
                await Assert.That(alicia.DeliverySecret).IsEqualTo(apiRotatedSecret);
                using (var oocAfterRename = await client.GetAsync($"/ooc/v1/{apiRotatedSecret}", timeout.Token))
                {
                    await Assert.That(oocAfterRename.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await oocAfterRename.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("username").GetString()).IsEqualTo("alicia");
                }
                using (var secretAfterRename = await Send(client, HttpMethod.Get, "/manage/v1/delivery-secret", apiManagementToken, true, null, timeout.Token))
                    await Assert.That(secretAfterRename.StatusCode).IsEqualTo(HttpStatusCode.OK);

                await SendBotCommand(handler, 67890, "/user_rename alicia");
                await Assert.That(botReplies.Texts[^1]).Contains("already in use");
                await SendBotCommand(handler, 67890, "/user_rename bobby");
                await Assert.That(botReplies.Texts[^1]).Contains("Username changed");
                await Assert.That(await store.FindUserAsync("bob", timeout.Token)).IsNull();
                var bobby = await store.FindUserAsync("bobby", timeout.Token);
                await Assert.That(bobby).IsNotNull();
                await Assert.That(bobby!.Id).IsEqualTo(bobId);
                using (var oocBobAfterRename = await client.GetAsync($"/ooc/v1/{botRotatedSecret}", timeout.Token))
                {
                    await Assert.That(oocBobAfterRename.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await oocBobAfterRename.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("username").GetString()).IsEqualTo("bobby");
                }

                var botLogs = string.Join(Environment.NewLine, logger.Messages);
                foreach (var secret in new[] { Token, botIssue.Token, botLinkToken!, apiManagementToken!, apiInitialSecret!, apiRotatedSecret!, botManagementToken!, botInitialSecret!, botRotatedSecret! })
                    await Assert.That(botLogs.Contains(secret, StringComparison.Ordinal)).IsFalse();
                await Assert.That(botLogs).Contains("/rotate_delivery");
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }

            var serverLogs = await stdout + await stderr;
            foreach (var secret in new[] { Token, botIssue.Token, apiManagementToken, botLinkToken, apiInitialSecret, apiRotatedSecret, botManagementToken, botInitialSecret, botRotatedSecret })
                if (!string.IsNullOrEmpty(secret))
                    await Assert.That(serverLogs.Contains(secret, StringComparison.Ordinal)).IsFalse();
            await Assert.That(serverLogs.Contains("user hash", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(serverLogs).Contains($"Registered user alice (user ID {aliceId})");
            await Assert.That(serverLogs).Contains($"Issued Telegram linking token for alice (user ID {aliceId})");
            await Assert.That(serverLogs).Contains($"alice (user ID {aliceId}) retrieved delivery secret");
            await Assert.That(serverLogs).Contains($"alice (user ID {aliceId}) rotated delivery secret");
            await Assert.That(serverLogs).Contains("Owner mutation PATCH /manage/v1/user by alice");
            await Assert.That(serverLogs).Contains("HTTP GET /sip008/<redacted>");
            await Assert.That(serverLogs).Contains("HTTP GET /ooc/v1/<redacted>");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(string Token, DateTimeOffset ExpiresAt)> IssueRegistrationToken(string directory, params string[] arguments)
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
        info.ArgumentList.Add("registration");
        info.ArgumentList.Add("issue");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start registration CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        var output = await stdout;
        var error = await stderr;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Registration CLI exited with code {process.ExitCode}: {error}{output}");
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var token = lines.Single(line => line.StartsWith("Registration token: ", StringComparison.Ordinal))["Registration token: ".Length..];
        var expiresAt = DateTimeOffset.Parse(lines.Single(line => line.StartsWith("Expires at: ", StringComparison.Ordinal))["Expires at: ".Length..], CultureInfo.InvariantCulture, DateTimeStyles.None);
        return (token, expiresAt);
    }

    private static async Task VerifyRegistrationAndManagementOpenApi(JsonElement document)
    {
        var paths = document.GetProperty("paths");
        var registration = paths.GetProperty("/registration/v1/users").GetProperty("post");
        await Assert.That(registration.GetProperty("description").GetString()).Contains("Requires HTTPS");
        await Assert.That(registration.TryGetProperty("security", out _)).IsFalse();
        await Assert.That(registration.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();

        var renameUser = paths.GetProperty("/manage/v1/user").GetProperty("patch");
        await Assert.That(renameUser.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
        await Assert.That(renameUser.GetProperty("responses").TryGetProperty("204", out _)).IsTrue();
        await Assert.That(renameUser.GetProperty("responses").TryGetProperty("400", out _)).IsTrue();
        await Assert.That(renameUser.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
        await Assert.That(renameUser.GetProperty("responses").TryGetProperty("409", out _)).IsTrue();
        await Assert.That(renameUser.GetProperty("responses").TryGetProperty("503", out _)).IsTrue();

        var getDeliverySecret = paths.GetProperty("/manage/v1/delivery-secret").GetProperty("get");
        await Assert.That(getDeliverySecret.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
        await Assert.That(getDeliverySecret.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
        await Assert.That(getDeliverySecret.GetProperty("responses").TryGetProperty("200", out _)).IsTrue();

        var botLink = paths.GetProperty("/manage/v1/bot-link").GetProperty("post");
        await Assert.That(botLink.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
        await Assert.That(botLink.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
        await Assert.That(botLink.GetProperty("description").GetString()).Contains("shown once");

        var rotateDelivery = paths.GetProperty("/manage/v1/delivery-secret/rotate").GetProperty("post");
        await Assert.That(rotateDelivery.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
        await Assert.That(rotateDelivery.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
        await Assert.That(rotateDelivery.GetProperty("description").GetString()).Contains("new delivery secret");
        await Assert.That(document.GetProperty("components").GetProperty("securitySchemes").GetProperty("ManagementBearer").GetProperty("scheme").GetString()).IsEqualTo("bearer");
    }

    private static int GetPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process StartServer(string directory, int port)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(typeof(OnlineConfigEndpoints).Assembly.Location);
        info.ArgumentList.Add("--urls");
        info.ArgumentList.Add($"http://127.0.0.1:{port}");
        info.ArgumentList.Add("--Management:TrustedProxies:0=127.0.0.1");
        return Process.Start(info) ?? throw new InvalidOperationException("Failed to start API server.");
    }

    private static async Task<HttpResponseMessage> WaitForServer(Process process, HttpClient client, Task<string> stderr, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"Server exited with code {process.ExitCode}: {await stderr.WaitAsync(cancellationToken)}");
            try
            {
                var response = await client.GetAsync("/openapi/v1.json", cancellationToken);
                response.EnsureSuccessStatusCode();
                return response;
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? bearer, bool forwardedHttps, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (forwardedHttps)
            request.Headers.Add("X-Forwarded-Proto", "https");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, cancellationToken);
    }

    private static string ExtractMarkdownCodeBlock(string text)
    {
        string firstLine = text.Split('\n')[0];
        int end = firstLine.LastIndexOf('`');
        int start = end > 0 ? firstLine.LastIndexOf('`', end - 1) : -1;
        if (start < 0 || end <= start)
            throw new InvalidOperationException("Expected a MarkdownV2 code span in the reply.");
        return firstLine[(start + 1)..end];
    }

    private static async Task AssertNoStore(HttpResponseMessage response) =>
        await Assert.That(response.Headers.CacheControl?.NoStore == true).IsTrue();

    private static async Task SendBotCommand(UpdateHandler handler, long telegramUserId, string text)
    {
        var updates = Channel.CreateUnbounded<Update>();
        updates.Writer.TryWrite(new Update
        {
            Id = 1,
            Message = new Message
            {
                Id = 1,
                Chat = new Chat { Id = telegramUserId, Type = ChatType.Private },
                From = new Telegram.Bot.Types.User { Id = telegramUserId, FirstName = "Test" },
                Text = text,
            },
        });
        updates.Writer.Complete();
        await handler.RunAsync(updates.Reader);
    }

    private sealed class TelegramReplyHandler : HttpMessageHandler
    {
        public List<string> Texts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Texts.Add(json.RootElement.GetProperty("text").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true,\"result\":{\"message_id\":1,\"date\":0,\"chat\":{\"id\":1,\"type\":\"private\"}}}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
