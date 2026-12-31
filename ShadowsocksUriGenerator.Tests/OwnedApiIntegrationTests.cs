using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using System.Buffers.Text;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public class OwnedApiIntegrationTests
{
    private static readonly string[] BobUsers = ["bob"];
    private const int MissingGroupId = 999_999;

    [Test]
    public async Task ManagementRequiresSeparateTokenAndEnforcesOwnership()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-owner-api-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(db =>
            {
                db.Users.AddRange(
                    new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" },
                    new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
                return Task.CompletedTask;
            });
            var (aliceToken, aliceHash) = MakeToken();
            var (bobToken, bobHash) = MakeToken();
            var tokens = new ManagementTokenStore(store.Options);
            await Assert.That(await tokens.CreateAsync("alice", "primary", aliceHash)).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That(await tokens.CreateAsync("bob", "primary", bobHash)).IsEqualTo(ManagementTokenStatus.Success);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add(typeof(OnlineConfigEndpoints).Assembly.Location);
            info.ArgumentList.Add("--urls");
            info.ArgumentList.Add($"http://127.0.0.1:{port}");
            info.ArgumentList.Add("--Management:TrustedProxies:0=127.0.0.1");
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start API server.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                int alphaId;
                while (true)
                {
                    if (process.HasExited)
                        throw new InvalidOperationException($"Server exited with code {process.ExitCode}: {await stderr}");
                    try
                    {
                        using var response = await client.GetAsync("/openapi/v1.json", timeout.Token);
                        response.EnsureSuccessStatusCode();
                        using var swagger = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
                        var operation = swagger.RootElement.GetProperty("paths").GetProperty("/manage/v1/groups").GetProperty("post");
                        await Assert.That(operation.GetProperty("summary").GetString()).IsNotNullOrEmpty();
                        await Assert.That(operation.GetProperty("description").GetString()).Contains("bearer token");
                        await Assert.That(operation.GetProperty("responses").TryGetProperty("401", out _)).IsTrue();
                        await Assert.That(operation.GetProperty("responses").TryGetProperty("503", out _)).IsTrue();
                        await Assert.That(operation.GetProperty("security")[0].TryGetProperty("ManagementBearer", out _)).IsTrue();
                        var scheme = swagger.RootElement.GetProperty("components").GetProperty("securitySchemes").GetProperty("ManagementBearer");
                        await Assert.That(scheme.GetProperty("scheme").GetString()).IsEqualTo("bearer");
                        await Assert.That(swagger.RootElement.GetProperty("paths").GetProperty("/sip008/{id}").GetProperty("get").TryGetProperty("security", out _)).IsFalse();
                        break;
                    }
                    catch (HttpRequestException) when (!timeout.IsCancellationRequested)
                    {
                        await Task.Delay(100, timeout.Token);
                    }
                }

                using (var insecure = await Send(client, HttpMethod.Get, "/manage/v1/groups", aliceToken, false, null, timeout.Token))
                    await Assert.That(insecure.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                using (var missing = await Send(client, HttpMethod.Get, "/manage/v1/groups", null, true, null, timeout.Token))
                    await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                using (var deliveryId = await Send(client, HttpMethod.Get, "/manage/v1/groups", "alice-id", true, null, timeout.Token))
                    await Assert.That(deliveryId.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                using (var created = await Send(client, HttpMethod.Post, "/manage/v1/groups", aliceToken, true, new { name = "alpha" }, timeout.Token))
                {
                    await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.Created);
                    using var json = JsonDocument.Parse(await created.Content.ReadAsStringAsync(timeout.Token));
                    alphaId = json.RootElement.GetProperty("id").GetInt32();
                }
                await Assert.That(alphaId).IsGreaterThan(0);
                string alphaPath = $"/manage/v1/groups/{alphaId}";
                using (var groups = await Send(client, HttpMethod.Get, "/manage/v1/groups", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(groups.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await groups.Content.ReadAsStringAsync(timeout.Token));
                    var alpha = json.RootElement.EnumerateArray().Single(group => group.GetProperty("name").GetString() == "alpha");
                    await Assert.That(alpha.GetProperty("id").GetInt32()).IsEqualTo(alphaId);
                    await Assert.That(alpha.GetProperty("isPublic").GetBoolean()).IsFalse();
                }
                await Assert.That(await tokens.RevokeAsync("alice", "primary")).IsEqualTo(ManagementTokenStatus.Success);
                using (var revoked = await Send(client, HttpMethod.Post, "/manage/v1/groups", aliceToken, true, new { name = "revoked" }, timeout.Token))
                    await Assert.That(revoked.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
                await Assert.That(await tokens.CreateAsync("alice", "primary", aliceHash)).IsEqualTo(ManagementTokenStatus.Success);
                using (var duplicate = await Send(client, HttpMethod.Post, "/manage/v1/groups", bobToken, true, new { name = "alpha" }, timeout.Token))
                    await Assert.That(duplicate.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
                using (var type = await Send(client, HttpMethod.Put, $"/manage/v1/groups/{alphaId}/type", aliceToken, true, new { type = "public" }, timeout.Token))
                    await Assert.That(type.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var members = await Send(client, HttpMethod.Get, $"/manage/v1/groups/{alphaId}/members", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(members.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await members.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("type").GetString()).IsEqualTo("public");
                    await Assert.That(json.RootElement.GetProperty("members").GetArrayLength()).IsEqualTo(2);
                }
                using (var addPublic = await Send(client, HttpMethod.Post, $"{alphaPath}/members", aliceToken, true, new { users = BobUsers }, timeout.Token))
                    await Assert.That(addPublic.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
                using (var removePublic = await Send(client, HttpMethod.Delete, $"{alphaPath}/members/bob", aliceToken, true, null, timeout.Token))
                    await Assert.That(removePublic.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
                using (var type = await Send(client, HttpMethod.Put, $"{alphaPath}/type", bobToken, true, new { type = "private" }, timeout.Token))
                    await Assert.That(type.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var type = await Send(client, HttpMethod.Put, $"/manage/v1/groups/{MissingGroupId}/type", aliceToken, true, new { type = "private" }, timeout.Token))
                    await Assert.That(type.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var type = await Send(client, HttpMethod.Put, $"{alphaPath}/type", aliceToken, true, new { type = "invalid" }, timeout.Token))
                    await Assert.That(type.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                using (var type = await Send(client, HttpMethod.Put, $"{alphaPath}/type", aliceToken, true, new { type = "private" }, timeout.Token))
                    await Assert.That(type.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var remove = await Send(client, HttpMethod.Delete, $"{alphaPath}/members/bob", aliceToken, true, null, timeout.Token))
                    await Assert.That(remove.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var members = await Send(client, HttpMethod.Get, $"{alphaPath}/members", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(members.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await members.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("type").GetString()).IsEqualTo("private");
                    await Assert.That(json.RootElement.GetProperty("members").GetArrayLength()).IsEqualTo(1);
                }
                using (var add = await Send(client, HttpMethod.Post, $"{alphaPath}/members", aliceToken, true, new { users = BobUsers }, timeout.Token))
                    await Assert.That(add.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var credential = await Send(client, HttpMethod.Put, $"{alphaPath}/members/bob/credential", aliceToken, true, new { method = "aes-256-gcm", password = "api-password" }, timeout.Token))
                    await Assert.That(credential.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var members = await Send(client, HttpMethod.Get, $"{alphaPath}/members", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(members.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    await Assert.That(members.Headers.CacheControl?.NoStore).IsTrue();
                    using var json = JsonDocument.Parse(await members.Content.ReadAsStringAsync(timeout.Token));
                    var bob = json.RootElement.GetProperty("members").EnumerateArray().Single(member => member.GetProperty("userName").GetString() == "bob");
                    await Assert.That(bob.GetProperty("hasCredential").GetBoolean()).IsTrue();
                    await Assert.That(bob.GetProperty("method").GetString()).IsEqualTo("aes-256-gcm");
                    await Assert.That(bob.GetProperty("password").GetString()).IsEqualTo("api-password");
                }
                using (var invalid = await Send(client, HttpMethod.Put, $"{alphaPath}/members/bob/credential", aliceToken, true, new { method = "not-a-method", password = "api-password" }, timeout.Token))
                    await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                using (var forbidden = await Send(client, HttpMethod.Put, $"{alphaPath}/members/bob/credential", bobToken, true, new { method = "aes-256-gcm", password = "api-password" }, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var missing = await Send(client, HttpMethod.Put, $"/manage/v1/groups/{MissingGroupId}/members/bob/credential", aliceToken, true, new { method = "aes-256-gcm", password = "api-password" }, timeout.Token))
                    await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var removedCredential = await Send(client, HttpMethod.Delete, $"{alphaPath}/members/bob/credential", aliceToken, true, null, timeout.Token))
                    await Assert.That(removedCredential.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var members = await Send(client, HttpMethod.Get, $"{alphaPath}/members", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(members.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await members.Content.ReadAsStringAsync(timeout.Token));
                    var bob = json.RootElement.GetProperty("members").EnumerateArray().Single(member => member.GetProperty("userName").GetString() == "bob");
                    await Assert.That(bob.GetProperty("hasCredential").GetBoolean()).IsFalse();
                    await Assert.That(bob.GetProperty("method").ValueKind).IsEqualTo(JsonValueKind.Null);
                    await Assert.That(bob.GetProperty("password").ValueKind).IsEqualTo(JsonValueKind.Null);
                    await Assert.That(bob.GetProperty("bytesUsed").GetInt64()).IsEqualTo(0);
                }
                using (var pull = await Send(client, HttpMethod.Post, "/manage/v1/pull", aliceToken, true, new { groups = new[] { alphaId } }, timeout.Token))
                {
                    await Assert.That(pull.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await pull.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("groups").GetArrayLength()).IsEqualTo(1);
                    await Assert.That(json.RootElement.GetProperty("groups")[0].GetInt32()).IsEqualTo(alphaId);
                    await Assert.That(json.RootElement.GetProperty("failedGroups").GetArrayLength()).IsEqualTo(0);
                }
                using (var deploy = await Send(client, HttpMethod.Post, "/manage/v1/deploy", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(deploy.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await deploy.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("groups")[0].GetInt32()).IsEqualTo(alphaId);
                    await Assert.That(json.RootElement.GetProperty("failedGroups").GetArrayLength()).IsEqualTo(0);
                }
                using (var deploy = await Send(client, HttpMethod.Post, "/manage/v1/deploy", bobToken, true, new { }, timeout.Token))
                {
                    await Assert.That(deploy.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await deploy.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("groups").GetArrayLength()).IsEqualTo(0);
                }
                using (var pull = await Send(client, HttpMethod.Post, "/manage/v1/pull", aliceToken, true, new { groups = new[] { MissingGroupId } }, timeout.Token))
                    await Assert.That(pull.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using (var pull = await Send(client, HttpMethod.Post, "/manage/v1/pull", aliceToken, true, new { groups = new[] { alphaId, alphaId } }, timeout.Token))
                {
                    await Assert.That(pull.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await pull.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("groups").GetArrayLength()).IsEqualTo(1);
                }
                var details = new OwnedNodeDetails("example.com", 8388, null, null, null, null, false, ["tag"], ["identity-psk"]);
                using (var invalid = await Send(client, HttpMethod.Post, $"{alphaPath}/nodes", aliceToken, true, new { name = "node", details = details with { Port = 0 } }, timeout.Token))
                    await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                Guid nodeId;
                using (var createdNode = await Send(client, HttpMethod.Post, $"{alphaPath}/nodes", aliceToken, true, new { name = "node", details }, timeout.Token))
                {
                    await Assert.That(createdNode.StatusCode).IsEqualTo(HttpStatusCode.Created);
                    using var json = JsonDocument.Parse(await createdNode.Content.ReadAsStringAsync(timeout.Token));
                    nodeId = json.RootElement.GetProperty("id").GetGuid();
                }
                await Assert.That(nodeId.Version).IsEqualTo(7);
                var originalNode = await store.ReadAsync(db => db.Nodes.AsNoTracking().SingleAsync(x => x.Uuid == nodeId));
                await Assert.That(originalNode.EndpointVersion).IsEqualTo(0L);
                using (var forbidden = await Send(client, HttpMethod.Post, $"{alphaPath}/nodes", bobToken, true, new { name = "other", details }, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var forbidden = await Send(client, HttpMethod.Put, $"/manage/v1/nodes/{nodeId}", bobToken, true, details, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var forbidden = await Send(client, HttpMethod.Patch, $"/manage/v1/nodes/{nodeId}", bobToken, true, new { name = "other" }, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var forbidden = await Send(client, HttpMethod.Delete, $"/manage/v1/nodes/{nodeId}", bobToken, true, null, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var forbidden = await Send(client, HttpMethod.Delete, alphaPath, bobToken, true, null, timeout.Token))
                    await Assert.That(forbidden.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var ssmv1 = await Send(client, HttpMethod.Put, $"{alphaPath}/ssmv1", aliceToken, true, new { baseUri = "https://ssm.example.com/", serverMethod = "2022-blake3-aes-128-gcm" }, timeout.Token))
                    await Assert.That(ssmv1.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var ssmv1 = await Send(client, HttpMethod.Get, $"{alphaPath}/ssmv1", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(ssmv1.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await ssmv1.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("baseUri").GetString()).IsEqualTo("https://ssm.example.com/");
                    await Assert.That(json.RootElement.GetProperty("serverMethod").GetString()).IsEqualTo("2022-blake3-aes-128-gcm");
                }
                await store.WriteAsync(async db =>
                {
                    db.SsmTrafficSamples.Add(new SsmTrafficSampleRecord
                    {
                        GroupId = alphaId,
                        CollectedAt = new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero),
                        DownlinkPackets = 10,
                        DownlinkBytes = 100,
                        UplinkPackets = 2,
                        UplinkBytes = 20,
                        TcpSessions = 3,
                        UdpSessions = 4,
                        Users =
                        [
                            new SsmUserTrafficSampleRecord
                            {
                                UserName = "bob",
                                UserId = 2,
                                DownlinkPackets = 10,
                                DownlinkBytes = 100,
                                UplinkPackets = 2,
                                UplinkBytes = 20,
                                TcpSessions = 3,
                                UdpSessions = 4,
                            },
                        ],
                    });
                    db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = alphaId, KeyId = 1, Bytes = 123 });
                });
                using (var traffic = await Send(client, HttpMethod.Get, $"{alphaPath}/traffic?from=2026-01-01&to=2026-01-31", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(traffic.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await traffic.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("groupId").GetInt32()).IsEqualTo(alphaId);
                    await Assert.That(json.RootElement.GetProperty("sampleCount").GetInt32()).IsEqualTo(1);
                    await Assert.That(json.RootElement.GetProperty("totals").GetProperty("downlinkBytes").GetUInt64()).IsEqualTo(100UL);
                    await Assert.That(json.RootElement.GetProperty("totals").GetProperty("uplinkBytes").GetUInt64()).IsEqualTo(20UL);
                    // The server's JsonOptions ignore read-only properties; totalBytes must still be serialized.
                    await Assert.That(json.RootElement.GetProperty("totals").GetProperty("totalBytes").GetUInt64()).IsEqualTo(120UL);
                    await Assert.That(json.RootElement.GetProperty("outlineBytes").GetUInt64()).IsEqualTo(123UL);
                    await Assert.That(json.RootElement.GetProperty("users")[0].GetProperty("userName").GetString()).IsEqualTo("bob");
                    await Assert.That(json.RootElement.GetProperty("users")[0].GetProperty("counters").GetProperty("totalBytes").GetUInt64()).IsEqualTo(120UL);
                }
                using (var traffic = await Send(client, HttpMethod.Get, $"{alphaPath}/traffic?from=2026-01-15T11:59:59&to=2026-01-15T12:00:00", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(traffic.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await traffic.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("sampleCount").GetInt32()).IsEqualTo(0);
                    await Assert.That(json.RootElement.GetProperty("totals").GetProperty("totalBytes").GetInt64()).IsEqualTo(0);
                }
                using (var traffic = await Send(client, HttpMethod.Get, $"{alphaPath}/traffic?from=2026-01-15T12:00:00&to=2026-01-15T12:00:01", aliceToken, true, null, timeout.Token))
                {
                    await Assert.That(traffic.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await traffic.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("sampleCount").GetInt32()).IsEqualTo(1);
                    await Assert.That(json.RootElement.GetProperty("totals").GetProperty("downlinkBytes").GetUInt64()).IsEqualTo(100UL);
                }
                using (var invalid = await Send(client, HttpMethod.Get, $"{alphaPath}/traffic?from=2026-01-15T12:00:00&to=2026-01-15T12:00:00", aliceToken, true, null, timeout.Token))
                    await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
                using (var traffic = await Send(client, HttpMethod.Get, $"{alphaPath}/traffic?from=2026-01-01&to=2026-01-31", bobToken, true, null, timeout.Token))
                    await Assert.That(traffic.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                using (var deleted = await Send(client, HttpMethod.Delete, $"{alphaPath}/traffic?from=2026-01-01&to=2026-01-31", bobToken, true, null, timeout.Token))
                    await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
                foreach (int removedSamples in new[] { 1, 0 })
                {
                    using var deleted = await Send(client, HttpMethod.Delete, $"{alphaPath}/traffic?from=2026-01-15T12:00:00&to=2026-01-15T12:00:01", aliceToken, true, null, timeout.Token);
                    await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.OK);
                    using var json = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetProperty("removedSamples").GetInt32()).IsEqualTo(removedSamples);
                }
                Guid managedNodeId;
                using (var managedNode = await Send(client, HttpMethod.Post, $"{alphaPath}/nodes", aliceToken, true, new { name = "managed-node", details = details with { TcpFastOpen = true } }, timeout.Token))
                {
                    await Assert.That(managedNode.StatusCode).IsEqualTo(HttpStatusCode.Created);
                    using var json = JsonDocument.Parse(await managedNode.Content.ReadAsStringAsync(timeout.Token));
                    managedNodeId = json.RootElement.GetProperty("id").GetGuid();
                }
                async Task CheckTfoAsync(bool enabled, long version)
                {
                    var managed = await store.ReadAsync(db => db.Nodes.SingleAsync(x => x.Uuid == managedNodeId));
                    await Assert.That((managed.TcpFastOpen, managed.EndpointVersion)).IsEqualTo((enabled, version));
                    using var listed = await Send(client, HttpMethod.Get, "/manage/v1/nodes", aliceToken, true, null, timeout.Token);
                    using var json = JsonDocument.Parse(await listed.Content.ReadAsStringAsync(timeout.Token));
                    var view = json.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == managedNodeId);
                    await Assert.That(view.GetProperty("details").GetProperty("tcpFastOpen").GetBoolean()).IsEqualTo(enabled);
                }

                async Task UpdateAsync(HttpMethod method, object body, HttpStatusCode expected = HttpStatusCode.NoContent)
                {
                    using var response = await Send(client, method, $"/manage/v1/nodes/{managedNodeId}", aliceToken, true, body, timeout.Token);
                    await Assert.That(response.StatusCode).IsEqualTo(expected);
                }

                await CheckTfoAsync(true, 0);
                await UpdateAsync(HttpMethod.Patch, new { name = "renamed" });
                await UpdateAsync(HttpMethod.Patch, new { tcpFastOpen = true });
                await UpdateAsync(HttpMethod.Patch, new { name = "node", tcpFastOpen = false }, HttpStatusCode.Conflict);
                await CheckTfoAsync(true, 0);
                await UpdateAsync(HttpMethod.Patch, new { tcpFastOpen = false });
                await CheckTfoAsync(false, 1);
                var enableTfo = new { name = "renamed", tcpFastOpen = true };
                await UpdateAsync(HttpMethod.Patch, enableTfo);
                await CheckTfoAsync(true, 2);
                await UpdateAsync(HttpMethod.Patch, enableTfo);
                await CheckTfoAsync(true, 2);
                await UpdateAsync(HttpMethod.Patch, new { name = "renamed" });
                await CheckTfoAsync(true, 2);
                await UpdateAsync(HttpMethod.Patch, new { name = "managed-node", tcpFastOpen = true });
                await CheckTfoAsync(true, 2);
                await UpdateAsync(HttpMethod.Put, new { details.Host, details.Port });
                await CheckTfoAsync(false, 3);
                await UpdateAsync(HttpMethod.Put, details with { Port = 8443, TcpFastOpen = true });
                await CheckTfoAsync(true, 4);
                using (var managedNode = await Send(client, HttpMethod.Delete, $"/manage/v1/nodes/{managedNodeId}", aliceToken, true, null, timeout.Token))
                    await Assert.That(managedNode.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var nodes = await Send(client, HttpMethod.Get, "/manage/v1/nodes", aliceToken, true, null, timeout.Token))
                {
                    using var json = JsonDocument.Parse(await nodes.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(1);
                    await Assert.That(json.RootElement[0].GetProperty("id").GetGuid()).IsEqualTo(nodeId);
                    await Assert.That(json.RootElement[0].TryGetProperty("endpointVersion", out _)).IsFalse();
                    await Assert.That(json.RootElement[0].GetProperty("details").TryGetProperty("endpointVersion", out _)).IsFalse();
                    await Assert.That(json.RootElement[0].GetProperty("details").GetProperty("host").GetString()).IsEqualTo("example.com");
                    await Assert.That(json.RootElement[0].GetProperty("details").GetProperty("plugin").ValueKind).IsEqualTo(JsonValueKind.Null);
                    await Assert.That(json.RootElement[0].GetProperty("details").GetProperty("deactivated").GetBoolean()).IsFalse();
                    await Assert.That(json.RootElement[0].GetProperty("details").GetProperty("tcpFastOpen").GetBoolean()).IsFalse();
                }
                using (var nodes = await Send(client, HttpMethod.Get, "/manage/v1/nodes", bobToken, true, null, timeout.Token))
                {
                    using var json = JsonDocument.Parse(await nodes.Content.ReadAsStringAsync(timeout.Token));
                    await Assert.That(json.RootElement.GetArrayLength()).IsEqualTo(0);
                }
                using (var updated = await Send(client, HttpMethod.Put, $"/manage/v1/nodes/{nodeId}", aliceToken, true, details with { Port = 443 }, timeout.Token))
                    await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var renamed = await Send(client, HttpMethod.Patch, $"/manage/v1/nodes/{nodeId}", aliceToken, true, new { name = "new-node" }, timeout.Token))
                    await Assert.That(renamed.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                using (var renamed = await Send(client, HttpMethod.Patch, alphaPath, aliceToken, true, new { name = "new-group" }, timeout.Token))
                    await Assert.That(renamed.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                var newNode = await store.FindNodeAsync("new-group", "new-node");
                await Assert.That(newNode!.Port).IsEqualTo(443);
                await Assert.That(newNode.Id).IsEqualTo(originalNode.Id);
                await Assert.That(newNode.Uuid).IsEqualTo(nodeId);
                await Assert.That(newNode.EndpointVersion).IsEqualTo(1L);
                await Assert.That(newNode.OwnerUserId).IsEqualTo(1);
                using (var deleted = await Send(client, HttpMethod.Delete, alphaPath, aliceToken, true, null, timeout.Token))
                    await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
                await Assert.That(await store.ReadAsync(db => db.Groups.AsNoTracking().CountAsync())).IsEqualTo(0);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            var logs = await stdout + await stderr;
            await Assert.That(logs.Contains(aliceToken, StringComparison.Ordinal)).IsFalse();
            await Assert.That(logs.Contains(bobToken, StringComparison.Ordinal)).IsFalse();
            await Assert.That(logs.Contains("identity-psk", StringComparison.Ordinal)).IsFalse();
            await Assert.That(logs.Contains("api-password", StringComparison.Ordinal)).IsFalse();
            await Assert.That(logs.Contains("alice-id", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(logs.Contains("user hash", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(logs).Contains("Owner mutation POST /manage/v1/groups by alice (user ID 1)");
            await Assert.That(logs).Contains("by bob (user ID 2)");
            await Assert.That(logs).Contains("Forbidden");
            await Assert.That(logs).Contains("HTTP POST /manage/v1/groups by alice (user ID 1)");
            await Assert.That(logs).Contains("HTTP GET /manage/v1/groups by alice (user ID 1)");
            await Assert.That(logs).Contains("HTTP PATCH /manage/v1/groups/1 by alice (user ID 1)");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteDirectoryWithRetry(directory);
        }
    }

    private static void DeleteDirectoryWithRetry(string directory)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                TestDirectory.Delete(directory, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static (string token, string hash) MakeToken()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        return (Base64Url.EncodeToString(secret), Convert.ToHexStringLower(SHA256.HashData(secret)));
    }

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? token, bool https, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (https)
            request.Headers.Add("X-Forwarded-Proto", "https");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request, cancellationToken);
    }
}
