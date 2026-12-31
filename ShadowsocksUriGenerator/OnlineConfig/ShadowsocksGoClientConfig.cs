using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents a client entry in a shadowsocks-go configuration.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.CamelCase)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class ShadowsocksGoClientConfig
{
    /// <summary>Gets or sets the client name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Gets or sets the server endpoint in host:port format.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Gets or sets the protocol or Shadowsocks encryption method.</summary>
    public string Protocol { get; set; } = "";

    /// <summary>Gets or sets the socket fwmark for outgoing connections.</summary>
    public int DialerFwmark { get; set; }

    /// <summary>Gets or sets the socket traffic class for outgoing connections.</summary>
    public int DialerTrafficClass { get; set; }

    #region TCP
    /// <summary>Gets or sets whether TCP is enabled.</summary>
    public bool EnableTCP { get; set; } = true;

    /// <summary>Gets or sets whether TCP Fast Open is enabled on the dialer.</summary>
    public bool DialerTFO { get; set; }
    #endregion

    #region UDP
    /// <summary>Gets or sets whether UDP is enabled.</summary>
    public bool EnableUDP { get; set; } = true;

    /// <summary>Gets or sets the path MTU between client and server.</summary>
    public int MTU { get; set; } = 1500;
    #endregion

    #region Shadowsocks
    /// <summary>Gets or sets the user pre-shared key.</summary>
    public string? PSK { get; set; }

    /// <summary>Gets or sets the identity pre-shared keys.</summary>
    [JsonPropertyName("iPSKs")]
    public IEnumerable<string>? IdentityPSKs { get; set; }

    /// <summary>Gets or sets the padding policy for outgoing Shadowsocks traffic.</summary>
    public string? PaddingPolicy { get; set; }
    #endregion

    /// <summary>
    /// Creates an empty client config.
    /// </summary>
    public ShadowsocksGoClientConfig()
    {
    }

    /// <summary>
    /// Creates a direct client config.
    /// </summary>
    /// <param name="disableTCP">Whether to disable TCP.</param>
    /// <param name="forceTFO">Override the default TCP Fast Open setting.</param>
    /// <param name="disableUDP">Whether to disable UDP.</param>
    /// <param name="dialerFwmark">Set a fwmark for sockets.</param>
    /// <param name="dialerTrafficClass">Set a traffic class for sockets.</param>
    /// <param name="mtu">The path MTU between client and server.</param>
    public ShadowsocksGoClientConfig(
        bool disableTCP,
        bool? forceTFO,
        bool disableUDP,
        int dialerFwmark,
        int dialerTrafficClass,
        int mtu)
    {
        Name = "direct";
        Protocol = "direct";
        DialerFwmark = dialerFwmark;
        DialerTrafficClass = dialerTrafficClass;
        EnableTCP = !disableTCP;
        DialerTFO = forceTFO ?? true;
        EnableUDP = !disableUDP;
        MTU = mtu;
    }

    /// <summary>
    /// Creates a Shadowsocks client config.
    /// </summary>
    /// <param name="server">The Shadowsocks server config.</param>
    /// <param name="paddingPolicy">The padding policy to use for outgoing Shadowsocks traffic.</param>
    /// <param name="disableTCP">Whether to disable TCP.</param>
    /// <param name="forceTFO">Override the default TCP Fast Open setting.</param>
    /// <param name="disableUDP">Whether to disable UDP.</param>
    /// <param name="dialerFwmark">Set a fwmark for sockets.</param>
    /// <param name="dialerTrafficClass">Set a traffic class for sockets.</param>
    /// <param name="mtu">The path MTU between client and server.</param>
    public ShadowsocksGoClientConfig(
        ShadowsocksServerConfig server,
        string? paddingPolicy,
        bool disableTCP,
        bool? forceTFO,
        bool disableUDP,
        int dialerFwmark,
        int dialerTrafficClass,
        int mtu)
    {
        Name = server.Name;
        Endpoint = server.GetHostPort();
        Protocol = server.Method;
        DialerFwmark = dialerFwmark;
        DialerTrafficClass = dialerTrafficClass;
        EnableTCP = !disableTCP;
        DialerTFO = forceTFO ?? server.TcpFastOpen;
        EnableUDP = !disableUDP;
        MTU = mtu;
        PSK = server.UserPSK;
        IdentityPSKs = server.IdentityPSKs.Any() ? server.IdentityPSKs : null;
        PaddingPolicy = paddingPolicy;
    }
}
