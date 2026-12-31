using Microsoft.Extensions.Logging;
using ShadowsocksUriGenerator.Probing;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeApiClientTests
{
    private static readonly ProbeOptions Options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings());

    [Test]
    public async Task RequestsKeepZeroFalseAndTheWholeRunOnRetry()
    {
        var requests = new List<(HttpMethod Method, string Path, string Body)>();
        var clock = Stopwatch.StartNew();
        using var client = new HttpClient(new Handler(async request =>
        {
            await Assert.That(request.Headers.Authorization?.Scheme).IsEqualTo("Bearer");
            await Assert.That(request.Headers.Authorization?.Parameter == Options.APIToken).IsTrue();
            await Assert.That(request.Headers.Any(x => x.Key == "Forwarded" || x.Key.StartsWith("X-Forwarded-"))).IsFalse();
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, await request.Content!.ReadAsStringAsync()));
            if (requests.Count is 1 or 3)
            {
                clock.Restart();
                return new(requests.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable)
                {
                    Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2)) },
                };
            }
            await Assert.That(clock.Elapsed.TotalSeconds >= 1.9).IsTrue();
            return requests.Count == 2
                ? new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId = 42, targets = Array.Empty<object>() }) }
                : new(HttpStatusCode.NoContent);
        }))
        { BaseAddress = Options.APIBaseUrl.BaseAddress };
        var api = new ProbeApiClient(Options, client, new TestProbeLogger());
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

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}

internal sealed class TestProbeLogger : ILogger
{
    public string Text { get; private set; } = "";
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Text += formatter(state, exception) + exception + Environment.NewLine;
}
