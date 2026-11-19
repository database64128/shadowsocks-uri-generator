using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Server.Controllers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class MinimalApiIntegrationTests
{
    [Test]
    public async Task DeliveryEndpointsPreserveResponsesAndDocumentation()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var users = new Users();
        users.AddUser("alice");
        var user = users.UserDict["alice"];
        user.AddCredential("alpha", "aes-256-gcm", "test-password");
        using var nodes = new Nodes();
        nodes.AddGroup("alpha");
        nodes.AddNodeToGroup("alpha", "node", "example.com", 8388, null, null, null, null, null, [], []);
        await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), JsonSerializer.Serialize(users, DataJsonSerializerContext.Default.Users));
        await File.WriteAllTextAsync(Path.Combine(directory, "Nodes.json"), JsonSerializer.Serialize(nodes, DataJsonSerializerContext.Default.Nodes));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var startInfo = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false };
        startInfo.ArgumentList.Add(typeof(OOCv1Controller).Assembly.Location);
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add($"http://127.0.0.1:{port}");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start API server.");
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            HttpResponseMessage? startupResponse = null;
            while (startupResponse is null)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"API server exited with code {process.ExitCode}.");
                try
                {
                    startupResponse = await client.GetAsync("/swagger/v1/swagger.json", timeout.Token);
                }
                catch (HttpRequestException) when (!timeout.IsCancellationRequested)
                {
                    await Task.Delay(100, timeout.Token);
                }
            }

            using (startupResponse)
            {
                startupResponse.EnsureSuccessStatusCode();
                using var swagger = JsonDocument.Parse(await startupResponse.Content.ReadAsStringAsync(timeout.Token));
                foreach (var route in new[] { "/ooc/v1/{id}", "/sip008/{id}", "/shadowsocks-go/clients/{id}", "/sing-box/outbounds/{id}" })
                {
                    var operation = swagger.RootElement.GetProperty("paths").GetProperty(route).GetProperty("get");
                    await Assert.That(operation.GetProperty("summary").GetString()).IsNotNullOrEmpty();
                    await Assert.That(operation.GetProperty("description").GetString()).IsNotNullOrEmpty();
                    await Assert.That(operation.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()).IsNotNullOrEmpty();
                }
            }

            using var redoc = await client.GetAsync("/api-docs/", timeout.Token);
            await Assert.That(redoc.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var redocHtml = await redoc.Content.ReadAsStringAsync(timeout.Token);
            await Assert.That(redocHtml).Contains("redoc");
            var redocScript = await client.GetStringAsync("/api-docs/index.js", timeout.Token);
            await Assert.That(redocScript).Contains("../swagger/v1/swagger.json");
            using var swaggerUi = await client.GetAsync("/swagger/", timeout.Token);
            await Assert.That(swaggerUi.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using var ooc = JsonDocument.Parse(await client.GetStringAsync($"/ooc/v1/{user.Uuid}", timeout.Token));
            await Assert.That(ooc.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
            await Assert.That(ooc.RootElement.GetProperty("shadowsocks")[0].GetProperty("password").GetString()).IsEqualTo("test-password");
            using var sip = JsonDocument.Parse(await client.GetStringAsync($"/sip008/{user.Uuid}", timeout.Token));
            await Assert.That(sip.RootElement.GetProperty("servers")[0].GetProperty("server_port").GetInt32()).IsEqualTo(8388);
            using var go = JsonDocument.Parse(await client.GetStringAsync($"/shadowsocks-go/clients/{user.Uuid}", timeout.Token));
            await Assert.That(go.RootElement.GetProperty("clients").GetArrayLength()).IsEqualTo(2);
            await Assert.That(go.RootElement.GetProperty("clients")[0].GetProperty("mtu").GetInt32()).IsEqualTo(1492);
            using var singBox = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{user.Uuid}?noSelector=true&uot=true", timeout.Token));
            await Assert.That(singBox.RootElement.GetProperty("outbounds").GetArrayLength()).IsEqualTo(1);
            await Assert.That(singBox.RootElement.GetProperty("outbounds")[0].GetProperty("udp_over_tcp").GetBoolean()).IsTrue();
            using var missing = await client.GetAsync("/sip008/missing", timeout.Token);
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(await missing.Content.ReadAsStringAsync(timeout.Token)).IsEqualTo("User ID missing doesn't exist.");
            using var badGroup = await client.GetAsync($"/ooc/v1/{user.Uuid}?group=missing", timeout.Token);
            await Assert.That(badGroup.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            process.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }
}
