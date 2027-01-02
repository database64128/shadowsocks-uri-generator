using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class MinimalApiIntegrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeliveryEndpointsPreserveResponsesAndDocumentation(bool trustedProxy)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = await TestDatabase.OpenAsync(directory);
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" });
            db.Groups.AddRange(new GroupRecord { Id = 1, Name = "alpha" }, new GroupRecord { Id = 2, Name = "beta" });
            db.Memberships.AddRange(
                new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "test-password" },
                new MembershipRecord { UserId = 1, GroupId = 2, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "test-password" });
            db.Nodes.AddRange(
                new NodeRecord { GroupId = 1, Name = "node", Uuid = Guid.CreateVersion7(), Host = "example.com", Port = 8388, PluginVersion = "1.0" },
                new NodeRecord { GroupId = 2, Name = "aaa", Uuid = Guid.CreateVersion7(), Host = "example.org", Port = 8389 });
            return Task.CompletedTask;
        });

        var alice = await store.FindUserAsync("alice");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var startInfo = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        startInfo.ArgumentList.Add(typeof(OnlineConfigEndpoints).Assembly.Location);
        startInfo.ArgumentList.Add("--urls");
        startInfo.ArgumentList.Add($"http://127.0.0.1:{port}");
        startInfo.ArgumentList.Add(trustedProxy ? "--Management:TrustedProxies:0=127.0.0.1" : "--Management:TrustedProxies:0=192.0.2.10");
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start API server.");
        var queryLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdout = CaptureOutputAsync(process.StandardOutput, queryLogged);
        var stderr = process.StandardError.ReadToEndAsync();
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
                    startupResponse = await client.GetAsync("/openapi/v1.json", timeout.Token);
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
                await Assert.That(swagger.RootElement.GetProperty("servers")[0].GetProperty("url").GetString())
                    .IsEqualTo($"http://127.0.0.1:{port}");

                foreach (var route in new[] { "/ooc/v1/{id}", "/sip008/{id}", "/shadowsocks-go/clients/{id}", "/sing-box/outbounds/{id}" })
                {
                    var operation = swagger.RootElement.GetProperty("paths").GetProperty(route).GetProperty("get");
                    await Assert.That(operation.GetProperty("summary").GetString()).IsNotNullOrEmpty();
                    await Assert.That(operation.GetProperty("description").GetString()).IsNotNullOrEmpty();
                    await Assert.That(operation.GetProperty("responses").GetProperty("200").GetProperty("content").GetProperty("application/json").GetProperty("schema").GetProperty("$ref").GetString()).IsNotNullOrEmpty();
                    var parameters = operation.GetProperty("parameters").EnumerateArray().ToArray();
                    await Assert.That(parameters.Any(p => p.GetProperty("name").GetString() is "disableTFO" or "tcpFastOpen")).IsFalse();
                    await Assert.That(parameters.Any(p => p.GetProperty("name").GetString() == "forceTFO"))
                        .IsEqualTo(route is "/shadowsocks-go/clients/{id}" or "/sing-box/outbounds/{id}");
                    foreach (var option in parameters.Where(p => p.GetProperty("name").GetString() is "supportsTFO" or "forceTFO"))
                        await Assert.That(option.GetProperty("description").GetString()).Contains("TCP Fast Open");
                    var pathParameter = parameters.Single(p => p.GetProperty("name").GetString() == "id");
                    await Assert.That(pathParameter.GetProperty("description").GetString()).Contains("delivery secret");
                    foreach (var parameter in parameters.Where(p => p.GetProperty("in").GetString() == "query"))
                        await Assert.That(parameter.TryGetProperty("required", out var required) && required.GetBoolean()).IsFalse();
                    foreach (var name in new[] { "tag", "group", "groupOwner", "nodeOwner", "supportsTFO", "sortByName" })
                        await Assert.That(parameters.Count(p => p.GetProperty("name").GetString() == name)).IsEqualTo(1);
                }
                foreach (var (route, parameters) in new[]
                {
                    ("/shadowsocks-go/clients/{id}", new[] { "paddingPolicy", "noDirect", "disableTCP", "forceTFO", "disableUDP", "dialerFwmark", "dialerTrafficClass", "mtu" }),
                    ("/sing-box/outbounds/{id}", ["selectorTag", "selectorDefault", "network", "multiplexProtocol", "detour", "bindInterface", "inet4BindAddress", "inet6BindAddress", "connectTimeout", "domainStrategy", "fallbackDelay", "noSelector", "uot", "multiplex", "multiplexMaxConnections", "multiplexMinStreams", "multiplexMaxStreams", "routingMark", "reuseAddr", "forceTFO", "udpFragment"])
                })
                {
                    var documented = swagger.RootElement.GetProperty("paths").GetProperty(route).GetProperty("get").GetProperty("parameters");
                    foreach (var name in parameters)
                    {
                        var parameter = documented.EnumerateArray().Single(p => p.GetProperty("name").GetString() == name);
                        await Assert.That(parameter.TryGetProperty("required", out var required) && required.GetBoolean()).IsFalse();
                    }
                }
                foreach (var method in new[] { "get", "delete" })
                {
                    var operation = swagger.RootElement.GetProperty("paths")
                        .GetProperty("/manage/v1/groups/{groupId}/traffic")
                        .GetProperty(method);
                    var parameters = operation.GetProperty("parameters").EnumerateArray().ToArray();
                    foreach (string name in new[] { "from", "to" })
                    {
                        var parameter = parameters.Single(p => p.GetProperty("name").GetString() == name);
                        await Assert.That(parameter.GetProperty("in").GetString()).IsEqualTo("query");
                        string description = parameter.GetProperty("description").GetString()!;
                        await Assert.That(description).IsNotNullOrEmpty();
                        if (method == "delete")
                            await Assert.That(description).StartsWith("Required ");
                        else
                            await Assert.That(description).StartsWith("Optional ");
                        await Assert.That(parameter.TryGetProperty("required", out var required) && required.GetBoolean()).IsFalse();
                    }
                    var groupIdParameter = parameters.Single(p => p.GetProperty("name").GetString() == "groupId");
                    await Assert.That(groupIdParameter.GetProperty("description").GetString()).Contains("group ID");
                }
                foreach (var syncRoute in new[] { "/manage/v1/pull", "/manage/v1/deploy" })
                {
                    var syncOp = swagger.RootElement.GetProperty("paths").GetProperty(syncRoute).GetProperty("post");
                    await Assert.That(syncOp.GetProperty("description").GetString()).Contains("\"groups\"");
                }
                foreach (var path in swagger.RootElement.GetProperty("paths").EnumerateObject())
                {
                    bool isManagement = path.Name.StartsWith("/manage/v1", StringComparison.Ordinal);
                    foreach (var operation in path.Value.EnumerateObject()
                                 .Where(operation => operation.Name is "get" or "post" or "put" or "patch" or "delete"))
                    {
                        if (isManagement)
                        {
                            await Assert.That(operation.Value.GetProperty("summary").GetString()).IsNotNullOrEmpty();
                            await Assert.That(operation.Value.GetProperty("description").GetString()).IsNotNullOrEmpty();
                        }
                        if (!operation.Value.TryGetProperty("parameters", out var documentedParameters))
                            continue;
                        foreach (var parameter in documentedParameters.EnumerateArray())
                        {
                            string name = parameter.GetProperty("name").GetString()!;
                            await Assert.That(name).IsNotNullOrEmpty();
                            if (isManagement)
                                await Assert.That(parameter.GetProperty("description").GetString()).IsNotNullOrEmpty();
                            // Swagger UI's parameter validator only accepts a single string schema type;
                            // union types such as ["integer", "string"] break required parameters like groupId, probeId, and runId.
                            var schema = parameter.GetProperty("schema");
                            await Assert.That(schema.GetProperty("type").ValueKind).IsEqualTo(JsonValueKind.String);
                            if (name is "groupId" or "probeId" or "runId" or "beforeRunId" or "limit")
                            {
                                await Assert.That(schema.GetProperty("type").GetString()).IsEqualTo("integer");
                                await Assert.That(schema.TryGetProperty("pattern", out _)).IsFalse();
                            }
                        }
                    }
                }
                var schemas = swagger.RootElement.GetProperty("components").GetProperty("schemas");
                await AssertNoNumericStringSchemasAsync(schemas);
                var sipProperties = schemas.GetProperty("SIP008Config").GetProperty("properties");
                await Assert.That(sipProperties.TryGetProperty("bytes_used", out _)).IsTrue();
                await Assert.That(sipProperties.TryGetProperty("bytesUsed", out _)).IsFalse();
                var nodeDetailsProperties = schemas.GetProperty("NodeDetailsRequest").GetProperty("properties");
                await Assert.That(nodeDetailsProperties.TryGetProperty("host", out _)).IsTrue();
                await Assert.That(nodeDetailsProperties.TryGetProperty("uuid", out _)).IsFalse();
                await Assert.That(nodeDetailsProperties.TryGetProperty("ownerId", out _)).IsFalse();
                foreach (string schema in new[] { "NodeDetailsRequest", "PatchNodeRequest", "OwnedNodeDetails", "ProbeTargetResponse", "OOCv1ShadowsocksServer" })
                    await Assert.That(schemas.GetProperty(schema).GetProperty("properties").TryGetProperty("tcpFastOpen", out _)).IsTrue();
                var serverProperties = schemas.GetProperty("SIP008Server").GetProperty("properties");
                await Assert.That(serverProperties.TryGetProperty("server_port", out _)).IsTrue();
                await Assert.That(serverProperties.TryGetProperty("plugin_version", out _)).IsTrue();
                await Assert.That(serverProperties.TryGetProperty("tcp_fast_open", out _)).IsTrue();
                var singProperties = schemas.GetProperty("SingBoxOutboundConfig").GetProperty("properties");
                await Assert.That(singProperties.TryGetProperty("udp_over_tcp", out _)).IsTrue();
                var singMultiplexProperties = schemas.GetProperty("SingBoxMultiplexConfig").GetProperty("properties");
                await Assert.That(singMultiplexProperties.TryGetProperty("max_connections", out _)).IsTrue();
                await Assert.That(singMultiplexProperties.TryGetProperty("min_streams", out _)).IsTrue();
                await Assert.That(singMultiplexProperties.TryGetProperty("max_streams", out _)).IsTrue();
                var oocProperties = schemas.GetProperty("OOCv1ShadowsocksConfig").GetProperty("properties");
                await Assert.That(oocProperties.TryGetProperty("bytesUsed", out _)).IsTrue();
            }

            await CheckDocumentationAsync(client, timeout.Token);
            foreach (var prefix in new[] { "/nested/demo", "/nested/demo/" })
            {
                // Send the paths and headers Kestrel receives after the proxy strips the prefix.
                using var proxy = new HttpClient { BaseAddress = client.BaseAddress };
                proxy.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
                proxy.DefaultRequestHeaders.Add("X-Forwarded-For", "198.51.100.21");
                proxy.DefaultRequestHeaders.Add("X-Forwarded-Prefix", prefix);
                proxy.DefaultRequestHeaders.Add("X-Forwarded-Host", "spoof.example");
                using var document = JsonDocument.Parse(await proxy.GetStringAsync("/openapi/v1.json", timeout.Token));
                var expected = trustedProxy ? $"https://127.0.0.1:{port}/nested/demo" : $"http://127.0.0.1:{port}";
                await Assert.That(document.RootElement.GetProperty("servers")[0].GetProperty("url").GetString()).IsEqualTo(expected);
                await CheckDocumentationAsync(proxy, timeout.Token);
                using var delivery = JsonDocument.Parse(await proxy.GetStringAsync($"/ooc/v1/{alice!.DeliverySecret}", timeout.Token));
                await Assert.That(delivery.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
            }

            using var ooc = JsonDocument.Parse(await client.GetStringAsync($"/ooc/v1/{alice!.DeliverySecret}", timeout.Token));
            await Assert.That(ooc.RootElement.GetProperty("username").GetString()).IsEqualTo("alice");
            await Assert.That(ooc.RootElement.GetProperty("shadowsocks")[0].GetProperty("password").GetString()).IsEqualTo("test-password");
            await Assert.That(ooc.RootElement.GetProperty("shadowsocks")[0].GetProperty("pluginVersion").GetString()).IsEqualTo("1.0");
            using var sip = JsonDocument.Parse(await client.GetStringAsync($"/sip008/{alice!.DeliverySecret}", timeout.Token));
            await Assert.That(sip.RootElement.GetProperty("servers")[0].GetProperty("server_port").GetInt32()).IsEqualTo(8388);
            await Assert.That(sip.RootElement.GetProperty("servers")[0].GetProperty("plugin_version").GetString()).IsEqualTo("1.0");
            await Assert.That(sip.RootElement.GetProperty("servers")[0].TryGetProperty("pluginVersion", out _)).IsFalse();
            using var go = JsonDocument.Parse(await client.GetStringAsync($"/shadowsocks-go/clients/{alice!.DeliverySecret}", timeout.Token));
            await Assert.That(go.RootElement.GetProperty("clients").GetArrayLength()).IsEqualTo(3);
            await Assert.That(go.RootElement.GetProperty("clients")[0].GetProperty("mtu").GetInt32()).IsEqualTo(1492);
            using var singBox = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{alice!.DeliverySecret}?noSelector=true&uot=true", timeout.Token));
            await Assert.That(singBox.RootElement.GetProperty("outbounds").GetArrayLength()).IsEqualTo(2);
            await Assert.That(singBox.RootElement.GetProperty("outbounds")[0].GetProperty("udp_over_tcp").GetBoolean()).IsTrue();

            using var configuredGo = JsonDocument.Parse(await client.GetStringAsync($"/shadowsocks-go/clients/{alice!.DeliverySecret}?noDirect=true&disableTCP=true&forceTFO=false&disableUDP=true&dialerFwmark=7&dialerTrafficClass=8&mtu=1400", timeout.Token));
            var goClients = configuredGo.RootElement.GetProperty("clients");
            await Assert.That(goClients.GetArrayLength()).IsEqualTo(2);
            await Assert.That(goClients[0].TryGetProperty("enableTCP", out _)).IsFalse();
            await Assert.That(goClients[0].TryGetProperty("dialerTFO", out _)).IsFalse();
            await Assert.That(goClients[0].TryGetProperty("enableUDP", out _)).IsFalse();
            await Assert.That(goClients[0].GetProperty("dialerFwmark").GetInt32()).IsEqualTo(7);
            await Assert.That(goClients[0].GetProperty("dialerTrafficClass").GetInt32()).IsEqualTo(8);
            await Assert.That(goClients[0].GetProperty("mtu").GetInt32()).IsEqualTo(1400);
            using var explicitDefaultsGo = JsonDocument.Parse(await client.GetStringAsync($"/shadowsocks-go/clients/{alice!.DeliverySecret}?noDirect=false&disableTCP=false&disableUDP=false&dialerFwmark=0&dialerTrafficClass=0&mtu=1492", timeout.Token));
            await Assert.That(explicitDefaultsGo.RootElement.ToString()).IsEqualTo(go.RootElement.ToString());
            using var emptyGo = await client.GetAsync($"/shadowsocks-go/clients/{alice!.DeliverySecret}?noDirect=", timeout.Token);
            await Assert.That(emptyGo.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            using var credentialResponse = await client.GetAsync($"/sip008/{alice.DeliverySecret}", timeout.Token);
            await Assert.That(credentialResponse.Headers.CacheControl?.NoStore).IsTrue();

            using var defaultSing = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{alice!.DeliverySecret}", timeout.Token));
            using var explicitDefaultsSing = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{alice!.DeliverySecret}?noSelector=false&uot=false&multiplex=false&multiplexMaxConnections=0&multiplexMinStreams=0&multiplexMaxStreams=0&routingMark=0&reuseAddr=false&udpFragment=false", timeout.Token));
            await Assert.That(explicitDefaultsSing.RootElement.ToString()).IsEqualTo(defaultSing.RootElement.ToString());
            using var emptySing = await client.GetAsync($"/sing-box/outbounds/{alice!.DeliverySecret}?noSelector=", timeout.Token);
            await Assert.That(emptySing.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            using var configuredSing = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{alice!.DeliverySecret}?noSelector=true&uot=true&multiplex=true&multiplexMaxConnections=2&multiplexMinStreams=3&multiplexMaxStreams=4&routingMark=5&reuseAddr=true&forceTFO=true&udpFragment=true", timeout.Token));
            var outbound = configuredSing.RootElement.GetProperty("outbounds")[0];
            await Assert.That(configuredSing.RootElement.GetProperty("outbounds").GetArrayLength()).IsEqualTo(2);
            await Assert.That(outbound.GetProperty("udp_over_tcp").GetBoolean()).IsTrue();
            await Assert.That(outbound.GetProperty("multiplex").GetProperty("max_connections").GetInt32()).IsEqualTo(2);
            await Assert.That(outbound.GetProperty("multiplex").GetProperty("min_streams").GetInt32()).IsEqualTo(3);
            await Assert.That(outbound.GetProperty("multiplex").GetProperty("max_streams").GetInt32()).IsEqualTo(4);
            await Assert.That(outbound.GetProperty("routing_mark").GetInt32()).IsEqualTo(5);
            await Assert.That(outbound.GetProperty("reuse_addr").GetBoolean()).IsTrue();
            await Assert.That(outbound.GetProperty("tcp_fast_open").GetBoolean()).IsTrue();
            await Assert.That(outbound.GetProperty("udp_fragment").GetBoolean()).IsTrue();

            // Unlike the other endpoints, online configs omit default values, which may not even apply to an entry.
            var selector = defaultSing.RootElement.GetProperty("outbounds").EnumerateArray().Last();
            await Assert.That(selector.EnumerateObject().Select(x => x.Name).SequenceEqual(["type", "tag", "outbounds", "default"])).IsTrue();
            using var multiplexSing = JsonDocument.Parse(await client.GetStringAsync($"/sing-box/outbounds/{alice!.DeliverySecret}?multiplex=true", timeout.Token));
            await Assert.That(multiplexSing.RootElement.GetProperty("outbounds")[0].GetProperty("multiplex").GetRawText()).IsEqualTo("{\"enabled\":true}");
            foreach (var document in new[] { ooc, sip, go, configuredGo, defaultSing, multiplexSing })
                await Assert.That(ContainsDefaultValue(document.RootElement)).IsFalse();
            foreach (var (route, parameters) in new[]
            {
                ("shadowsocks-go/clients", new[] { "noDirect", "disableTCP", "forceTFO", "disableUDP", "dialerFwmark", "dialerTrafficClass", "mtu" }),
                ("sing-box/outbounds", ["noSelector", "uot", "multiplex", "multiplexMaxConnections", "multiplexMinStreams", "multiplexMaxStreams", "routingMark", "reuseAddr", "forceTFO", "udpFragment"])
            })
            {
                foreach (var parameter in parameters)
                {
                    using var invalid = await client.GetAsync($"/{route}/{alice!.DeliverySecret}?{parameter}=invalid", timeout.Token);
                    await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                }
            }
            foreach (var (route, array, name) in new[]
            {
                ("ooc/v1", "shadowsocks", "name"), ("sip008", "servers", "remarks"),
                ("shadowsocks-go/clients", "clients", "name"), ("sing-box/outbounds", "outbounds", "tag")
            })
            {
                using var sorted = JsonDocument.Parse(await client.GetStringAsync($"/{route}/{alice!.DeliverySecret}?sortByName=true", timeout.Token));
                await Assert.That(sorted.RootElement.GetProperty(array)[0].GetProperty(name).GetString()).IsEqualTo("aaa");
                using var unsorted = JsonDocument.Parse(await client.GetStringAsync($"/{route}/{alice!.DeliverySecret}?sortByName=false", timeout.Token));
                await Assert.That(unsorted.RootElement.GetProperty(array)[0].GetProperty(name).GetString()).IsEqualTo("node");
                using var invalid = await client.GetAsync($"/{route}/{alice!.DeliverySecret}?sortByName=invalid", timeout.Token);
                await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            }
            using var filtered = JsonDocument.Parse(await client.GetStringAsync($"/ooc/v1/{alice!.DeliverySecret}?group=alpha", timeout.Token));
            await Assert.That(filtered.RootElement.GetProperty("shadowsocks").GetArrayLength()).IsEqualTo(1);
            using var repeatedFilters = JsonDocument.Parse(await client.GetStringAsync($"/ooc/v1/{alice!.DeliverySecret}?group=alpha&group=beta", timeout.Token));
            await Assert.That(repeatedFilters.RootElement.GetProperty("shadowsocks").GetArrayLength()).IsEqualTo(2);
            using var missing = await client.GetAsync("/sip008/missing", timeout.Token);
            await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(await missing.Content.ReadAsStringAsync(timeout.Token)).IsEqualTo("The delivery credential was not found.");
            using var badGroup = await client.GetAsync($"/ooc/v1/{alice!.DeliverySecret}?group=secret-query-value&secret-query-key=another-secret-query-value", timeout.Token);
            await Assert.That(badGroup.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await queryLogged.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            process.Dispose();
            TestDirectory.Delete(directory, recursive: true);
        }

        var logs = await stdout + await stderr;
        await Assert.That(logs.Contains($"alice (user ID {alice!.Id}) retrieved OOCv1 online config", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains($"alice (user ID {alice.Id}) retrieved SIP008 online config", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains("HTTP GET /sip008/<redacted> by alice (user ID 1)", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains("Online config delivery (SIP008) from 127.0.0.1 failed: unknown delivery credential.", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains("HTTP GET /sip008/<redacted> from 127.0.0.1 returned 404", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains("InvalidGroup; query: group[1], unknown[1]", StringComparison.Ordinal)).IsTrue();
        await Assert.That(logs.Contains(alice.DeliverySecret, StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("/sip008/missing", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("test-password", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("secret-query-value", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("another-secret-query-value", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("secret-query-key", StringComparison.Ordinal)).IsFalse();
        await Assert.That(logs.Contains("No action descriptors found", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task OnlineConfigsFilterOnNodeSupportBeforeApplyingTcpFastOpenOverrides()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var store = await TestDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "delivery-secret" });
                db.Groups.Add(new GroupRecord { Id = 1, Name = "alpha" });
                db.Memberships.Add(new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "test-password" });
                db.Nodes.AddRange(
                    new NodeRecord { GroupId = 1, Name = "off", Uuid = Guid.CreateVersion7(), Host = "off.example", Port = 8388, Values = { new NodeValueRecord { Value = "west" } } },
                    new NodeRecord { GroupId = 1, Name = "on", Uuid = Guid.CreateVersion7(), Host = "on.example", Port = 8388, TcpFastOpen = true });
                return Task.CompletedTask;
            });
            await using var server = await ServerProcess.StartAsync(directory);
            foreach (var (route, array, name, field) in new[]
            {
                ("ooc/v1", "shadowsocks", "name", "tcpFastOpen"),
                ("sip008", "servers", "remarks", "tcp_fast_open"),
                ("shadowsocks-go/clients", "clients", "name", "dialerTFO"),
                ("sing-box/outbounds", "outbounds", "tag", "tcp_fast_open"),
            })
            {
                string path = $"/{route}/delivery-secret";
                bool go = array == "clients";
                bool sing = array == "outbounds";

                async Task CheckAsync(string query, string[] expected, bool? force = null)
                {
                    using var json = JsonDocument.Parse(await server.Client.GetStringAsync(path + query));
                    var entries = json.RootElement.GetProperty(array).EnumerateArray().ToArray();
                    bool selector = sing && expected.Length > 0;
                    await Assert.That(entries.Length).IsEqualTo(expected.Length + (go || selector ? 1 : 0));
                    for (int i = 0; i < expected.Length; i++)
                    {
                        await Assert.That(entries[i].GetProperty(name).GetString()).IsEqualTo(expected[i]);
                        await Assert.That(entries[i].TryGetProperty(field, out var value)).IsEqualTo(force ?? expected[i] == "on");
                        if (value.ValueKind != JsonValueKind.Undefined)
                            await Assert.That(value.GetBoolean()).IsTrue();
                    }
                    if (go)
                    {
                        await Assert.That(entries[^1].GetProperty("name").GetString()).IsEqualTo("direct");
                        await Assert.That(entries[^1].TryGetProperty(field, out var value)).IsEqualTo(force ?? true);
                        if (force != false)
                            await Assert.That(value.GetBoolean()).IsTrue();
                    }
                    if (selector)
                    {
                        var tags = entries[^1].GetProperty("outbounds").EnumerateArray().Select(x => x.GetString());
                        await Assert.That(tags.SequenceEqual(expected)).IsTrue();
                        await Assert.That(entries[^1].GetProperty("default").GetString()).IsEqualTo(expected[0]);
                        await Assert.That(entries[^1].TryGetProperty(field, out _)).IsFalse();
                    }
                }

                await CheckAsync("", ["off", "on"]);
                await CheckAsync("?supportsTFO=true", ["on"]);
                await CheckAsync("?supportsTFO=false", ["off"]);
                await CheckAsync("?supportsTFO=true&tag=west", []);
                await CheckAsync("?supportsTFO=false&tag=WEST", ["off"]);
                if (go || sing)
                {
                    await CheckAsync("?forceTFO=true", ["off", "on"], true);
                    await CheckAsync("?forceTFO=false", ["off", "on"], false);
                    await CheckAsync("?supportsTFO=true&forceTFO=false", ["on"], false);
                    await CheckAsync("?supportsTFO=false&forceTFO=true", ["off"], true);
                    await CheckAsync(go ? "?disableTFO=true" : "?tcpFastOpen=true", ["off", "on"]);
                    if (sing)
                        await CheckAsync("?supportsTFO=true&selectorDefault=off", ["on"]);
                }
                else
                {
                    await CheckAsync("?forceTFO=true", ["off", "on"]);
                    await CheckAsync("?forceTFO=false", ["off", "on"]);
                }

                string[] parameters = go || sing ? ["supportsTFO", "forceTFO"] : ["supportsTFO"];
                foreach (var parameter in parameters)
                {
                    foreach (var invalid in new[] { "", "invalid", $"true&{parameter}=false", $"true&{parameter}=true" })
                    {
                        using var response = await server.Client.GetAsync($"{path}?{parameter}={invalid}");
                        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                    }
                }
            }

            await new NodeDatabase(store.Options).AddAsync("alpha", "second", "second.example", 8388,
                null, null, null, null, null, [], [], tcpFastOpen: true);
            using var config = JsonDocument.Parse(await server.Client.GetStringAsync(
                "/sing-box/outbounds/delivery-secret?supportsTFO=true&selectorDefault=second"));
            var selector = config.RootElement.GetProperty("outbounds").EnumerateArray().Last();
            var options = selector.GetProperty("outbounds").EnumerateArray().Select(x => x.GetString());
            await Assert.That(options.SequenceEqual(["on", "second"])).IsTrue();
            await Assert.That(selector.GetProperty("default").GetString()).IsEqualTo("second");

            string logs = await server.StopAsync();
            await Assert.That(logs).Contains("query: supportsTFO, forceTFO");
            await Assert.That(logs).Contains("query: unknown[1]");
            foreach (string sensitive in new[] { "disableTFO", "tcpFastOpen", "delivery-secret", "test-password" })
                await Assert.That(logs).DoesNotContain(sensitive);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task AssertNoNumericStringSchemasAsync(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("type", out var type))
                {
                    if (type.ValueKind == JsonValueKind.Array)
                    {
                        var types = type.EnumerateArray().Select(x => x.GetString()).ToArray();
                        if (types.Contains("integer", StringComparer.Ordinal) || types.Contains("number", StringComparer.Ordinal))
                        {
                            await Assert.That(types.Contains("string", StringComparer.Ordinal)).IsFalse();
                            await Assert.That(element.TryGetProperty("pattern", out _)).IsFalse();
                        }
                    }
                    else if (type.ValueKind == JsonValueKind.String && type.GetString() is "integer" or "number")
                    {
                        await Assert.That(element.TryGetProperty("pattern", out _)).IsFalse();
                    }
                }
                foreach (var property in element.EnumerateObject())
                    await AssertNoNumericStringSchemasAsync(property.Value);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    await AssertNoNumericStringSchemasAsync(item);
                break;
        }
    }

    private static bool ContainsDefaultValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(x => ContainsDefaultValue(x.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsDefaultValue),
        JsonValueKind.Number => element.GetDouble() == 0,
        _ => element.ValueKind is JsonValueKind.Null or JsonValueKind.False,
    };

    private static async Task CheckDocumentationAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var redoc = await client.GetAsync("/api-docs/", cancellationToken);
        await Assert.That(redoc.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var redocHtml = await redoc.Content.ReadAsStringAsync(cancellationToken);
        await Assert.That(redocHtml).Contains("redoc");
        var redocScript = await client.GetStringAsync("/api-docs/index.js", cancellationToken);
        await Assert.That(redocScript).Contains("../openapi/v1.json");
        using var swaggerUi = await client.GetAsync("/swagger/", cancellationToken);
        await Assert.That(swaggerUi.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var swaggerScript = await client.GetStringAsync("/swagger/index.js", cancellationToken);
        await Assert.That(swaggerScript).Contains("../openapi/v1.json");
    }

    private static async Task<string> CaptureOutputAsync(StreamReader reader, TaskCompletionSource queryLogged)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            output.AppendLine(line);
            if (line.Contains("InvalidGroup", StringComparison.Ordinal))
                queryLogged.TrySetResult();
        }
        return output.ToString();
    }
}
