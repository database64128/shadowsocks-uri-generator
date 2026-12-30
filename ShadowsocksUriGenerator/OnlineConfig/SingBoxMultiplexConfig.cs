using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents multiplex settings for a sing-box outbound.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class SingBoxMultiplexConfig
{
    /// <summary>Gets or sets whether multiplexing is enabled.</summary>
    public bool Enabled { get; set; }

    /// <summary>Gets or sets the multiplex protocol name.</summary>
    public string? Protocol { get; set; }

    /// <summary>Gets or sets the maximum number of connections.</summary>
    public int MaxConnections { get; set; }

    /// <summary>Gets or sets the minimum number of streams per connection.</summary>
    public int MinStreams { get; set; }

    /// <summary>Gets or sets the maximum number of streams per connection.</summary>
    public int MaxStreams { get; set; }
}
