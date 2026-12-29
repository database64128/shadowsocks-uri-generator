using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class DeliveryIntegrationTests
{
    [Test]
    public async Task ServerReadsCoherentDatabaseSessionsAndObservesLaterWrites()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-server-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
                db.Groups.Add(new GroupRecord { Id = 1, Name = "group" });
                db.Memberships.Add(new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "password" });
                db.Nodes.Add(new NodeRecord { GroupId = 1, Name = "node", Uuid = Guid.NewGuid(), Host = "before.example.com", Port = 8388 });
                return Task.CompletedTask;
            });
            var port = GetPort();
            using var process = StartServer(directory, port);
            var stderr = process.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await WaitForServer(process, client, stderr, timeout.Token);
                using var first = JsonDocument.Parse(await client.GetStringAsync("/sip008/alice-id", timeout.Token));
                await Assert.That(first.RootElement.GetProperty("servers")[0].GetProperty("server").GetString()).IsEqualTo("before.example.com");
                foreach (var route in new[] { "/ooc/v1/alice-id", "/shadowsocks-go/clients/alice-id", "/sing-box/outbounds/alice-id" })
                {
                    using var response = await client.GetAsync(route, timeout.Token);
                    await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                }
                var edit = await new NodeDatabase(store.Options).EditAsync(
                    "group", "node", "after.example.com", 0, null, null, null, null,
                    unsetPlugin: false, owner: null, unsetOwner: false, clearTags: false,
                    addTags: [], removeTags: [], identityPsks: [], clearIPSKs: false);
                await Assert.That(edit.Status).IsEqualTo(NodeMutationStatus.Success);
                await Assert.That((await store.FindNodeAsync("group", "node"))!.EndpointVersion).IsEqualTo(1L);
                using var second = JsonDocument.Parse(await client.GetStringAsync("/sip008/alice-id", timeout.Token));
                await Assert.That(second.RootElement.GetProperty("servers")[0].GetProperty("server").GetString()).IsEqualTo("after.example.com");
                using var missing = await client.GetAsync("/sip008/missing", timeout.Token);
                await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
                await Assert.That(File.Exists(Path.Combine(directory, "Nodes.json"))).IsFalse();
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await stderr;
                process.Dispose();
            }
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RefusesUnmigratedDataAndWebhookWithoutSecret()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-server-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), "{}");
            using (var process = StartServer(directory, GetPort()))
            {
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsNotEqualTo(0);
                await Assert.That(await stderr).Contains("Run the rescue migrate-json command");
                await Assert.That(File.Exists(Path.Combine(directory, ApplicationDatabase.DefaultFileName))).IsFalse();
            }
            using (var process = StartServer(directory, GetPort(), "--TelegramBotWebhook:Url=https://example.com/webhook", "--TelegramBot:BotToken=123456:placeholder"))
            {
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsNotEqualTo(0);
                await Assert.That(await stderr).Contains("Telegram webhook requires a secret token");
            }
            using (var process = StartServer(directory, GetPort(), "--TelegramBotWebhook:Url=https://example.com/webhook", $"--TelegramBotWebhook:SecretToken={new string('s', 32)}"))
            {
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsNotEqualTo(0);
                await Assert.That(await stderr).Contains("TelegramBot:BotToken");
            }
            using (var process = StartServer(directory, GetPort(), "--ScheduledTasks:Enabled=true", "--ScheduledTasks:IntervalSecs=0"))
            {
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsNotEqualTo(0);
                await Assert.That(await stderr).Contains("ScheduledTasks:IntervalSecs");
            }
            foreach (var badConnectionString in new[] { "Data Source=:memory:", "Data Source=data.db;Mode=ReadOnly", "Data Source=file:data.db" })
            {
                using var process = StartServer(directory, GetPort(), $"--ConnectionStrings:Storage={badConnectionString}");
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsEqualTo(1);
                await Assert.That(await stderr).Contains("ConnectionStrings:Storage");
            }
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ServerRunsScheduledTasksFromSqlite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
                return Task.CompletedTask;
            });
            var port = GetPort();
            using var process = StartServer(
                directory,
                port,
                "--ScheduledTasks:Enabled=true",
                "--ScheduledTasks:IntervalSecs=3600",
                "--ScheduledTasks:PullFromServers=false",
                "--ScheduledTasks:DeployToServers=false");
            var stderr = process.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await WaitForServer(process, client, stderr, timeout.Token);
                await Task.Delay(500, timeout.Token);
                await Assert.That(process.HasExited).IsFalse();
                using var response = await client.GetAsync("/sip008/alice-id", timeout.Token);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                await stderr;
                process.Dispose();
            }
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static int GetPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static Process StartServer(string directory, int port, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardError = true };
        info.ArgumentList.Add(typeof(OnlineConfigEndpoints).Assembly.Location);
        info.ArgumentList.Add("--urls");
        info.ArgumentList.Add($"http://127.0.0.1:{port}");
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Failed to start API server.");
    }

    private static async Task WaitForServer(Process process, HttpClient client, Task<string> stderr, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"Server exited with code {process.ExitCode}: {await stderr.WaitAsync(cancellationToken)}");
            try
            {
                using var response = await client.GetAsync("/openapi/v1.json", cancellationToken);
                response.EnsureSuccessStatusCode();
                return;
            }
            catch (HttpRequestException) when (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }
}
