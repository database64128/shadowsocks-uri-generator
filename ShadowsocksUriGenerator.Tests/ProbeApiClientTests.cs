using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Probing;
using System.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeApiClientTests
{
    private static readonly ProbeOptions Options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings());

    [Test]
    [Arguments("https://localhost", false)]
    [Arguments("https://127.0.0.1", false)]
    [Arguments("https://[::1]", false)]
    [Arguments("http://localhost", false)]
    [Arguments("unix:/run/probe.sock", false)]
    [Arguments("https://api.example.org", true)]
    public async Task OnlyRemoteHttpsUsesSystemProxies(string url, bool useProxy)
    {
        using var handler = ProbeApiClient.CreateHandler(ApiEndpoint.Parse(url)!);
        await Assert.That(handler.UseProxy).IsEqualTo(useProxy);
    }

    [Test]
    public async Task RequestsKeepZeroFalseAndTheWholeRunOnRetry()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body)>();
        var clock = new AdvancingClock();
        using var client = new HttpClient(new Handler(async request =>
        {
            await Assert.That(request.Headers.Authorization?.Scheme).IsEqualTo("Bearer");
            await Assert.That(request.Headers.Authorization?.Parameter == Options.APIToken).IsTrue();
            await Assert.That(request.Headers.Any(x => x.Key == "Forwarded" || x.Key.StartsWith("X-Forwarded-"))).IsFalse();
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, await request.Content!.ReadAsStringAsync()));
            if (requests.Count is 1 or 3)
            {
                return new(requests.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)) },
                };
            }
            await Assert.That(clock.Delays.Last()).IsEqualTo(TimeSpan.FromSeconds(2));
            return requests.Count == 2
                ? new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId = 42, targets = Array.Empty<object>() }) }
                : new(HttpStatusCode.NoContent);
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger(), clock);
        var run = await api.StartAsync(default);
        ProbeResult[] results = [.. Enumerable.Range(0, 10_000).Select(i =>
            new ProbeResult(Guid.NewGuid(), i, new string('a', 64), ProbeOutcome.Success, 0, ProbeOutcome.Timeout, null))];
        await Assert.That(await api.CompleteAsync(run!.RunId, results, default)).IsTrue();
        await Assert.That(requests.Count).IsEqualTo(4);
        await Assert.That(requests[0]).IsEqualTo(requests[1]);
        await Assert.That(requests[0]).IsEqualTo((HttpMethod.Post, "/probe/v1/runs", """{"name":"probe","ipv4":true,"ipv6":false}"""));
        await Assert.That(requests[2]).IsEqualTo(requests[3]);
        await Assert.That((requests[2].Method, requests[2].Path)).IsEqualTo((HttpMethod.Put, "/probe/v1/runs/42/results"));
        var sent = JsonElement.Parse(requests[2].Body).GetProperty("results");
        await Assert.That(sent.GetArrayLength()).IsEqualTo(results.Length);
        await Assert.That(sent[0].GetProperty("endpointVersion").GetInt32()).IsEqualTo(0);
        await Assert.That(sent[0].GetProperty("tcpOutcome").GetInt32()).IsEqualTo(0);
        await Assert.That(sent[0].GetProperty("tcpLatencyMs").GetInt32()).IsEqualTo(0);
        await Assert.That(sent[0].TryGetProperty("udpLatencyMs", out _)).IsFalse();
    }

    [Test]
    public async Task PermanentErrorsNeverRetryOrExposeCredentials()
    {
        var logger = new TestProbeLogger();
        int count = 0;
        foreach (var status in new[] { HttpStatusCode.BadRequest, HttpStatusCode.Unauthorized, HttpStatusCode.Conflict, HttpStatusCode.NotFound })
        {
            using var client = new HttpClient(new Handler(request =>
            {
                count++;
                return Task.FromResult(new HttpResponseMessage(status) { Content = JsonContent.Create($"{Options.APIToken} node-password") });
            }))
            { BaseAddress = Options.APIBaseUrl.BaseAddress };
            var api = new ProbeApiClient(Options, client, logger);
            await Assert.That(await api.StartAsync(default)).IsNull();
            await Assert.That(await api.CompleteAsync(123, [], default)).IsFalse();
            await Assert.That(logger.Text).Contains($"HTTP {(int)status}");
        }
        await Assert.That(count).IsEqualTo(8);
        await Assert.That(logger.Text).DoesNotContain(Options.APIToken);
        await Assert.That(logger.Text).DoesNotContain("node-password");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RecoversAfterAnExtendedOutage(bool put)
    {
        var clock = new AdvancingClock();
        var bodies = new List<string>();
        using var client = new HttpClient(new Handler(async request =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            if (bodies.Count <= 5)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return put ? new(HttpStatusCode.NoContent)
                : new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId = 42, targets = Array.Empty<object>() }) };
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger(), clock);
        if (put)
            await Assert.That(await api.CompleteAsync(42, [], default)).IsTrue();
        else
            await Assert.That(await api.StartAsync(default)).IsNotNull();
        await Assert.That(clock.Delays.Sum(x => x.TotalSeconds) > 8).IsTrue();
        await Assert.That(bodies.Count).IsEqualTo(6);
        await Assert.That(bodies.Distinct().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task FirstPutCanFinishAfterTheRetryDeadline()
    {
        var clock = new AdvancingClock();
        var deadline = clock.GetUtcNow() + Options.Interval;
        clock.Advance(Options.Interval - TimeSpan.FromMilliseconds(10));
        using var client = new HttpClient(new Handler(async (_, token) =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(100, token);
            return new(HttpStatusCode.NoContent);
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger(), clock);
        await Assert.That(api.AttemptTimeout(deadline, firstPut: true)).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(api.AttemptTimeout(deadline, firstPut: false)).IsEqualTo(TimeSpan.FromMilliseconds(10));
        await Assert.That(await api.CompleteAsync(42, [], default, deadline)).IsTrue();
        await Assert.That(api.AttemptTimeout(deadline, firstPut: false)).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    [Arguments(1, -1, 1)]
    [Arguments(1, 0, 0)]
    [Arguments(8, 1, 0)]
    [Arguments(1, 29_999, 0)]
    [Arguments(8, 30_000, 8 * 3_600_000 - 30_000)]
    public async Task SchedulingAllowsOnlyShortOverruns(int hours, int lateMilliseconds, int expectedMilliseconds)
    {
        var clock = new AdvancingClock();
        var options = Options with { Interval = TimeSpan.FromHours(hours) };
        var start = clock.GetUtcNow();
        var period = options.Interval + TimeSpan.FromSeconds(7);
        clock.Advance(period + TimeSpan.FromMilliseconds(lateMilliseconds));
        var delay = ProbeService.NextDelay(options, clock.GetUtcNow() - start, period);
        await Assert.That(delay).IsEqualTo(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Test]
    public async Task BackoffStopsBeforeTheSharedDeadline()
    {
        var clock = new AdvancingClock();
        int attempts = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            attempts++;
            throw new HttpRequestException();
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger(), clock);
        var deadline = clock.GetUtcNow().AddMinutes(5);
        await Assert.That(await api.CompleteAsync(1, [], default, deadline)).IsFalse();
        await Assert.That(attempts).IsEqualTo(clock.Delays.Count + 1);
        await Assert.That(clock.Delays.All(t => t.TotalSeconds is >= 1 and <= 60)).IsTrue();
        await Assert.That((deadline - clock.GetUtcNow()).TotalSeconds is > 0 and <= 60).IsTrue();
        await Assert.That(ProbeApiClient.Deadline(DateTimeOffset.MaxValue.AddSeconds(-1), Options.Interval)).IsEqualTo(DateTimeOffset.MaxValue);
    }

    [Test]
    public async Task ExcessiveRetryAfterIsCappedAndSkippedRunsAreLogged()
    {
        var clock = new AdvancingClock();
        var logger = new TestProbeLogger();
        int count = 0;
        using var client = new HttpClient(new Handler(request => Task.FromResult(++count == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Headers = { RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.MaxValue) },
            }
            : new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId = 1, targets = Array.Empty<object>() }) })))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, logger, clock);
        await Assert.That(await api.StartAsync(default)).IsNull();
        await Assert.That(await api.StartAsync(default)).IsNull();
        await Assert.That(count).IsEqualTo(1);
        await Assert.That(logger.Text).Contains("skipping");
        clock.Advance(TimeSpan.FromMinutes(15));
        await Assert.That(await api.StartAsync(default)).IsNotNull();
    }

    [Test]
    [Arguments("disconnect")]
    [Arguments("charset")]
    [Arguments("oversized")]
    public async Task ConflictBodiesCannotCauseRetries(string fault)
    {
        int attempts = 0;
        var logger = new TestProbeLogger();
        using var client = new HttpClient(new Handler(request =>
        {
            attempts++;
            HttpContent content = fault switch
            {
                "disconnect" => new StreamContent(new BrokenStream()),
                "oversized" => new StringContent(new string(' ', 5000) + "\"The probe can test more than 10000 nodes, which is the limit for one run.\""),
                _ => new StringContent("\"error\""),
            };
            if (fault == "charset")
                content.Headers.ContentType!.CharSet = "invalid-charset";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict) { Content = content });
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, logger, new AdvancingClock());
        await Assert.That(await api.StartAsync(default)).IsNull();
        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(logger.Text).Contains("HTTP 409 (Conflict)");
    }

    [Test]
    public async Task InvalidRunCharsetDoesNotEscape()
    {
        using var client = new HttpClient(new Handler(request =>
        {
            var content = new StringContent("{}");
            content.Headers.ContentType!.CharSet = "invalid-charset";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = content });
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger());
        await Assert.That(await api.StartAsync(default)).IsNull();
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            throw new IOException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw new IOException();
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public List<TimeSpan> Delays { get; } = [];
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan amount) => _now += amount;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Delays.Add(dueTime);
            Advance(dueTime);
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : this((request, _) => respond(request)) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}

internal sealed class TestProbeLogger : ILogger
{
    private readonly StringBuilder _text = new();
    public string Text
    {
        get
        {
            lock (_text)
                return _text.ToString();
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_text)
            _text.Append(formatter(state, exception)).Append(exception).AppendLine();
    }
}
