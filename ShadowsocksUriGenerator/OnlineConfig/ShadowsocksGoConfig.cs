using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents a shadowsocks-go client configuration document.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.CamelCase)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class ShadowsocksGoConfig
{
    /// <summary>Gets or sets the list of client configurations.</summary>
    public IEnumerable<ShadowsocksGoClientConfig>? Clients { get; set; }
}
