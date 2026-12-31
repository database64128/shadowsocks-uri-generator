using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Probing;

internal sealed class ProbeService(ProbeOptions[] probes, ILogger<ProbeService> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(probes.Select(probe => ScheduleAsync(probe, stoppingToken)));

    private async Task ScheduleAsync(ProbeOptions options, CancellationToken cancellationToken)
    {
        using var client = ProbeApiClient.CreateClient(options.APIBaseUrl);
        var runner = new ProbeRunner(options, client, logger);
        await DelayAsync(Jitter(options.Jitter), cancellationToken);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var period = NextDelay(options, TimeSpan.Zero);
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                await runner.RunAsync(cancellationToken, ProbeApiClient.Deadline(DateTimeOffset.UtcNow, period));
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError("Probe {Name} could not finish its run ({Type}).", options.Name, ex.GetType().Name);
            }
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            await DelayAsync(elapsed < period ? period - elapsed : NextDelay(options, elapsed - period), cancellationToken);
        }
    }

    internal static TimeSpan NextDelay(ProbeOptions options, TimeSpan elapsed)
    {
        // Advance past missed slots without queuing a second run.
        TimeSpan remaining = options.Interval - elapsed;
        while (true)
        {
            var jitter = Jitter(options.Jitter);
            if (remaining > TimeSpan.MaxValue - jitter)
                return TimeSpan.MaxValue;
            remaining += jitter;
            if (remaining > TimeSpan.Zero)
                return remaining;
            remaining += options.Interval;
        }
    }

    private static TimeSpan Jitter(TimeSpan maximum) => TimeSpan.FromTicks(Random.Shared.NextInt64(maximum.Ticks));

    private static async Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        // Task.Delay has a platform timer limit even for valid, long TimeSpans.
        var day = TimeSpan.FromDays(1);
        while (delay > day)
        {
            await Task.Delay(day, cancellationToken);
            delay -= day;
        }
        await Task.Delay(delay, cancellationToken);
    }
}

internal sealed class ProbeRunner(ProbeOptions options, HttpClient client, ILogger logger)
{
    private readonly ProbeApiClient _api = new(options, client, logger);
    private readonly NodeProbe _probe = new(options, logger);

    public async Task RunAsync(CancellationToken cancellationToken, DateTimeOffset? deadline = null)
    {
        deadline ??= ProbeApiClient.Deadline(DateTimeOffset.UtcNow, options.Interval);
        var run = await _api.StartAsync(cancellationToken, deadline);
        if (run is null)
            return;

        _probe.BeginRun();
        var results = new ProbeResult[run.Targets.Length];
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.Concurrency, CancellationToken = cancellationToken };
        await Parallel.ForAsync(0, results.Length, parallel, async (index, token) =>
        {
            results[index] = await _probe.TestAsync(run.Targets[index], token);
        });

        cancellationToken.ThrowIfCancellationRequested();
        if (await _api.CompleteAsync(run.RunId, results, cancellationToken, deadline))
            logger.LogInformation("Probe {Name} completed run {RunId} with {Count} results.", options.Name, run.RunId, results.Length);
    }
}
