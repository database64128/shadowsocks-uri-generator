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
    private static readonly ProbeJsonContext Json = ProbeJsonContext.Default;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private DateTimeOffset _retryAfter;

    public static HttpClient CreateClient(ApiEndpoint endpoint)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = endpoint.BaseAddress.Scheme == Uri.UriSchemeHttps,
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
        return new HttpClient(handler) { BaseAddress = endpoint.BaseAddress, Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<ProbeRun?> StartAsync(CancellationToken cancellationToken)
    {
        if (_clock.GetUtcNow() < _retryAfter)
            return null;
        var body = new ProbeRunRequest(options.Name, options.IPv4, options.IPv6);
        using var response = await SendAsync(HttpMethod.Post, Runs, JsonSerializer.SerializeToUtf8Bytes(body, Json.ProbeRunRequest),
            HttpStatusCode.Created, cancellationToken);
        if (response is null)
            return null;
        try
        {
            if (await response.Content.ReadFromJsonAsync(Json.ProbeRun, cancellationToken) is { RunId: > 0, Targets.Length: <= 10_000 } run &&
                run.Targets.All(x => x is not null))
                return run;
        }
        catch (JsonException)
        {
            // The response contains credentials. Do not log it or the parser exception.
        }
        logger.LogError("Probe {Name} received an invalid run.", options.Name);
        return null;
    }

    public async Task<bool> CompleteAsync(long runId, ProbeResult[] results, CancellationToken cancellationToken)
    {
        // The first accepted PUT completes the run. Reuse exactly the same body on every attempt.
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(new ProbeResults(results), Json.ProbeResults);
        using var response = await SendAsync(HttpMethod.Put, $"{Runs}/{runId}/results", body, HttpStatusCode.NoContent, cancellationToken);
        return response is not null;
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, byte[] body, HttpStatusCode success, CancellationToken cancellationToken)
    {
        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(method, path) { Content = new ByteArrayContent(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.APIToken);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            var delay = TimeSpan.FromSeconds(1 << attempt);
            try
            {
                var response = await client.SendAsync(request, cancellationToken);
                if (response.StatusCode == success)
                    return response;
                using (response)
                {
                    var status = response.StatusCode;
                    if (status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout) && (int)status < 500)
                    {
                        string reason = method == HttpMethod.Post && status == HttpStatusCode.Conflict
                            ? await ReadConflictAsync(response, cancellationToken) : status.ToString();
                        logger.LogError("Probe {Name} {Method} {Path} failed with HTTP {Status} ({Reason}).",
                            options.Name, method, path, (int)status, reason);
                        return null;
                    }
                    var retry = response.Headers.RetryAfter;
                    var now = _clock.GetUtcNow();
                    if ((retry?.Delta ?? retry?.Date - now) is { } wait && wait > delay)
                    {
                        delay = wait;
                        _retryAfter = now + wait;
                    }
                    logger.LogWarning("Probe {Name} {Method} {Path} returned HTTP {Status}.", options.Name, method, path, (int)status);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException)
            {
                logger.LogWarning("Probe {Name} {Method} {Path} failed ({Type}).", options.Name, method, path, ex.GetType().Name);
            }
            if (attempt == 3 || delay > TimeSpan.FromMinutes(1))
            {
                logger.LogError("Probe {Name} abandoned {Method} {Path}.", options.Name, method, path);
                return null;
            }
            await Task.Delay(delay, _clock, cancellationToken);
        }
    }

    private static async Task<string> ReadConflictAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        // Only these two messages are safe to log. A proxy might return arbitrary content.
        try
        {
            if (await response.Content.ReadFromJsonAsync(Json.String, cancellationToken) is { } reason && reason is
                "The probe name does not match the token. If the probe was renamed on the server, update the probe's configuration." or
                "The probe can test more than 10000 nodes, which is the limit for one run.")
                return reason;
        }
        catch (JsonException)
        {
        }
        return "Conflict";
    }
}
