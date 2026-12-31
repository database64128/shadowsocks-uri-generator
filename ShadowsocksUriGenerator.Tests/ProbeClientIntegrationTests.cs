using ShadowsocksUriGenerator.Probing;
using ShadowsocksUriGenerator.Storage;
using ProbeOutcome = ShadowsocksUriGenerator.Probing.ProbeOutcome;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeClientIntegrationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ReportsOneCompleteRunThroughTheServer(bool unix)
    {
        var directory = Directory.CreateTempSubdirectory();
        string socketPath = Path.Combine(directory.FullName, "s");
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddGroupAsync();
            var (token, hash) = ManagementToken.Generate();
            await fixture.Probes.CreateAsync("alice", "probe", 3, hash);
            string unixUrl = "http://unix:" + (OperatingSystem.IsWindows() ? "/" : "") + socketPath;
            string[] endpoints = unix ? ["--Kestrel:Endpoints:Api:Url=http://127.0.0.1:0", $"--Kestrel:Endpoints:Unix:Url={unixUrl}"] : [];
            await using var server = await ServerProcess.StartAsync(directory.FullName, endpoints);
            string url = unix ? unixUrl : server.Addresses[0];
            var options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings(url, token)) with { Timeout = TimeSpan.FromSeconds(5) };
            using var client = ProbeApiClient.CreateClient(options.APIBaseUrl);
            var logger = new TestProbeLogger();
            using var node = new TestProbeNode();
            await fixture.SetCredentialAsync("alice", node.Target.Method, node.Target.Password);
            await fixture.Nodes.AddAsync("alpha", "local", node.Target.Host, node.Target.Port, null, null, null, null, null, [], [], tcpFastOpen: true);

            var responses = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
            await new ProbeRunner(options, client, logger).RunAsync(node.Token);
            await Assert.That(logger.Text).Contains("completed run");
            await responses;
            var run = await fixture.Store.ReadAsync(db => db.ProbeRuns.SingleAsync());
            await Assert.That(run.IPv4 && !run.IPv6 && run.CompletedAt.HasValue).IsTrue();
            var result = await fixture.Store.ReadAsync(db => db.ProbeResults.SingleAsync());
            await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((Storage.ProbeOutcome.Success, Storage.ProbeOutcome.Success));
            await Assert.That(result.TcpLatencyMs >= 0 && result.UdpLatencyMs >= 0).IsTrue();

            // Exercise zero latency explicitly, regardless of the speed of the loopback network.
            await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE ProbeRuns SET StartedAt = StartedAt - 60"));
            var api = new ProbeApiClient(options, client, logger);
            var second = await api.StartAsync(node.Token);
            var target = second!.Targets.Single();
            await Assert.That(target.TcpFastOpen).IsTrue();
            ProbeResult[] results = [new(target.NodeId, target.EndpointVersion, target.CredentialHash, ProbeOutcome.Success, 0, ProbeOutcome.Success, 0)];
            await Assert.That(await api.CompleteAsync(second.RunId, results, node.Token)).IsTrue();
            var saved = await fixture.Store.ReadAsync(db => db.ProbeResults.SingleAsync(x => x.RunId == second.RunId));
            await Assert.That(saved.TcpLatencyMs == 0 && saved.UdpLatencyMs == 0).IsTrue();
            string logs = await server.StopAsync();
            await Assert.That(logs.Split($"HTTP PUT /probe/v1/runs/{run.Id}/results ").Length).IsEqualTo(2);
            await Assert.That(logs).Contains("returned 204");
            foreach (string secret in new[] { token, node.Target.Password, target.CredentialHash })
                await Assert.That(logger.Text + logs).DoesNotContain(secret);
        }
        finally
        {
            File.Delete(socketPath);
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task DistinguishesBothStartConflictsAndDropsStaleResults()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            int group = await fixture.AddGroupAsync();
            await fixture.AddNodeAsync(host: "127.0.0.1");
            var (token, hash) = ManagementToken.Generate();
            await fixture.Probes.CreateAsync("alice", "probe", 3, hash);
            await using var server = await ServerProcess.StartAsync(directory.FullName, "--ConnectionStrings:Storage=Data Source=data.db;Default Timeout=1");
            var options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings(server.Addresses[0], token)) with { Interval = TimeSpan.FromMinutes(5) };
            using var client = ProbeApiClient.CreateClient(options.APIBaseUrl);
            var logger = new TestProbeLogger();
            var wrongName = new ProbeApiClient(options with { Name = "other" }, client, logger);
            await Assert.That(await wrongName.StartAsync(default)).IsNull();
            await Assert.That(logger.Text).Contains("The probe name does not match the token.");
            var clock = new RetryClock();
            var api = new ProbeApiClient(options, client, logger, clock);
            var first = await api.StartAsync(default);
            var next = api.StartAsync(default);
            var limited = await clock.WaitAsync();
            await Assert.That(limited.TotalSeconds is > 0 and <= 60).IsTrue();
            await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE ProbeRuns SET StartedAt = StartedAt - 60"));
            clock.Resume();
            var second = await next;
            await Assert.That(logger.Text).Contains("HTTP 429");
            await Assert.That(await api.CompleteAsync(first!.RunId, [], default)).IsFalse();
            await Assert.That(logger.Text).Contains("HTTP 409 (Conflict)");
            await Assert.That(await api.CompleteAsync(long.MaxValue, [], default)).IsFalse();
            await Assert.That(logger.Text).Contains("HTTP 404");

            // Hold a real writer lock until the server requests a retry.
            await using (var writer = new StorageContext(fixture.Store.Options))
            {
                await using var transaction = await writer.Database.BeginTransactionAsync();
                var complete = api.CompleteAsync(second!.RunId, [], default);
                await Assert.That(await clock.WaitAsync()).IsEqualTo(TimeSpan.FromSeconds(30));
                await Assert.That(logger.Text).Contains("HTTP 503");
                await transaction.RollbackAsync();
                clock.Resume();
                await Assert.That(await complete).IsTrue();
            }
            await fixture.Store.ExecuteAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE ProbeRuns SET StartedAt = StartedAt - 60;
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {ProbeRunDatabase.MaxTargetsPerRun})
                INSERT INTO Nodes (GroupId, Name, Uuid, Host, Port, Deactivated, EndpointVersion)
                SELECT {group}, 'extra-' || i, printf('%08X-0000-7000-8000-000000000000', i), '127.0.0.1', 443, 0, 0 FROM n
                """));
            await Assert.That(await api.StartAsync(default)).IsNull();
            await Assert.That(logger.Text).Contains("The probe can test more than 10000 nodes");
            await Assert.That(logger.Text).DoesNotContain(token);
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task CancellationDiscardsPartialResultsAndStopsSchedulingNodes()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var fixture = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await fixture.AddGroupAsync();
            var (token, hash) = ManagementToken.Generate();
            await fixture.Probes.CreateAsync("alice", "probe", 3, hash);
            await using var server = await ServerProcess.StartAsync(directory.FullName);
            using var first = new TestProbeNode();
            using var second = new TestProbeNode();
            using var third = new TestProbeNode();
            await fixture.SetCredentialAsync("alice", first.Target.Method, first.Target.Password);
            foreach (var node in new[] { first, second, third })
                await fixture.Nodes.AddAsync("alpha", node.Target.NodeId.ToString(), node.Target.Host, node.Target.Port, null, null, null, null, null, [], []);
            var options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings(server.Addresses[0], token)) with { Concurrency = 1, Timeout = TimeSpan.FromSeconds(30) };
            using var client = ProbeApiClient.CreateClient(options.APIBaseUrl);
            using var stop = new CancellationTokenSource();
            var run = new ProbeRunner(options, client, new TestProbeLogger()).RunAsync(stop.Token);
            await Task.WhenAll(first.TcpAsync(), first.UdpAsync());
            await second.Udp.ReceiveAsync(second.Token);
            stop.Cancel();
            await Assert.That(async () => await run.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
            await Assert.That(third.Pending || third.Udp.Available > 0).IsFalse();
            await Assert.That(await fixture.Store.ReadAsync(db => db.ProbeResults.CountAsync())).IsEqualTo(0);
            await Assert.That(await server.StopAsync()).DoesNotContain("HTTP PUT");
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task SchedulingSkipsMissedIntervals()
    {
        var options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings());
        await Assert.That(ProbeService.NextDelay(options, TimeSpan.FromSeconds(125))).IsEqualTo(TimeSpan.FromSeconds(55));
        options = options with { Jitter = TimeSpan.FromSeconds(10) };
        await Assert.That(ProbeService.NextDelay(options, TimeSpan.FromSeconds(1)).TotalSeconds is >= 59 and <= 69).IsTrue();
    }

    private sealed class RetryClock : TimeProvider
    {
        private TaskCompletionSource<TimeSpan> _delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ITimer? _timer;
        private TimeSpan _elapsed;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + _elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            _elapsed += dueTime;
            _delay.SetResult(dueTime);
            return _timer;
        }

        public Task<TimeSpan> WaitAsync() => _delay.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Resume()
        {
            _delay = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _timer!.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
