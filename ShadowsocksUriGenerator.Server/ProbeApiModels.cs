using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Server;

// Required members keep a request that omits them from being read as 0, which would mean success.

internal sealed record ProbeRunRequest
{
    public required string? Name { get; init; }
    public required bool Ipv4 { get; init; }
    public required bool Ipv6 { get; init; }
}

internal sealed record ProbeRunResponse(long RunId, IReadOnlyList<ProbeTargetResponse> Targets);

internal sealed record ProbeTargetResponse(
    Guid NodeId,
    long EndpointVersion,
    string CredentialHash,
    string Host,
    int Port,
    bool TcpFastOpen,
    string Method,
    string Password,
    IReadOnlyList<string> IdentityPsks);

internal sealed record ProbeResultsRequest
{
    public required IReadOnlyList<ProbeResultRequest?>? Results { get; init; }
}

internal sealed record ProbeResultRequest
{
    public required Guid NodeId { get; init; }
    public required long EndpointVersion { get; init; }
    public required string? CredentialHash { get; init; }
    public required ProbeOutcome TcpOutcome { get; init; }
    public int? TcpLatencyMs { get; init; }
    public required ProbeOutcome UdpOutcome { get; init; }
    public int? UdpLatencyMs { get; init; }
}

internal sealed record CreateProbeRequest(string? Name, int? DownConsecutiveFailures);
internal sealed record UpdateProbeRequest(string? Name, int? DownConsecutiveFailures);
internal sealed record CreatedProbeView(int Id, string Token);
internal sealed record ProbeTokenView(string Token);
internal sealed record ProbeView(
    int Id,
    string Name,
    int DownConsecutiveFailures,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastRunStartedAt,
    DateTimeOffset? LastRunCompletedAt);

internal sealed record NodeConnectivityView(Guid NodeId, string Node, int GroupId, string Group, ProbeConnectivityView[] Probes);

internal sealed record ProbeConnectivityView(
    int ProbeId,
    string Probe,
    bool Probeable,
    string? Status,
    int ConsecutiveFailures,
    DateTimeOffset? LastObservedAt,
    DateTimeOffset? LastSuccessAt,
    ProbeOutcome? TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome? UdpOutcome,
    int? UdpLatencyMs);

internal sealed record NodeConnectivityHistoryView(
    Guid NodeId,
    string Node,
    int GroupId,
    string Group,
    ProbeHistoryView[] Results,
    long? NextBeforeRunId);

internal sealed record ProbeHistoryView(
    int ProbeId,
    string Probe,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    ProbeOutcome TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome UdpOutcome,
    int? UdpLatencyMs);
