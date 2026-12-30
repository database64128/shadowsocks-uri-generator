using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents an OOCv1 online configuration containing Shadowsocks servers.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.CamelCase)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class OOCv1ShadowsocksConfig : OOCv1ConfigBase
{
    /// <summary>
    /// Gets or sets the list of Shadowsocks servers.
    /// </summary>
    public IEnumerable<OOCv1ShadowsocksServer> Shadowsocks { get; set; } = [];

    /// <summary>
    /// Initializes an OOCv1 Shadowsocks config.
    /// </summary>
    public OOCv1ShadowsocksConfig() => Protocols.Add("shadowsocks");
}
