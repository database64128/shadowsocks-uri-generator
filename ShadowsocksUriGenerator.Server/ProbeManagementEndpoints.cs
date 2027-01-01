using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

/// <summary>Lets users manage their probes and read the connectivity of the nodes they can see.</summary>
internal sealed class ProbeManagementEndpoints(
    ProbeDatabase probes,
    ProbeConnectivityDatabase connectivity,
    OwnedResourceDatabase users,
    ManagementCredentials credentials,
    ProbingOptions options)
{
    private const int DefaultHistoryLimit = 200;
    private const int MaxHistoryLimit = 1000;

    public async Task<IResult> ListProbes(HttpContext context)
    {
        if (await AuthenticateAsync(context) is not { } actor || await probes.ListAsync(actor, context.RequestAborted) is not { } list)
            return Results.Unauthorized();
        return Results.Ok(list.Select(x => new ProbeView(
            x.Id, x.Name, x.DownConsecutiveFailures, x.CreatedAt, x.LastRunStartedAt, x.LastRunCompletedAt)).ToArray());
    }

    public async Task<IResult> CreateProbe(HttpContext context, CreateProbeRequest request)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        var (token, hash) = ManagementToken.Generate();
        var (status, id) = await probes.CreateAsync(actor, request.Name,
            request.DownConsecutiveFailures ?? ProbeRecord.DefaultDownConsecutiveFailures, hash, options.MaxProbesPerUser, context.RequestAborted);
        return ToResult(status, () => Results.Created($"/manage/v1/probes/{id}", new CreatedProbeView(id!.Value, token)));
    }

    public async Task<IResult> UpdateProbe(HttpContext context, int probeId, UpdateProbeRequest request)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        if (request is { Name: null, DownConsecutiveFailures: null })
            return Results.BadRequest("Specify a name or a number of consecutive failures.");
        var status = await probes.UpdateAsync(actor, probeId, request.Name, request.DownConsecutiveFailures, context.RequestAborted);
        return ToResult(status, Results.NoContent);
    }

    public async Task<IResult> RotateToken(HttpContext context, int probeId)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        var (token, hash) = ManagementToken.Generate();
        var status = await probes.RotateTokenAsync(actor, probeId, hash, context.RequestAborted);
        return ToResult(status, () => Results.Ok(new ProbeTokenView(token)));
    }

    public async Task<IResult> DeleteProbe(HttpContext context, int probeId)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        return ToResult(await probes.DeleteAsync(actor, probeId, context.RequestAborted), Results.NoContent);
    }

    public async Task<IResult> GetConnectivity(HttpContext context, int? groupId)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        var (authorized, nodes) = await connectivity.GetVisibleAsync(actor, groupId, context.RequestAborted);
        if (!authorized)
            return Results.Unauthorized();
        if (nodes is null)
            return Results.NotFound();
        return Results.Ok(nodes.Select(node => new NodeConnectivityView(node.NodeId, node.Node, node.GroupId, node.Group,
            [.. node.Probes.Select(x => new ProbeConnectivityView(x.ProbeId, x.Probe, x.Status != ProbeNodeStatus.Unprobeable, x.Status switch
            {
                ProbeNodeStatus.Up => "up",
                ProbeNodeStatus.Down => "down",
                _ => null,
            }, x.ConsecutiveFailures, x.LastObservedAt, x.LastSuccessAt, x.TcpOutcome, x.TcpLatencyMs, x.UdpOutcome, x.UdpLatencyMs))])).ToArray());
    }

    public async Task<IResult> GetNodeConnectivity(
        HttpContext context, Guid nodeId, string? from, string? to, int? probeId, long? beforeRunId, int? limit)
    {
        if (await AuthenticateAsync(context) is not { } actor)
            return Results.Unauthorized();
        if (!TrafficRange.TryParseRange(from, to, out var range))
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        if (limit is < 1 or > MaxHistoryLimit)
            return Results.BadRequest($"The limit must be between 1 and {MaxHistoryLimit}.");

        var (authorized, history) = await connectivity.GetHistoryAsync(actor, nodeId, FillHistoryRange(range, DateTimeOffset.UtcNow),
            probeId, beforeRunId, limit ?? DefaultHistoryLimit, context.RequestAborted);
        if (!authorized)
            return Results.Unauthorized();
        if (history is null)
            return Results.NotFound();
        return Results.Ok(new NodeConnectivityHistoryView(history.NodeId, history.Node, history.GroupId, history.Group,
            [.. history.Results.Select(x => new ProbeHistoryView(x.ProbeId, x.Probe, x.StartedAt, x.CompletedAt,
                x.TcpOutcome, x.TcpLatencyMs, x.UdpOutcome, x.UdpLatencyMs))],
            history.NextBeforeRunId));
    }

    /// <summary>Ends an open range after the current second, which may still get results, and starts it 24 hours before its end.</summary>
    internal static TrafficRange FillHistoryRange(TrafficRange range, DateTimeOffset now)
    {
        // An offset can keep a valid instant from being moved by a day, so calculate in UTC.
        var end = range.ToExclusive?.ToUniversalTime() ?? DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() + 1);
        var start = range.From?.ToUniversalTime() ?? (end.Ticks > TimeSpan.TicksPerDay ? end.AddDays(-1) : DateTimeOffset.MinValue);
        return new(start, end);
    }

    private async Task<ManagementActor?> AuthenticateAsync(HttpContext context) =>
        await credentials.AuthenticateAsync(context, users) is { } user ? new(user.Id, credentials.GetTokenHash(context)!) : null;

    private IResult ToResult(ProbeMutationStatus status, Func<IResult> success) => status switch
    {
        ProbeMutationStatus.Success => success(),
        ProbeMutationStatus.InvalidName => Results.BadRequest("Invalid probe name."),
        ProbeMutationStatus.InvalidThreshold => Results.BadRequest(
            $"The number of consecutive failures must be between 1 and {ProbeRecord.MaxDownConsecutiveFailures}."),
        ProbeMutationStatus.Unauthorized or ProbeMutationStatus.UserNotFound => Results.Unauthorized(),
        ProbeMutationStatus.ProbeNotFound => Results.NotFound(),
        ProbeMutationStatus.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        ProbeMutationStatus.ReferencedByTagRule => Results.Conflict("The probe is referenced by a tag rule."),
        ProbeMutationStatus.DuplicateName => Results.Conflict("A probe with that name already exists."),
        ProbeMutationStatus.LimitReached => Results.Conflict($"Each user can own at most {options.MaxProbesPerUser} probes."),
        _ => throw new InvalidOperationException($"Unexpected probe management result: {status}."),
    };
}
