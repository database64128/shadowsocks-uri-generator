namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes the outcome of one TCP or UDP connectivity test. The numeric values are stored and used by the probe API.</summary>
public enum ProbeOutcome
{
    /// <summary>A valid response was received.</summary>
    Success = 0,

    /// <summary>No valid response was received in time.</summary>
    Timeout = 1,

    /// <summary>The node could not be reached.</summary>
    ConnectFailed = 2,

    /// <summary>The node returned an invalid response.</summary>
    InvalidResponse = 3,

    /// <summary>The probe host failed to run the test.</summary>
    LocalError = 4,

    /// <summary>The probe does not support the node's configuration.</summary>
    Unsupported = 5,
}

/// <summary>Represents a connectivity probe, which tests nodes with its owner's credentials.</summary>
public sealed class ProbeRecord
{
    /// <summary>The default number of consecutive failures after which a node is down.</summary>
    public const int DefaultDownConsecutiveFailures = 3;

    /// <summary>The highest allowed number of consecutive failures after which a node is down.</summary>
    public const int MaxDownConsecutiveFailures = 100;

    /// <summary>Gets or sets the numeric primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the numeric ID of the user who owns this probe.</summary>
    public int OwnerUserId { get; set; }

    /// <summary>Gets or sets the unique probe name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the canonical lowercase SHA-256 hex hash of the probe token.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>Gets or sets the number of consecutive failures after which a node is down.</summary>
    public int DownConsecutiveFailures { get; set; } = DefaultDownConsecutiveFailures;

    /// <summary>Gets or sets when the probe was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Represents one round of node tests started by a probe.</summary>
public sealed class ProbeRunRecord
{
    /// <summary>Gets or sets the internal ID used for ordering and paging. SQLite may reuse the highest ID after its row is deleted.</summary>
    public long Id { get; set; }

    /// <summary>Gets or sets the UUID that identifies this run in the probe API.</summary>
    public Guid RunUuid { get; set; }

    /// <summary>Gets or sets the numeric probe ID.</summary>
    public int ProbeId { get; set; }

    /// <summary>Gets or sets when the run was started, in UTC.</summary>
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Gets or sets when the results were accepted, in UTC. Null until then.</summary>
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Gets or sets whether the probe reported IPv4 availability.</summary>
    public bool IPv4 { get; set; }

    /// <summary>Gets or sets whether the probe reported IPv6 availability.</summary>
    public bool IPv6 { get; set; }

    /// <summary>Gets or sets whether a newer run replaced this unfinished one. This outlives the newer run.</summary>
    public bool Superseded { get; set; }
}

/// <summary>Stores the result of testing one node in a run.</summary>
public sealed class ProbeResultRecord
{
    /// <summary>Gets or sets the internal run ID. Part of the composite primary key.</summary>
    public long RunId { get; set; }

    /// <summary>Gets or sets the numeric node ID. Part of the composite primary key.</summary>
    public int NodeId { get; set; }

    /// <summary>Gets or sets the TCP outcome.</summary>
    public ProbeOutcome TcpOutcome { get; set; }

    /// <summary>Gets or sets the TCP latency in milliseconds. Set only on success.</summary>
    public int? TcpLatencyMs { get; set; }

    /// <summary>Gets or sets the UDP outcome.</summary>
    public ProbeOutcome UdpOutcome { get; set; }

    /// <summary>Gets or sets the UDP latency in milliseconds. Set only on success.</summary>
    public int? UdpLatencyMs { get; set; }
}

/// <summary>Stores what a probe last observed about a node with one particular connection configuration.</summary>
public sealed class ProbeNodeStateRecord
{
    /// <summary>Gets or sets the numeric probe ID. Part of the composite primary key.</summary>
    public int ProbeId { get; set; }

    /// <summary>Gets or sets the numeric node ID. Part of the composite primary key.</summary>
    public int NodeId { get; set; }

    /// <summary>Gets or sets the node's endpoint version that this state applies to.</summary>
    public long EndpointVersion { get; set; }

    /// <summary>Gets or sets the fingerprint of the probe owner's credential that this state applies to.</summary>
    public string CredentialHash { get; set; } = "";

    /// <summary>Gets or sets the number of failures since the last success.</summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>Gets or sets when the last result was accepted, in UTC.</summary>
    public DateTimeOffset LastObservedAt { get; set; }

    /// <summary>Gets or sets when both TCP and UDP last succeeded, in UTC.</summary>
    public DateTimeOffset? LastSuccessAt { get; set; }

    /// <summary>Gets or sets the last TCP outcome.</summary>
    public ProbeOutcome LastTcpOutcome { get; set; }

    /// <summary>Gets or sets the last TCP latency in milliseconds. Set only on success.</summary>
    public int? LastTcpLatencyMs { get; set; }

    /// <summary>Gets or sets the last UDP outcome.</summary>
    public ProbeOutcome LastUdpOutcome { get; set; }

    /// <summary>Gets or sets the last UDP latency in milliseconds. Set only on success.</summary>
    public int? LastUdpLatencyMs { get; set; }

    /// <summary>
    /// Applies a result. A changed endpoint or credential first resets the whole state, even if the result is neutral.
    /// <see cref="ProbeOutcome.LocalError"/> and <see cref="ProbeOutcome.Unsupported"/> say nothing about the node, so either of
    /// them leaves the failure count alone. Otherwise, only success over both TCP and UDP counts as success.
    /// </summary>
    internal void Observe(ProbeReport report, DateTimeOffset observedAt)
    {
        if (EndpointVersion != report.EndpointVersion || CredentialHash != report.CredentialHash)
        {
            EndpointVersion = report.EndpointVersion;
            CredentialHash = report.CredentialHash;
            ConsecutiveFailures = 0;
            LastSuccessAt = null;
        }

        LastObservedAt = observedAt;
        LastTcpOutcome = report.TcpOutcome;
        LastTcpLatencyMs = report.TcpLatencyMs;
        LastUdpOutcome = report.UdpOutcome;
        LastUdpLatencyMs = report.UdpLatencyMs;
        if (IsNeutral(report.TcpOutcome) || IsNeutral(report.UdpOutcome))
            return;
        if (report is { TcpOutcome: ProbeOutcome.Success, UdpOutcome: ProbeOutcome.Success })
        {
            ConsecutiveFailures = 0;
            LastSuccessAt = observedAt;
        }
        else if (ConsecutiveFailures < int.MaxValue)
            ConsecutiveFailures++;
    }

    private static bool IsNeutral(ProbeOutcome outcome) => outcome is ProbeOutcome.LocalError or ProbeOutcome.Unsupported;
}
