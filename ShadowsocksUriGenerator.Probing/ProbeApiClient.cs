using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Probing;

internal sealed class ProbeApiClient(ProbeOptions options, HttpClient client, ILogger logger, TimeProvider? timeProvider = null)
{
    private const string Runs = "probe/v1/runs";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly ProbeJsonContext Json = ProbeJsonContext.Default;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _retryAfter;

    public static HttpClient CreateClient(ApiEndpoint endpoint) =>
        new(CreateHandler(endpoint)) { BaseAddress = endpoint.BaseAddress, Timeout = RequestTimeout };

    internal static SocketsHttpHandler CreateHandler(ApiEndpoint endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = endpoint.BaseAddress.Scheme == Uri.UriSchemeHttps && !endpoint.BaseAddress.IsLoopback,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (endpoint.Socket is { } address)
        {
            handler.ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(address, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    internal static DateTimeOffset Deadline(DateTimeOffset now, TimeSpan interval) =>
        interval >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + interval;

    public async Task<ProbeRun?> StartAsync(CancellationToken cancellationToken, DateTimeOffset? deadline = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        if (now < _retryAfter)
        {
            logger.LogWarning("Probe {Name} is skipping this run due to Retry-After until {Until}.", options.Name, _retryAfter);
            return null;
        }
        var body = new ProbeRunRequest(options.Name, options.IPv4, options.IPv6);
        using var response = await SendAsync(HttpMethod.Post, Runs, JsonSerializer.SerializeToUtf8Bytes(body, Json.ProbeRunRequest),
            HttpStatusCode.Created, deadline ?? Deadline(now, options.Interval), cancellationToken);
        if (response is null)
            return null;
        try
        {
            if (await response.Content.ReadFromJsonAsync(Json.ProbeRun, cancellationToken) is { RunId: > 0, Targets.Length: <= 10_000 } run &&
                run.Targets.All(x => x is not null))
                return run;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // The response contains credentials. Do not log it or the parser exception.
        }
        logger.LogError("Probe {Name} received an invalid run.", options.Name);
        return null;
    }

    public async Task<bool> CompleteAsync(long runId, ProbeResult[] results, CancellationToken cancellationToken, DateTimeOffset? deadline = null)
    {
        // The first accepted PUT completes the run. Reuse exactly the same body on every attempt.
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new ProbeResults(results), Json.ProbeResults);
        using var response = await SendAsync(HttpMethod.Put, $"{Runs}/{runId}/results", body, HttpStatusCode.NoContent,
            deadline ?? Deadline(_clock.GetUtcNow(), options.Interval), cancellationToken);
        return response is not null;
    }

    internal TimeSpan AttemptTimeout(DateTimeOffset deadline, bool firstPut)
    {
        // Give the first submission a full request timeout even if probing used up its slot.
        var remaining = deadline - _clock.GetUtcNow();
        if (firstPut || remaining >= RequestTimeout)
            return RequestTimeout;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, byte[] body, HttpStatusCode success,
        DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        double backoff = 1;
        bool firstPut = method == HttpMethod.Put;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var timeout = AttemptTimeout(deadline, firstPut);
            if (timeout == TimeSpan.Zero)
                break;
            using var request = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.APIToken);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(timeout);
            firstPut = false;
            HttpResponseMessage? response = null;
            try
            {
                // Inspect the status before reading anything. A broken error body must not turn a 409 into a retry.
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token);
                if (response.StatusCode == success)
                {
                    await response.Content.LoadIntoBufferAsync(attempt.Token);
                    return response;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
            {
                response?.Dispose();
                response = null;
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning("Probe {Name} {Method} {Path} failed ({Type}).", options.Name, method, path, ex.GetType().Name);
            }

            var delay = TimeSpan.FromSeconds(Math.Min(60, backoff * (1 + Random.Shared.NextDouble() / 4)));
            backoff = Math.Min(60, backoff * 2);
            if (response is not null)
            {
                using (response)
                {
                    var status = response.StatusCode;
                    if (status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout) && (int)status < 500)
                    {
                        string reason = method == HttpMethod.Post && status == HttpStatusCode.Conflict
                            ? await ReadConflictAsync(response.Content, attempt.Token, cancellationToken) : status.ToString();
                        logger.LogError("Probe {Name} {Method} {Path} failed with HTTP {Status} ({Reason}).",
                            options.Name, method, path, (int)status, reason);
                        return null;
                    }

                    // An explicit server cooldown may outlive this slot, but cannot silence the probe indefinitely.
                    var retry = response.Headers.RetryAfter;
                    var now = _clock.GetUtcNow();
                    if ((retry?.Delta ?? retry?.Date - now) is { } wait && wait > TimeSpan.Zero)
                    {
                        wait = wait > TimeSpan.FromMinutes(15) ? TimeSpan.FromMinutes(15) : wait;
                        _retryAfter = Deadline(now, wait);
                        if (wait > delay)
                            delay = wait;
                    }
                    logger.LogWarning("Probe {Name} {Method} {Path} returned HTTP {Status}.", options.Name, method, path, (int)status);
                }
            }
            if (delay >= deadline - _clock.GetUtcNow())
                break;
            await Task.Delay(delay, _clock, cancellationToken);
        } while (_clock.GetUtcNow() < deadline);

        logger.LogError("Probe {Name} abandoned {Method} {Path} before the next run.", options.Name, method, path);
        return null;
    }

    private static async Task<string> ReadConflictAsync(HttpContent content, CancellationToken timeout, CancellationToken cancellationToken)
    {
        // Only these two UTF-8 messages are safe to log. A proxy might return arbitrary content.
        const int limit = 4096;
        try
        {
            if (content.Headers.ContentLength > limit || content.Headers.ContentType?.CharSet is { } charset &&
                !charset.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase))
                return "Conflict";
            var stream = await content.ReadAsStreamAsync(timeout);
            byte[] buffer = new byte[limit];
            int length = await stream.ReadAtLeastAsync(buffer, limit, throwOnEndOfStream: false, timeout);
            if (length < limit && JsonSerializer.Deserialize(buffer.AsSpan(0, length), Json.String) is { } reason && reason is
                "The probe name does not match the token. If the probe was renamed on the server, update the probe's configuration." or
                "The probe can test more than 10000 nodes, which is the limit for one run.")
                return reason;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The status is definitive even when the body is truncated or unreadable.
        }
        return "Conflict";
    }
}
