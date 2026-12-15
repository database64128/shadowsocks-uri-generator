namespace ShadowsocksUriGenerator.Outline;

/// <summary>Credentials for connecting to an Outline server management API.</summary>
/// <param name="ApiUrl">The base management API URL.</param>
/// <param name="CertSha256">The optional SHA-256 fingerprint of the server certificate to pin.</param>
public record OutlineApiKey(Uri ApiUrl, string? CertSha256);

/// <summary>Request payload for updating an Outline server or access key name.</summary>
/// <param name="Name">The name to assign.</param>
public record OutlineServerName(string Name);

/// <summary>Request payload for updating the hostname used in Outline access keys.</summary>
/// <param name="Hostname">The hostname for access keys.</param>
public record OutlineServerHostname(string Hostname);

/// <summary>Represents a data transfer limit in bytes for an Outline server or access key.</summary>
public record OutlineDataLimit
{
    /// <summary>Initializes a new instance of the <see cref="OutlineDataLimit"/> record.</summary>
    /// <param name="bytes">The non-negative data limit in bytes.</param>
    public OutlineDataLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        Bytes = bytes;
    }

    /// <summary>Gets the data limit in bytes.</summary>
    public long Bytes
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            field = value;
        }
    }
}

/// <summary>Request payload wrapping an <see cref="OutlineDataLimit"/>.</summary>
/// <param name="Limit">The data limit to apply.</param>
public record OutlineDataLimitRequest(OutlineDataLimit Limit);

/// <summary>Request payload for enabling or disabling Outline server metrics.</summary>
/// <param name="MetricsEnabled">Whether anonymous metrics sharing is enabled.</param>
public record OutlineMetrics(bool MetricsEnabled);

/// <summary>Request payload for setting the port used for new Outline access keys.</summary>
/// <param name="Port">The port number for newly created access keys.</param>
public record OutlineAccessKeysPort(int Port);

/// <summary>Response payload containing the list of Outline access keys.</summary>
/// <param name="AccessKeys">The access keys configured on the server.</param>
public record OutlineAccessKeysResponse(List<OutlineAccessKey> AccessKeys);

/// <summary>Response payload containing data usage per Outline access key ID.</summary>
/// <param name="BytesTransferredByUserId">The bytes transferred keyed by numeric access key ID.</param>
public record OutlineDataUsage(Dictionary<int, long> BytesTransferredByUserId);
