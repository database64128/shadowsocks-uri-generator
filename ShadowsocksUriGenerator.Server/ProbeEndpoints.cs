using Microsoft.AspNetCore.Http.Features;
using ShadowsocksUriGenerator.Storage;
using System.Globalization;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Hands out runs to probes and accepts their results.</summary>
internal sealed class ProbeEndpoints(ProbeRunDatabase database, ProbeCredentials credentials, ILogger<ProbeEndpoints> logger)
{
    private const int MaxRunRequestBytes = 4 * 1024;
    private const int MaxResultsRequestBytes = 4 * 1024 * 1024;

    public async Task<IResult> StartRun(HttpContext context)
    {
        if (await credentials.AuthenticateAsync(context) is not var (_, tokenHash))
            return Results.Unauthorized();
        if (await ReadBodyAsync<ProbeRunRequest>(context, MaxRunRequestBytes) is not { Name: { } name } request || !request.Ipv4 && !request.Ipv6)
            return Results.BadRequest("A probe name and at least one available address family are required.");

        var run = await database.StartAsync(tokenHash, name, request.Ipv4, request.Ipv6, context.RequestAborted);
        switch (run.Status)
        {
            case ProbeRunStatus.Success:
                return Results.Json(new ProbeRunResponse(run.RunId, [.. run.Targets!.Select(x => new ProbeTargetResponse(
                    x.NodeUuid, x.EndpointVersion, x.CredentialHash, x.Host, x.Port, x.TcpFastOpen, x.Method, x.Password, x.IdentityPsks))]),
                    statusCode: StatusCodes.Status201Created);
            case ProbeRunStatus.InvalidToken:
                return Results.Unauthorized();
            case ProbeRunStatus.NameMismatch:
                return Results.Conflict("The probe name does not match the token. If the probe was renamed on the server, update the probe's configuration.");
            case ProbeRunStatus.TooManyTargets:
                return Results.Conflict($"The probe can test more than {ProbeRunDatabase.MaxTargetsPerRun} nodes, which is the limit for one run.");
            case ProbeRunStatus.RateLimited:
                context.Response.Headers.RetryAfter = Math.Ceiling(run.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            default:
                throw new InvalidOperationException($"Unexpected probe run result: {run.Status}.");
        }
    }

    public async Task<IResult> CompleteRun(HttpContext context, long runId)
    {
        if (await credentials.AuthenticateAsync(context) is not var (probe, tokenHash))
            return Results.Unauthorized();
        if (runId <= 0)
            return Results.BadRequest("The run ID must be a positive integer.");
        if (await ReadBodyAsync<ProbeResultsRequest>(context, MaxResultsRequestBytes) is not { Results: { Count: <= ProbeRunDatabase.MaxTargetsPerRun } results }
            || !results.All(IsValid) || results.DistinctBy(x => x!.NodeId).Count() != results.Count)
            return Results.BadRequest("Each node needs exactly one entry with valid outcomes, and a latency exactly for each success.");

        var (status, discarded) = await database.CompleteAsync(tokenHash, runId, [.. results.Select(x => new ProbeReport(
            x!.NodeId, x.EndpointVersion, x.CredentialHash!, x.TcpOutcome, x.TcpLatencyMs, x.UdpOutcome, x.UdpLatencyMs))], context.RequestAborted);
        if (discarded != 0)
            logger.LogInformation("Discarded {Count} outdated or ineligible result(s) from probe ID {ProbeId}.", discarded, probe.Id);
        return status switch
        {
            ProbeRunStatus.Success => Results.NoContent(),
            ProbeRunStatus.InvalidToken => Results.Unauthorized(),
            ProbeRunStatus.RunNotFound => Results.NotFound(),
            ProbeRunStatus.Superseded => Results.Conflict("The probe has started a newer run."),
            _ => throw new InvalidOperationException($"Unexpected probe run result: {status}."),
        };
    }

    // Read the body only after authentication, and report every kind of invalid body, including an oversized one, as 400.
    private static async Task<T?> ReadBodyAsync<T>(HttpContext context, long maxBytes) where T : class
    {
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = maxBytes;
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
        }
        // InvalidOperationException reports a content type other than JSON.
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsValid(ProbeResultRequest? result) =>
        result is { EndpointVersion: >= 0, CredentialHash: { Length: 64 } hash }
        && result.NodeId != Guid.Empty && hash.All(char.IsAsciiHexDigitLower)
        && IsValid(result.TcpOutcome, result.TcpLatencyMs) && IsValid(result.UdpOutcome, result.UdpLatencyMs);

    private static bool IsValid(ProbeOutcome outcome, int? latencyMs) =>
        outcome == ProbeOutcome.Success ? latencyMs >= 0 : Enum.IsDefined(outcome) && latencyMs is null;
}
