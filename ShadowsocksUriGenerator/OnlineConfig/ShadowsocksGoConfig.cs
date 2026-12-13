using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

[JsonNamingPolicy(JsonKnownNamingPolicy.CamelCase)]
public class ShadowsocksGoConfig
{
    public IEnumerable<ShadowsocksGoClientConfig>? Clients { get; set; }
}
