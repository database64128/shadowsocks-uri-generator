using System.Text.Json.Serialization;

namespace ShadowsocksUriGenerator.Outline
{
    /// <summary>
    /// The mutable record type that stores information about an Outline server.
    /// It's mutable so it can be atomically updated.
    /// </summary>
    public record OutlineServerInfo
    {
        /// <summary>Gets or sets the server name.</summary>
        public string Name { get; set; } = "";
        /// <summary>Gets or sets the unique server identifier.</summary>
        public Guid ServerId { get; set; } = Guid.CreateVersion7();
        /// <summary>Gets or sets whether anonymous metrics sharing is enabled.</summary>
        public bool MetricsEnabled { get; set; }
        /// <summary>Gets or sets the server creation timestamp.</summary>
        [JsonConverter(typeof(DateTimeOffsetUnixTimeMillisecondsConverter))]
        public DateTimeOffset CreatedTimestampMs { get; set; } = DateTimeOffset.UtcNow;
        /// <summary>Gets or sets the Outline server version string.</summary>
        public string Version { get; set; } = "";
        /// <summary>Gets or sets the default data limit applied to access keys.</summary>
        public OutlineDataLimit? AccessKeyDataLimit { get; set; }
        /// <summary>Gets or sets the port assigned to newly created access keys.</summary>
        public int PortForNewAccessKeys { get; set; }
        /// <summary>Gets or sets the hostname embedded in access keys.</summary>
        public string HostnameForAccessKeys { get; set; } = "";
    }
}
