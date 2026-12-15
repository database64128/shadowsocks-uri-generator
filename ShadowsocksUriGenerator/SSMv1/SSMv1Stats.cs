namespace ShadowsocksUriGenerator.SSMv1;

/// <summary>
/// Traffic stats.
/// </summary>
public class SSMv1StatsBase
{
    /// <summary>
    /// Gets or sets the number of UDP packets transferred from server to client.
    /// </summary>
    public long DownlinkPackets
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the number of TCP and UDP payload bytes transferred from server to client.
    /// </summary>
    public long DownlinkBytes
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the number of UDP packets transferred from client to server.
    /// </summary>
    public long UplinkPackets
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the number of TCP and UDP payload bytes transferred from client to server.
    /// </summary>
    public long UplinkBytes
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the number of TCP sessions.
    /// </summary>
    public long TcpSessions
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the number of UDP sessions.
    /// </summary>
    public long UdpSessions
    {
        get;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }

    /// <summary>
    /// Resets the stats to zero.
    /// </summary>
    public void Clear()
    {
        DownlinkPackets = 0L;
        DownlinkBytes = 0L;
        UplinkPackets = 0L;
        UplinkBytes = 0L;
        TcpSessions = 0L;
        UdpSessions = 0L;
    }
}

/// <summary>
/// Traffic stats response.
/// </summary>
public class SSMv1Stats : SSMv1StatsBase
{
    /// <summary>
    /// Per-user traffic stats.
    /// </summary>
    public SSMv1UserStats[] Users { get; set; } = [];
}
