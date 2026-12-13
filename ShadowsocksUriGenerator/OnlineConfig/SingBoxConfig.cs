using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
public class SingBoxConfig
{
    public IEnumerable<SingBoxOutboundConfig>? Outbounds { get; set; }
}
