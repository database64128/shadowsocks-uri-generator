using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents a sing-box configuration document.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class SingBoxConfig
{
    /// <summary>Gets or sets the list of outbound configurations.</summary>
    public IEnumerable<SingBoxOutboundConfig>? Outbounds { get; set; }
}
