using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeApiIntegrationTests
{
    private const string Password = "secret-password";
    private const string Psk = "secret-psk";
    private const string Host = "secret-host.example";

    private static async Task RunAsync(string[] arguments, Func<Context, Task> test)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory.FullName);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice", "bob"]);
            var groups = new GroupDatabase(store.Options);
            await groups.AddAsync(["private"], null, isPublic: false, null, null);
            await groups.AddAsync(["public"], null, isPublic: true, null, null);
            foreach (string group in new[] { "private", "public" })
                await groups.SetCredentialAsync(group, "aes-256-gcm", Password, ["alice"], allUsers: false, generate: false, overwrite: true);
            var nodes = new NodeDatabase(store.Options);
            await nodes.AddAsync("private", "hidden", Host, 8388, null, null, null, null, null, [], []);
            await nodes.AddAsync("public", "open", Host, 8388, null, null, null, null, null, [], [Psk], tcpFastOpen: true);
            await nodes.AddAsync("public", "plugin", Host, 8388, "v2ray-plugin", null, null, null, null, [], []);
            var tokens = new Dictionary<string, string>();
            foreach (string user in new[] { "alice", "bob" })
            {
                var (token, hash) = ManagementToken.Generate();
                await new ManagementTokenStore(store.Options).CreateAsync(user, "primary", hash);
                tokens[user] = token;
            }
            await using var server = await ServerProcess.StartAsync(directory.FullName, ["--Management:TrustedProxies:0=127.0.0.1", .. arguments]);
            await test(new Context(store, server, tokens["alice"], tokens["bob"]));
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public Task ProbeDeletionChecksAccessBeforeReturningAGenericConflict() => RunAsync([], async context =>
    {
        var created = await context.ManageAsync(HttpMethod.Post, "/manage/v1/probes", context.Alice, """{"name":"sensitive"}""");
        int id = created.Json.GetProperty("id").GetInt32();
        string path = $"/manage/v1/probes/{id}";
        var rules = new TagRuleDatabase(context.Store.Options);
        var rule = await rules.AddAsync("secret-tag", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyUp] = ["sensitive"] });
        await Assert.That((await context.ManageAsync(HttpMethod.Delete, path, "invalid")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await context.ManageAsync(HttpMethod.Delete, path, context.Bob)).Status).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await context.ManageAsync(HttpMethod.Delete, "/manage/v1/probes/999", context.Alice)).Status).IsEqualTo(HttpStatusCode.NotFound);
        var conflict = await context.ManageAsync(HttpMethod.Delete, path, context.Alice);
        await Assert.That(conflict.Status).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(conflict.Json.GetString()).IsEqualTo("The probe is referenced by a tag rule.");
        using var spec = JsonDocument.Parse(await context.Server.Client.GetStringAsync("/openapi/v1.json"));
        var delete = spec.RootElement.GetProperty("paths").GetProperty("/manage/v1/probes/{probeId}").GetProperty("delete");
        await Assert.That(delete.GetProperty("responses").TryGetProperty("409", out _)).IsTrue();
        await rules.RemoveAsync([rule.Rules.Single().Id]);
        await Assert.That((await context.ManageAsync(HttpMethod.Delete, path, context.Alice)).Status).IsEqualTo(HttpStatusCode.NoContent);
    });

    [Test]
    public Task OwnersManageProbesWithSeparateTokens() => RunAsync(["--Probing:MaxProbesPerUser=2"], async context =>
    {
        const string probes = "/manage/v1/probes";
        var unforwarded = await context.SendAsync(HttpMethod.Post, probes, context.Alice, new { name = "a" }, forwardedProto: null);
        await Assert.That(unforwarded.Status).IsEqualTo(HttpStatusCode.Unauthorized);
        foreach (string body in new[] { """{}""", """{"name":""}""", """{"name":"a/b"}""", """{"name":"a","downConsecutiveFailures":0}""", """{"name":"a","downConsecutiveFailures":101}""" })
            await Assert.That((await context.ManageAsync(HttpMethod.Post, probes, context.Alice, body)).Status).IsEqualTo(HttpStatusCode.BadRequest);

        var created = await context.ManageAsync(HttpMethod.Post, probes, context.Alice, """{"name":"a"}""");
        await Assert.That(created.Status).IsEqualTo(HttpStatusCode.Created);
        int id = created.Json.GetProperty("id").GetInt32();
        string token = created.Json.GetProperty("token").GetString()!;
        await Assert.That((await context.ManageAsync(HttpMethod.Post, probes, context.Bob, """{"name":"a"}""")).Status).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await context.ManageAsync(HttpMethod.Post, probes, context.Alice, """{"name":"b","downConsecutiveFailures":1}""")).Status).IsEqualTo(HttpStatusCode.Created);
        await Assert.That((await context.ManageAsync(HttpMethod.Post, probes, context.Alice, """{"name":"c"}""")).Status).IsEqualTo(HttpStatusCode.Conflict);

        var list = await context.ManageAsync(HttpMethod.Get, probes, context.Alice);
        await Assert.That(list.Json.EnumerateArray().Select(x => (x.GetProperty("name").GetString(), x.GetProperty("downConsecutiveFailures").GetInt32()))
            .SequenceEqual([("a", 3), ("b", 1)])).IsTrue();
        await Assert.That(list.Text).Contains("\"lastRunStartedAt\":null");
        await Assert.That(list.Text).DoesNotContain(token);
        await Assert.That(list.Text).DoesNotContain(ManagementToken.HashBearer(token)!);
        await Assert.That((await context.ManageAsync(HttpMethod.Get, probes, context.Bob)).Json.GetArrayLength()).IsEqualTo(0);

        foreach (var (method, path, body) in new[] { (HttpMethod.Patch, "", """{"name":"x"}"""), (HttpMethod.Post, "/token/rotate", null), (HttpMethod.Delete, "", null) })
        {
            await Assert.That((await context.ManageAsync(method, $"{probes}/{id}{path}", context.Bob, body)).Status).IsEqualTo(HttpStatusCode.Forbidden);
            await Assert.That((await context.ManageAsync(method, $"{probes}/999{path}", context.Alice, body)).Status).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That((await context.ManageAsync(method, $"{probes}/{id}{path}", token, body)).Status).IsEqualTo(HttpStatusCode.Unauthorized);
        }
        await Assert.That((await context.ManageAsync(HttpMethod.Patch, $"{probes}/{id}", context.Alice, "{}")).Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await context.ManageAsync(HttpMethod.Patch, $"{probes}/{id}", context.Alice, """{"name":"b"}""")).Status).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await context.ManageAsync(HttpMethod.Patch, $"{probes}/{id}", context.Alice, """{"name":"renamed","downConsecutiveFailures":7}""")).Status).IsEqualTo(HttpStatusCode.NoContent);

        var rotated = await context.ManageAsync(HttpMethod.Post, $"{probes}/{id}/token/rotate", context.Alice);
        string newToken = rotated.Json.GetProperty("token").GetString()!;
        await Assert.That((await context.StartRunAsync(token, "renamed")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await context.StartRunAsync(context.Alice, "renamed")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
        var mismatch = await context.StartRunAsync(newToken, "a");
        await Assert.That(mismatch.Status).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(mismatch.Text).Contains("update the probe's configuration");
        await Assert.That((await context.StartRunAsync(newToken, "renamed")).Status).IsEqualTo(HttpStatusCode.Created);
        await Assert.That((await context.ManageAsync(HttpMethod.Delete, $"{probes}/{id}", context.Alice)).Status).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await context.StartRunAsync(newToken, "renamed")).Status).IsEqualTo(HttpStatusCode.Unauthorized);

        using var openApi = JsonDocument.Parse(await context.Server.Client.GetStringAsync("/openapi/v1.json"));
        var paths = openApi.RootElement.GetProperty("paths");
        foreach (var (path, method, scheme) in new[]
        {
            (probes, "post", "ManagementBearer"), ("/manage/v1/connectivity", "get", "ManagementBearer"),
            ("/probe/v1/runs", "post", "ProbeBearer"), ("/probe/v1/runs/{runId}/results", "put", "ProbeBearer"),
        })
        {
            var security = paths.GetProperty(path).GetProperty(method).GetProperty("security");
            await Assert.That(security.EnumerateArray().Single().EnumerateObject().Single().Name).IsEqualTo(scheme);
        }
        var from = paths.GetProperty("/manage/v1/nodes/{nodeId}/connectivity").GetProperty("get").GetProperty("parameters")
            .EnumerateArray().Single(x => x.GetProperty("name").GetString() == "from");
        await Assert.That(from.GetProperty("description").GetString()).Contains("24 hours");
    });

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task RepeatedManagedTagsRejectTheEntirePostAndPut(bool withPlugin) => RunAsync([], async context =>
    {
        await context.Store.ExecuteAsync(db => db.Groups.Where(x => x.Name == "private").ExecuteUpdateAsync(s => s.SetProperty(x => x.OwnerUserId, 1)));
        int group = (await context.Store.FindGroupAsync("private"))!.Id;
        await context.ManageAsync(HttpMethod.Post, "/manage/v1/probes", context.Alice, """{"name":"probe","downConsecutiveFailures":1}""");
        var rules = new TagRuleDatabase(context.Store.Options);
        await rules.AddAsync("reachable", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyUp] = ["probe"] });
        string path = $"/manage/v1/groups/{group}/nodes";
        var details = new { host = Host, port = 80, plugin = withPlugin ? "plugin" : null, tags = Array.Empty<string>() };
        var valid = await context.SendAsync(HttpMethod.Post, path, context.Alice, new { name = "node", details }, "https");
        await Assert.That(valid.Status).IsEqualTo(HttpStatusCode.Created);
        var node = (await context.Store.FindNodeAsync("private", "node"))!;
        long revision = await context.Store.GetRevisionAsync();

        var oversized = details with { port = 443, tags = Enumerable.Repeat("reachable", 66).ToArray() };
        var post = await context.SendAsync(HttpMethod.Post, path, context.Alice, new { name = "extra", details = oversized }, "https");
        var put = await context.SendAsync(HttpMethod.Put, $"/manage/v1/nodes/{node.Uuid}", context.Alice, oversized, "https");
        await Assert.That(post.Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(put.Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await context.Store.GetRevisionAsync()).IsEqualTo(revision);
        await Assert.That(await context.Store.FindNodeAsync("private", "extra")).IsNull();
        var unchanged = (await new NodeDatabase(context.Store.Options).GetAsync("private", "node"))!;
        await Assert.That(unchanged.Port).IsEqualTo(80);
        await Assert.That(unchanged.Tags.SequenceEqual(withPlugin ? [] : ["reachable"])).IsTrue();
    });

    [Test]
    public Task ConcurrentReportsCommitTagsBeforeReturningAndOwnerUpdatesCannotClearThem() => RunAsync([], async context =>
    {
        await context.Store.ExecuteAsync(db => db.Nodes.Where(x => x.Name == "hidden").ExecuteUpdateAsync(s => s.SetProperty(x => x.OwnerUserId, 1)));
        string token = (await context.ManageAsync(HttpMethod.Post, "/manage/v1/probes", context.Alice,
            """{"name":"probe","downConsecutiveFailures":1}""")).Json.GetProperty("token").GetString()!;
        var rules = new TagRuleDatabase(context.Store.Options);
        await rules.AddAsync("down", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyDown] = ["probe"] });
        var run = (await context.StartRunAsync(token, "probe")).Json;
        string path = $"/probe/v1/runs/{run.GetProperty("runId").GetInt64()}/results";
        var target = run.GetProperty("targets")[0];
        var entry = new
        {
            nodeId = target.GetProperty("nodeId").GetGuid(),
            endpointVersion = target.GetProperty("endpointVersion").GetInt64(),
            credentialHash = target.GetProperty("credentialHash").GetString(),
            tcpOutcome = 1,
            udpOutcome = 1,
        };
        async Task AssertTagAsync()
        {
            var listed = await context.ManageAsync(HttpMethod.Get, "/manage/v1/nodes", context.Alice);
            var tags = listed.Json.EnumerateArray().Single().GetProperty("details").GetProperty("tags");
            await Assert.That(tags.EnumerateArray().Single().GetString()).IsEqualTo("down");
        }

        long revision = await context.Store.GetRevisionAsync();
        async Task SubmitAsync()
        {
            var response = await context.SendAsync(HttpMethod.Put, path, token, new { results = new[] { entry } }, null);
            await Assert.That(response.Status).IsEqualTo(HttpStatusCode.NoContent);
            await AssertTagAsync();
        }
        await Task.WhenAll(SubmitAsync(), SubmitAsync());
        await SubmitAsync();
        await Assert.That(await context.Store.GetRevisionAsync()).IsEqualTo(revision + 1);
        await Assert.That(await context.Store.ReadAsync(db => db.ProbeNodeStates.Select(x => x.ConsecutiveFailures).SingleAsync())).IsEqualTo(1);
        var update = await context.ManageAsync(HttpMethod.Put, $"/manage/v1/nodes/{entry.nodeId}", context.Alice,
            """{"host":"secret-host.example","port":8388,"tags":[]}""");
        await Assert.That(update.Status).IsEqualTo(HttpStatusCode.NoContent);
        await AssertTagAsync();
    });

    [Test]
    public Task ProbesReportResultsThatAreVisibleWithoutSecrets() => RunAsync([], async context =>
    {
        string token = (await context.ManageAsync(HttpMethod.Post, "/manage/v1/probes", context.Alice, """{"name":"probe","downConsecutiveFailures":1}""")).Json.GetProperty("token").GetString()!;
        foreach (string? body in new[]
        {
            null, "", "null", "[]", "{", """{"ipv4":true,"ipv6":true}""", """{"name":null,"ipv4":true,"ipv6":true}""", """{"name":"probe","ipv4":true}""",
            """{"name":"probe","ipv6":true}""", """{"name":"probe","ipv4":false,"ipv6":false}""", $$"""{"name":"{{new string('a', 5000)}}","ipv4":true,"ipv6":true}""",
        })
            await Assert.That((await context.SendAsync(HttpMethod.Post, "/probe/v1/runs", token, body, null)).Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await context.SendAsync(HttpMethod.Post, "/probe/v1/runs", null, "{", null)).Status).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await context.StartRunAsync(token, "probe", "http")).Status).IsEqualTo(HttpStatusCode.Unauthorized);

        var run = await context.StartRunAsync(token, "probe", "https");
        await Assert.That(run.Status).IsEqualTo(HttpStatusCode.Created);
        await Assert.That(run.NoStore).IsTrue();
        await Assert.That(run.Text).Contains("\"endpointVersion\":0");
        var targets = run.Json.GetProperty("targets").EnumerateArray().ToArray();
        await Assert.That(targets.Length).IsEqualTo(2);
        await Assert.That(targets.All(x => x.GetProperty("host").GetString() == Host && x.GetProperty("port").GetInt32() == 8388
            && x.GetProperty("method").GetString() == "aes-256-gcm" && x.GetProperty("password").GetString() == Password)).IsTrue();
        await Assert.That(targets[0].GetProperty("tcpFastOpen").GetBoolean()).IsFalse();
        await Assert.That(targets[1].GetProperty("tcpFastOpen").GetBoolean()).IsTrue();
        await Assert.That(targets[1].GetProperty("identityPsks")[0].GetString()).IsEqualTo(Psk);
        string fingerprint = targets[0].GetProperty("credentialHash").GetString()!;
        await Assert.That(fingerprint).IsEqualTo(ProbeTargets.HashCredential("aes-256-gcm", Password));
        var limited = await context.StartRunAsync(token, "probe");
        await Assert.That(limited.Status).IsEqualTo(HttpStatusCode.TooManyRequests);
        await Assert.That(limited.RetryAfter!.Value.TotalSeconds is > 0 and <= 60).IsTrue();

        string results = $"/probe/v1/runs/{run.Json.GetProperty("runId").GetInt64()}/results";
        string Entry(int target, string outcomes, string version = "\"endpointVersion\":0") =>
            $$"""{"nodeId":"{{targets[target].GetProperty("nodeId").GetString()}}",{{version}},"credentialHash":"{{fingerprint}}",{{outcomes}}}""";
        const string timeout = "\"tcpOutcome\":1,\"udpOutcome\":1";
        foreach (string? entries in new[]
        {
            "null",
            Entry(0, "\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":null,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":99,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":-1,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":6,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":\"Success\",\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":0,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":0,\"tcpLatencyMs\":-1,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":1,\"tcpLatencyMs\":0,\"udpOutcome\":1"),
            Entry(0, "\"tcpOutcome\":1,\"udpOutcome\":4,\"udpLatencyMs\":5"),
            Entry(0, timeout, "\"endpointVersion\":-1"),
            Entry(0, timeout, "\"unknown\":0"),
            Entry(0, timeout).Replace(fingerprint, ""),
            Entry(0, timeout).Replace(fingerprint, fingerprint[1..]),
            Entry(0, timeout).Replace(fingerprint, fingerprint + "0"),
            Entry(0, timeout).Replace(fingerprint, fingerprint.ToUpperInvariant()),
            Entry(0, timeout).Replace(fingerprint, "g" + fingerprint[1..]),
            Entry(0, timeout).Replace(targets[0].GetProperty("nodeId").GetString()!, Guid.Empty.ToString()),
            Entry(0, timeout).Replace($"\"{fingerprint}\"", "null"),
            Entry(0, timeout) + "," + Entry(0, timeout),
            Entry(0, timeout).Replace("\"nodeId\"", "\"id\""),
            string.Join(',', Enumerable.Range(0, 10_001).Select(_ => $$"""{"nodeId":"{{Guid.NewGuid()}}","endpointVersion":0,"credentialHash":"{{fingerprint}}",{{timeout}}}""")),
            Entry(0, timeout, $"\"padding\":\"{new string('a', 4 * 1024 * 1024)}\",\"endpointVersion\":0"),
        })
            await Assert.That((await context.SendAsync(HttpMethod.Put, results, token, $$"""{"results":[{{entries}}]}""", null)).Status).IsEqualTo(HttpStatusCode.BadRequest);
        foreach (string body in new[] { "{}", """{"results":null}""" })
            await Assert.That((await context.SendAsync(HttpMethod.Put, results, token, body, null)).Status).IsEqualTo(HttpStatusCode.BadRequest);
        string valid = $$"""{"results":[{{Entry(0, "\"tcpOutcome\":0,\"tcpLatencyMs\":0,\"udpOutcome\":0,\"udpLatencyMs\":12")}},{{Entry(1, timeout, "\"endpointVersion\":7")}}]}""";
        await Assert.That((await context.SendAsync(HttpMethod.Put, $"/probe/v1/runs/{long.MaxValue}/results", token, valid, null)).Status).IsEqualTo(HttpStatusCode.NotFound);
        foreach (string invalidId in new[] { "0", "-1", "9223372036854775808", "abc", Guid.NewGuid().ToString() })
            await Assert.That((await context.SendAsync(HttpMethod.Put, $"/probe/v1/runs/{invalidId}/results", token, valid, null)).Status).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await context.SendAsync(HttpMethod.Put, results, context.Alice, valid, null)).Status).IsEqualTo(HttpStatusCode.Unauthorized);


        // Clients that send an oversized body right away may lose the connection before they read the response.
        foreach (bool chunked in new[] { false, true })
        {
            string oversized = $$"""{"results":[{{Entry(0, timeout)}}],"padding":"{{new string('a', 4 * 1024 * 1024)}}"}""";
            using var request = new HttpRequestMessage(HttpMethod.Put, results) { Content = new StringContent(oversized, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.ExpectContinue = false;
            request.Headers.TransferEncodingChunked = chunked;
            try
            {
                using var response = await context.Server.Client.SendAsync(request);
                await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            }
            catch (HttpRequestException)
            {
            }
            await Assert.That(await context.Store.ReadAsync(db => db.ProbeRuns.Select(x => x.CompletedAt).SingleAsync())).IsNull();
            await Assert.That(await context.Store.ReadAsync(async db => await db.ProbeResults.CountAsync() + await db.ProbeNodeStates.CountAsync())).IsEqualTo(0);
        }

        // A newer run replaces the pending one.
        async Task<string> StartNewerRunAsync()
        {
            await context.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE ProbeRuns SET StartedAt = StartedAt - 60"));
            var newer = await context.StartRunAsync(token, "probe");
            await Assert.That(newer.Status).IsEqualTo(HttpStatusCode.Created);
            return $"/probe/v1/runs/{newer.Json.GetProperty("runId").GetInt64()}/results";
        }
        await StartNewerRunAsync();
        await Assert.That((await context.SendAsync(HttpMethod.Put, results, token, valid, null)).Status).IsEqualTo(HttpStatusCode.Conflict);

        // Renaming the probe does not affect a run in progress.
        results = await StartNewerRunAsync();
        await Assert.That((await context.ManageAsync(HttpMethod.Patch, "/manage/v1/probes/1", context.Alice, """{"name":"renamed"}""")).Status).IsEqualTo(HttpStatusCode.NoContent);
        for (int i = 0; i < 2; i++)
            await Assert.That((await context.SendAsync(HttpMethod.Put, results, token, valid, null)).Status).IsEqualTo(HttpStatusCode.NoContent);

        // Alice sees her private group; Bob only sees the public one, and nobody sees secrets or other users.
        var alice = await context.ManageAsync(HttpMethod.Get, "/manage/v1/connectivity", context.Alice);
        await Assert.That(alice.Json.EnumerateArray().Select(x => x.GetProperty("node").GetString()).SequenceEqual(["hidden", "open", "plugin"])).IsTrue();
        var tested = alice.Json[0].GetProperty("probes")[0];
        await Assert.That((tested.GetProperty("status").GetString(), tested.GetProperty("probeable").GetBoolean())).IsEqualTo(("up", true));
        await Assert.That((tested.GetProperty("tcpOutcome").GetInt32(), tested.GetProperty("tcpLatencyMs").GetInt32(), tested.GetProperty("udpLatencyMs").GetInt32(),
            tested.GetProperty("consecutiveFailures").GetInt32())).IsEqualTo((0, 0, 12, 0));
        await Assert.That(tested.GetProperty("lastObservedAt").ValueKind).IsEqualTo(JsonValueKind.String);
        var bob = await context.ManageAsync(HttpMethod.Get, "/manage/v1/connectivity", context.Bob);
        await Assert.That(bob.Json.GetArrayLength()).IsEqualTo(2);
        var untested = bob.Json[0].GetProperty("probes")[0];
        await Assert.That((untested.GetProperty("status").GetString(), untested.GetProperty("probeable").GetBoolean(), untested.GetProperty("lastObservedAt").ValueKind))
            .IsEqualTo(("up", true, JsonValueKind.Null));
        await Assert.That(bob.Json[1].GetProperty("probes")[0].GetRawText()).Contains("\"probeable\":false,\"status\":null,\"consecutiveFailures\":0,\"lastObservedAt\":null");

        int privateId = (await context.Store.FindGroupAsync("private"))!.Id;
        Guid hidden = (await context.Store.FindNodeAsync("private", "hidden"))!.Uuid;
        await Assert.That((await context.ManageAsync(HttpMethod.Get, $"/manage/v1/connectivity?groupId={privateId}", context.Alice)).Json.GetArrayLength()).IsEqualTo(1);
        await Assert.That((await context.ManageAsync(HttpMethod.Get, $"/manage/v1/connectivity?groupId={privateId}", context.Bob)).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await context.ManageAsync(HttpMethod.Get, $"/manage/v1/nodes/{hidden}/connectivity", context.Bob)).Status).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await context.ManageAsync(HttpMethod.Get, "/manage/v1/connectivity", token)).Status).IsEqualTo(HttpStatusCode.Unauthorized);

        // Without a range, history only covers the last 24 hours, and no runs from before the clock was set back.
        var history = $"/manage/v1/nodes/{hidden}/connectivity";
        await context.Store.WriteAsync(async db =>
        {
            var old = DateTimeOffset.UtcNow.AddHours(-25);
            db.ProbeRuns.Add(new ProbeRunRecord { Id = 1000, ProbeId = 1, StartedAt = old, CompletedAt = old, IPv4 = true });
            await db.SaveChangesAsync();
            db.ProbeResults.Add(new ProbeResultRecord { RunId = 1000, NodeId = 1, TcpOutcome = ProbeOutcome.ConnectFailed, UdpOutcome = ProbeOutcome.Timeout });
            var future = DateTimeOffset.UtcNow.AddHours(1);
            db.ProbeRuns.Add(new ProbeRunRecord { Id = 999, ProbeId = 1, StartedAt = future, CompletedAt = future, IPv4 = true });
            await db.SaveChangesAsync();
            db.ProbeResults.Add(new ProbeResultRecord { RunId = 999, NodeId = 1, TcpOutcome = ProbeOutcome.ConnectFailed, UdpOutcome = ProbeOutcome.Timeout });
        });
        var recent = await context.ManageAsync(HttpMethod.Get, history, context.Alice);
        await Assert.That(recent.Json.GetProperty("results").GetArrayLength()).IsEqualTo(1);
        await Assert.That(recent.Text).Contains("\"tcpOutcome\":0,\"tcpLatencyMs\":0,\"udpOutcome\":0,\"udpLatencyMs\":12");
        await Assert.That(recent.Text).Contains("\"nextBeforeRunId\":null");
        var firstPage = await context.ManageAsync(HttpMethod.Get, history + "?from=2020-01-01&limit=1", context.Alice);
        await Assert.That(firstPage.Json.GetProperty("results")[0].GetProperty("tcpOutcome").GetInt32()).IsEqualTo(2);
        await Assert.That(firstPage.Json.GetProperty("nextBeforeRunId").GetInt64()).IsEqualTo(1000L);
        var secondPage = await context.ManageAsync(HttpMethod.Get, history + "?from=2020-01-01&limit=1&beforeRunId=1000", context.Alice);
        await Assert.That(secondPage.Json.GetProperty("results")[0].GetProperty("tcpOutcome").GetInt32()).IsEqualTo(0);
        foreach (string query in new[] { "limit=0", "limit=1001", "from=yesterday", "from=2026-01-02&to=2026-01-01", "beforeRunId=x" })
            await Assert.That((await context.ManageAsync(HttpMethod.Get, $"{history}?{query}", context.Alice)).Status).IsEqualTo(HttpStatusCode.BadRequest);
        foreach (string query in new[] { "to=0001-01-01T00:00:00Z", "to=0001-01-01T23:30:00-02:00", "to=0001-01-02T01:00:00%2B14:00", "from=9999-12-31T23:59:59%2B14:00" })
        {
            var extreme = await context.ManageAsync(HttpMethod.Get, $"{history}?{query}", context.Alice);
            await Assert.That((extreme.Status, extreme.Json.GetProperty("results").GetArrayLength())).IsEqualTo((HttpStatusCode.OK, 0));
        }

        string logs = await context.Server.StopAsync();
        await Assert.That(logs).Contains("Discarded 1 outdated or ineligible result(s) from probe ID 1.");
        await Assert.That(logs).Contains("HTTP PUT " + results + " by alice (user ID 1)");
        string probeHash = ManagementToken.HashBearer(token)!;
        foreach (string secret in new[] { token, probeHash, context.Alice, context.Bob, Password, Psk, Host, fingerprint })
            await Assert.That(logs).DoesNotContain(secret);
        foreach (string response in new[] { alice.Text, bob.Text, recent.Text, firstPage.Text })
            foreach (string secret in new[] { probeHash, Password, Psk, Host, fingerprint, "8388", "alice", "bob" })
                await Assert.That(response).DoesNotContain(secret);
    });

    [Test]
    [Arguments("--Probing:MaxProbesPerUser=0", "Probing:MaxProbesPerUser must be greater than zero.")]
    [Arguments("--Probing:RetentionDays=-1", "Probing:RetentionDays must be between 0 and 36500.")]
    [Arguments("--Probing:RetentionDays=36501", "Probing:RetentionDays must be between 0 and 36500.")]
    public async Task InvalidOptionsPreventStartup(string argument, string message)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var error = await Assert.That(() => ServerProcess.StartAsync(directory.FullName, argument)).Throws<InvalidOperationException>();
            await Assert.That(error!.Message).Contains(message);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    private sealed record ApiResponse(HttpStatusCode Status, string Text, bool NoStore, TimeSpan? RetryAfter)
    {
        public JsonElement Json => JsonElement.Parse(Text);
    }

    private sealed record Context(StorageDatabase Store, ServerProcess Server, string Alice, string Bob)
    {
        public Task<ApiResponse> ManageAsync(HttpMethod method, string path, string token, string? body = null) =>
            SendAsync(method, path, token, body, "https");

        public Task<ApiResponse> StartRunAsync(string token, string name, string? forwardedProto = null) =>
            SendAsync(HttpMethod.Post, "/probe/v1/runs", token, new { name, ipv4 = true, ipv6 = true }, forwardedProto);

        public async Task<ApiResponse> SendAsync(HttpMethod method, string path, string? token, object? body, string? forwardedProto)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (forwardedProto is not null)
                request.Headers.Add("X-Forwarded-Proto", forwardedProto);
            if (body is not null)
                request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            // The server rejects an oversized body without reading it, so do not send one before the response.
            request.Headers.ExpectContinue = request.Content?.Headers.ContentLength > 4 * 1024 * 1024;
            using var response = await Server.Client.SendAsync(request);
            return new(response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.CacheControl?.NoStore == true, response.Headers.RetryAfter?.Delta);
        }
    }
}
