using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents a SIP008 online configuration document.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class SIP008Config
{
    /// <summary>
    /// Gets or sets the SIP008 document version.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets the username.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Gets or sets the delivery secret in the legacy SIP008 id field.
    /// </summary>
    public string? Id { get; set; }

    /// <summary>
    /// Gets or sets the data usage in bytes.
    /// </summary>
    public long? BytesUsed { get; set; }

    /// <summary>
    /// Gets or sets the data remaining to be used in bytes.
    /// </summary>
    public long? BytesRemaining { get; set; }

    /// <summary>
    /// Gets or sets the list of servers.
    /// </summary>
    public IEnumerable<SIP008Server> Servers { get; set; } = [];
}
