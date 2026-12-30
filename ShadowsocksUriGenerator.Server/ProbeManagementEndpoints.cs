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
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        var list = await probes.ListAsync(user.Id, context.RequestAborted);
        return Results.Ok(list.Select(x => new ProbeView(
            x.Id, x.Name, x.DownConsecutiveFailures, x.CreatedAt, x.LastRunStartedAt, x.LastRunCompletedAt)).ToArray());
    }

    public async Task<IResult> CreateProbe(HttpContext context, CreateProbeRequest request)
    {
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        var (token, hash) = ManagementToken.Generate();
        var (status, id) = await probes.CreateAsync(user.Id, request.Name,
            request.DownConsecutiveFailures ?? ProbeRecord.DefaultDownConsecutiveFailures, hash, options.MaxProbesPerUser, context.RequestAborted);
        return ToResult(status, () => Results.Created($"/manage/v1/probes/{id}", new CreatedProbeView(id!.Value, token)));
    }

    public async Task<IResult> UpdateProbe(HttpContext context, int probeId, UpdateProbeRequest request)
    {
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        if (request is { Name: null, DownConsecutiveFailures: null })
            return Results.BadRequest("Specify a name or a number of consecutive failures.");
        var status = await probes.UpdateAsync(user.Id, probeId, request.Name, request.DownConsecutiveFailures, context.RequestAborted);
        return ToResult(status, Results.NoContent);
    }

    public async Task<IResult> RotateToken(HttpContext context, int probeId)
    {
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        var (token, hash) = ManagementToken.Generate();
        var status = await probes.RotateTokenAsync(user.Id, probeId, hash, context.RequestAborted);
        return ToResult(status, () => Results.Ok(new ProbeTokenView(token)));
    }

    public async Task<IResult> DeleteProbe(HttpContext context, int probeId)
    {
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        return ToResult(await probes.DeleteAsync(user.Id, probeId, context.RequestAborted), Results.NoContent);
    }

    public async Task<IResult> GetConnectivity(HttpContext context, int? groupId)
    {
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        var nodes = await connectivity.GetVisibleAsync(user.Id, groupId, context.RequestAborted);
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
        if (await credentials.AuthenticateAsync(context, users) is not { } user)
            return Results.Unauthorized();
        if (!TrafficRange.TryParseRange(from, to, out var range))
            return Results.BadRequest("Invalid time range. Use yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss; the end instant is exclusive.");
        if (limit is < 1 or > MaxHistoryLimit)
            return Results.BadRequest($"The limit must be between 1 and {MaxHistoryLimit}.");
        if (range.From is null)
        {
            var end = range.ToExclusive ?? DateTimeOffset.UtcNow;
            range = range with { From = end.UtcTicks > TimeSpan.TicksPerDay ? end.AddDays(-1) : DateTimeOffset.MinValue };
        }

        var history = await connectivity.GetHistoryAsync(user.Id, nodeId, range, probeId, beforeRunId, limit ?? DefaultHistoryLimit, context.RequestAborted);
        if (history is null)
            return Results.NotFound();
        return Results.Ok(new NodeConnectivityHistoryView(history.NodeId, history.Node, history.GroupId, history.Group,
            [.. history.Results.Select(x => new ProbeHistoryView(x.ProbeId, x.Probe, x.StartedAt, x.CompletedAt,
                x.TcpOutcome, x.TcpLatencyMs, x.UdpOutcome, x.UdpLatencyMs))],
            history.NextBeforeRunId));
    }

    private IResult ToResult(ProbeMutationStatus status, Func<IResult> success) => status switch
    {
        ProbeMutationStatus.Success => success(),
        ProbeMutationStatus.InvalidName => Results.BadRequest("Invalid probe name."),
        ProbeMutationStatus.InvalidThreshold => Results.BadRequest(
            $"The number of consecutive failures must be between 1 and {ProbeRecord.MaxDownConsecutiveFailures}."),
        ProbeMutationStatus.UserNotFound => Results.Unauthorized(),
        ProbeMutationStatus.ProbeNotFound => Results.NotFound(),
        ProbeMutationStatus.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        ProbeMutationStatus.DuplicateName => Results.Conflict("A probe with that name already exists."),
        ProbeMutationStatus.LimitReached => Results.Conflict($"Each user can own at most {options.MaxProbesPerUser} probes."),
        _ => throw new InvalidOperationException($"Unexpected probe management result: {status}."),
    };
}
