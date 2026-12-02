using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server.Handlers;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class SqliteDeliveryIntegrationTests
{
    [Test]
    public async Task ServerReadsCoherentDatabaseSnapshotsAndObservesLaterWrites()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-server-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
                snapshot.Users.UserDict["alice"].AddCredential("group", "aes-256-gcm", "password");
                snapshot.Nodes.AddGroup("group");
                snapshot.Nodes.Groups["group"].NodeDict.Add("node", new Node { Host = "before.example.com", Port = 8388 });
                await store.SaveAsync(snapshot);
            }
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
                using (var changed = await store.LoadAsync())
                {
                    changed.Nodes.Groups["group"].NodeDict["node"].Host = "after.example.com";
                    await store.SaveAsync(changed);
                }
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
            Directory.Delete(directory, recursive: true);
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
            using (var process = StartServer(directory, GetPort(), "--TelegramBotWebhook:Url=https://example.com/webhook"))
            {
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
                await Assert.That(process.ExitCode).IsNotEqualTo(0);
                await Assert.That(await stderr).Contains("Telegram webhook requires a secret token");
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task ServerRunsScheduledGenerationFromSqlite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-db-worker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
                snapshot.Settings.ServicePullFromServers = false;
                snapshot.Settings.ServiceGenerateOnlineConfig = true;
                snapshot.Settings.ServiceRunIntervalSecs = 3600;
                snapshot.Settings.OnlineConfigOutputDirectory = "generated";
                await store.SaveAsync(snapshot);
            }
            var port = GetPort();
            using var process = StartServer(directory, port, "--ScheduledTasks:Enabled=true");
            var stderr = process.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await WaitForServer(process, client, stderr, timeout.Token);
                var output = Path.Combine(directory, "generated", "alice-id.json");
                while (true)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"Server exited with code {process.ExitCode}: {await stderr.WaitAsync(timeout.Token)}");
                    using var current = await store.LoadAsync(timeout.Token);
                    if (current.Revision >= 2)
                        break;
                    await Task.Delay(100, timeout.Token);
                }
                using var json = JsonDocument.Parse(await File.ReadAllTextAsync(output, timeout.Token));
                await Assert.That(json.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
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
            Directory.Delete(directory, recursive: true);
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
                using var response = await client.GetAsync("/swagger/v1/swagger.json", cancellationToken);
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
