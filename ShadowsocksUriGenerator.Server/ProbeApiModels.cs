using ShadowsocksUriGenerator.Storage;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Server;

// The server omits default values from JSON, so members whose 0, false, or null is meaningful opt out of that.
// Required members keep a request that omits them from being read as 0, which would mean success.

internal sealed record ProbeRunRequest
{
    public required string? Name { get; init; }
    public required bool Ipv4 { get; init; }
    public required bool Ipv6 { get; init; }
}

internal sealed record ProbeRunResponse(Guid RunId, IReadOnlyList<ProbeTargetResponse> Targets);

internal sealed record ProbeTargetResponse(
    Guid NodeId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long EndpointVersion,
    string CredentialHash,
    string Host,
    int Port,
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastRunStartedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastRunCompletedAt);

internal sealed record NodeConnectivityView(Guid NodeId, string Node, int GroupId, string Group, ProbeConnectivityView[] Probes);

internal sealed record ProbeConnectivityView(
    int ProbeId,
    string Probe,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool Probeable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int ConsecutiveFailures,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastObservedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? LastSuccessAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ProbeOutcome? TcpOutcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? TcpLatencyMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ProbeOutcome? UdpOutcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? UdpLatencyMs);

internal sealed record NodeConnectivityHistoryView(
    Guid NodeId,
    string Node,
    int GroupId,
    string Group,
    ProbeHistoryView[] Results,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? NextBeforeRunId);

internal sealed record ProbeHistoryView(
    int ProbeId,
    string Probe,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ProbeOutcome TcpOutcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? TcpLatencyMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ProbeOutcome UdpOutcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? UdpLatencyMs);
