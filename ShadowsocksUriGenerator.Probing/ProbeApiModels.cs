using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Probing;

internal enum ProbeOutcome
{
    Success = 0,
    Timeout = 1,
    ConnectFailed = 2,
    InvalidResponse = 3,
    LocalError = 4,
    Unsupported = 5,
}

internal sealed record ProbeRunRequest(string Name, bool Ipv4, bool Ipv6);
internal sealed record ProbeRun(long RunId, ProbeTarget[] Targets);

internal sealed record ProbeTarget(
    Guid NodeId,
    long EndpointVersion,
    string CredentialHash,
    string Host,
    int Port,
    bool TcpFastOpen,
    string Method,
    string Password,
    string[] IdentityPsks)
{
    public override string ToString() => NodeId.ToString();
}

internal sealed record ProbeResults(ProbeResult[] Results);

internal sealed record ProbeResult(
    Guid NodeId,
    long EndpointVersion,
    string CredentialHash,
    ProbeOutcome TcpOutcome,
    int? TcpLatencyMs,
    ProbeOutcome UdpOutcome,
    int? UdpLatencyMs);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ProbeRunRequest))]
[JsonSerializable(typeof(ProbeRun))]
[JsonSerializable(typeof(ProbeResults))]
[JsonSerializable(typeof(string))]
internal sealed partial class ProbeJsonContext : JsonSerializerContext;
