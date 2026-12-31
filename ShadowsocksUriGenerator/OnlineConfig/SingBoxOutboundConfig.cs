using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.OnlineConfig;

/// <summary>Represents an outbound entry in a sing-box configuration.</summary>
[JsonNamingPolicy(JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public class SingBoxOutboundConfig
{
    /// <summary>Gets or sets the outbound type.</summary>
    public string Type { get; set; } = "";

    /// <summary>Gets or sets the outbound tag.</summary>
    public string Tag { get; set; } = "";

    #region ServerOptions
    /// <summary>Gets or sets the server hostname or IP address.</summary>
    public string? Server { get; set; }

    /// <summary>Gets or sets the server port.</summary>
    public int ServerPort { get; set; }
    #endregion

    #region ShadowsocksOutboundOptions
    /// <summary>Gets or sets the Shadowsocks encryption method.</summary>
    public string? Method { get; set; }

    /// <summary>Gets or sets the Shadowsocks password.</summary>
    public string? Password { get; set; }

    /// <summary>Gets or sets the SIP003 plugin name.</summary>
    public string? Plugin { get; set; }

    /// <summary>Gets or sets the SIP003 plugin options.</summary>
    public string? PluginOpts { get; set; }

    /// <summary>Gets or sets the enabled network type (for example, tcp or udp).</summary>
    public string? Network { get; set; }

    /// <summary>Gets or sets whether UDP over TCP is enabled.</summary>
    public bool UdpOverTcp { get; set; }

    /// <summary>Gets or sets the multiplex configuration.</summary>
    public SingBoxMultiplexConfig? Multiplex { get; set; }
    #endregion

    #region DialerOptions
    /// <summary>Gets or sets the tag of the upstream outbound used to dial connections.</summary>
    public string? Detour { get; set; }

    /// <summary>Gets or sets the network interface to bind outgoing connections to.</summary>
    public string? BindInterface { get; set; }

    /// <summary>Gets or sets the IPv4 address to bind outgoing connections to.</summary>
    public string? Inet4BindAddress { get; set; }

    /// <summary>Gets or sets the IPv6 address to bind outgoing connections to.</summary>
    public string? Inet6BindAddress { get; set; }

    /// <summary>Gets or sets the Linux routing mark for outgoing connections.</summary>
    public int RoutingMark { get; set; }

    /// <summary>Gets or sets whether address reuse is enabled on the dialer.</summary>
    public bool ReuseAddr { get; set; }

    /// <summary>Gets or sets the connection timeout duration string.</summary>
    public string? ConnectTimeout { get; set; }

    /// <summary>Gets or sets whether TCP Fast Open is enabled.</summary>
    public bool TcpFastOpen { get; set; }

    /// <summary>Gets or sets whether UDP fragmentation is enabled.</summary>
    public bool UdpFragment { get; set; }

    /// <summary>Gets or sets the DNS domain strategy.</summary>
    public string? DomainStrategy { get; set; }

    /// <summary>Gets or sets the Happy Eyeballs fallback delay duration string.</summary>
    public string? FallbackDelay { get; set; }
    #endregion

    #region SelectorOutboundOptions
    /// <summary>Gets or sets the list of outbound tags for a selector outbound.</summary>
    public IEnumerable<string>? Outbounds { get; set; }

    /// <summary>Gets or sets the default outbound tag for a selector outbound.</summary>
    public string? Default { get; set; }
    #endregion

    /// <summary>Initializes an empty sing-box outbound configuration.</summary>
    public SingBoxOutboundConfig()
    {
    }

    /// <summary>Initializes a Shadowsocks sing-box outbound configuration from a <see cref="ShadowsocksServerConfig"/> and dialer options.</summary>
    public SingBoxOutboundConfig(
        ShadowsocksServerConfig server,
        string? network,
        bool uot,
        bool multiplex,
        string? multiplexProtocol,
        int multiplexMaxConnections,
        int multiplexMinStreams,
        int multiplexMaxStreams,
        string? detour,
        string? bindInterface,
        string? inet4BindAddress,
        string? inet6BindAddress,
        int routingMark,
        bool reuseAddr,
        string? connectTimeout,
        bool? forceTFO,
        bool udpFragment,
        string? domainStrategy,
        string? fallbackDelay)
    {
        Type = "shadowsocks";
        Tag = server.Name;

        Server = server.Host;
        ServerPort = server.Port;
        Method = server.Method;
        Password = server.GetPassword();
        Plugin = server.PluginName;
        PluginOpts = server.PluginOptions;
        Network = network;
        UdpOverTcp = uot;
        if (multiplex)
            Multiplex = new()
            {
                Enabled = true,
                Protocol = multiplexProtocol,
                MaxConnections = multiplexMaxConnections,
                MinStreams = multiplexMinStreams,
                MaxStreams = multiplexMaxStreams,
            };

        Detour = detour;
        BindInterface = bindInterface;
        Inet4BindAddress = inet4BindAddress;
        Inet6BindAddress = inet6BindAddress;
        RoutingMark = routingMark;
        ReuseAddr = reuseAddr;
        ConnectTimeout = connectTimeout;
        TcpFastOpen = forceTFO ?? server.TcpFastOpen;
        UdpFragment = udpFragment;
        DomainStrategy = domainStrategy;
        FallbackDelay = fallbackDelay;
    }
}
