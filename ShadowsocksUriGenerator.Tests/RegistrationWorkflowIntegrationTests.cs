using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Chatbot.Telegram;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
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
            var apiIssue = await IssueRegistrationToken(directory);
            var botIssue = await IssueRegistrationToken(directory, "--hours", "6");
            await Assert.That((apiIssue.ExpiresAt - DateTimeOffset.UtcNow) > TimeSpan.FromHours(23)).IsTrue();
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
                    new { username = "alice", registrationToken = apiIssue.Token }, timeout.Token))
                {
                    await Assert.That(insecure.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                    await AssertNoStore(insecure);
                }

                using (var registered = await Send(client, HttpMethod.Post, "/registration/v1/users", null, true,
                    new { username = "alice", registrationToken = apiIssue.Token }, timeout.Token))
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
                    new { username = "replay", registrationToken = apiIssue.Token }, timeout.Token))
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

                using (var snapshot = await store.LoadAsync(timeout.Token))
                {
                    apiInitialSecret = snapshot.Users.UserDict["alice"].DeliverySecret;
                    await Assert.That(snapshot.Users.UserDict["alice"].Id).IsEqualTo(aliceId);
                }
                using (var beforeRotation = await client.GetAsync($"/sip008/{apiInitialSecret}", timeout.Token))
                    await Assert.That(beforeRotation.StatusCode).IsEqualTo(HttpStatusCode.OK);

                var botReplies = new TelegramReplyHandler();
                using var telegramHttp = new HttpClient(botReplies);
                var logger = new RecordingLogger();
                var bot = new TelegramBotClient(new TelegramBotClientOptions("123456:placeholder"), telegramHttp);
                var handler = new UpdateHandler("examplebot", logger, bot, store);
                await SendBotCommand(handler, 12345, $"/link {botLinkToken}");
                await Assert.That(botReplies.Texts[^1]).IsEqualTo("Your account is linked.");
                using (var linked = await store.LoadAsync(timeout.Token))
                    await Assert.That(linked.Bot!.ChatAssociations[12345]).IsEqualTo(linked.Users.UserDict["alice"].Id);

                using (var rotated = await Send(client, HttpMethod.Post, "/manage/v1/delivery-secret/rotate", apiManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(rotated.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(rotated);
                    using var json = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync(timeout.Token));
                    apiRotatedSecret = json.RootElement.GetProperty("deliverySecret").GetString();
                    await Assert.That(apiRotatedSecret).IsNotNullOrEmpty();
                }
                using (var invalidated = await client.GetAsync($"/sip008/{apiInitialSecret}", timeout.Token))
                    await Assert.That(invalidated.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var replacement = await client.GetAsync($"/sip008/{apiRotatedSecret}", timeout.Token))
                    await Assert.That(replacement.StatusCode).IsEqualTo(HttpStatusCode.OK);
                using (var afterRotation = await store.LoadAsync(timeout.Token))
                {
                    await Assert.That(afterRotation.Users.UserDict["alice"].Id).IsEqualTo(aliceId);
                    await Assert.That(afterRotation.Users.UserDict["alice"].DeliverySecret).IsEqualTo(apiRotatedSecret);
                }

                await SendBotCommand(handler, 67890, $"/register bob {botIssue.Token}");
                var registrationReply = botReplies.Texts[^1];
                await Assert.That(registrationReply).Contains("Registration complete; your account is linked.");
                const string managementMarker = "Management token (shown once): ";
                var markerIndex = registrationReply.IndexOf(managementMarker, StringComparison.Ordinal);
                await Assert.That(markerIndex >= 0).IsTrue();
                botManagementToken = registrationReply.Split('\n')[0][(markerIndex + managementMarker.Length)..];
                using (var registeredByBot = await store.LoadAsync(timeout.Token))
                {
                    var user = registeredByBot.Users.UserDict["bob"];
                    bobId = user.Id;
                    botInitialSecret = user.DeliverySecret;
                    await Assert.That(bobId > 0).IsTrue();
                    await Assert.That(registeredByBot.Bot!.ChatAssociations[67890]).IsEqualTo(bobId);
                }
                using (var beforeBotRotation = await client.GetAsync($"/sip008/{botInitialSecret}", timeout.Token))
                    await Assert.That(beforeBotRotation.StatusCode).IsEqualTo(HttpStatusCode.OK);
                using (var botManagementLink = await Send(client, HttpMethod.Post, "/manage/v1/bot-link", botManagementToken, true, null, timeout.Token))
                {
                    await Assert.That(botManagementLink.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await AssertNoStore(botManagementLink);
                }

                await SendBotCommand(handler, 67890, "/rotate_delivery");
                var rotationReply = botReplies.Texts[^1];
                const string deliveryMarker = "Your delivery secret is now ";
                botRotatedSecret = rotationReply[deliveryMarker.Length..].Split('.')[0];
                await Assert.That(rotationReply).Contains("Existing online config links no longer work.");
                await Assert.That(botRotatedSecret).IsNotEqualTo(botInitialSecret);
                using (var invalidated = await client.GetAsync($"/sip008/{botInitialSecret}", timeout.Token))
                    await Assert.That(invalidated.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var replacement = await client.GetAsync($"/sip008/{botRotatedSecret}", timeout.Token))
                    await Assert.That(replacement.StatusCode).IsEqualTo(HttpStatusCode.OK);
                using (var afterRotation = await store.LoadAsync(timeout.Token))
                {
                    await Assert.That(afterRotation.Users.UserDict["bob"].Id).IsEqualTo(bobId);
                    await Assert.That(afterRotation.Users.UserDict["bob"].DeliverySecret).IsEqualTo(botRotatedSecret);
                }

                var botLogs = string.Join(Environment.NewLine, logger.Messages);
                foreach (var secret in new[] { apiIssue.Token, botIssue.Token, botLinkToken!, apiManagementToken!, apiInitialSecret!, apiRotatedSecret!, botManagementToken!, botInitialSecret!, botRotatedSecret! })
                    await Assert.That(botLogs.Contains(secret, StringComparison.Ordinal)).IsFalse();
                await Assert.That(botLogs).Contains("[sensitive command redacted]");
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
            foreach (var secret in new[] { apiIssue.Token, botIssue.Token, apiManagementToken, botLinkToken, apiInitialSecret, apiRotatedSecret, botManagementToken, botInitialSecret, botRotatedSecret })
                if (!string.IsNullOrEmpty(secret))
                    await Assert.That(serverLogs.Contains(secret, StringComparison.Ordinal)).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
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

        foreach (var path in new[] { "/manage/v1/bot-link", "/manage/v1/delivery-secret/rotate" })
        {
            var operation = paths.GetProperty(path).GetProperty("post");
            await Assert.That(operation.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
            await Assert.That(operation.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
            await Assert.That(operation.GetProperty("description").GetString()).Contains("shown once");
        }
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
                var response = await client.GetAsync("/swagger/v1/swagger.json", cancellationToken);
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
            request.Content = System.Net.Http.Json.JsonContent.Create(body);
        return await client.SendAsync(request, cancellationToken);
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
