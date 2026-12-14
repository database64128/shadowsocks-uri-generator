namespace ShadowsocksUriGenerator.Outline
{
    /// <summary>
    /// The mutable record type that stores an Outline access key.
    /// It's mutable so it can be atomically updated.
    /// </summary>
    public record OutlineAccessKey
    {
        /// <summary>Gets or sets the access key ID.</summary>
        public string Id { get; set; } = "";
        /// <summary>Gets or sets the access key display name.</summary>
        public string Name { get; set; } = "";
        /// <summary>Gets or sets the Shadowsocks password.</summary>
        public string Password { get; set; } = "";
        /// <summary>Gets or sets the server port for the access key.</summary>
        public int Port { get; set; }
        /// <summary>Gets or sets the Shadowsocks encryption method.</summary>
        public string Method { get; set; } = "";
        /// <summary>Gets or sets the per-key data transfer limit, if any.</summary>
        public OutlineDataLimit? DataLimit { get; set; }
        /// <summary>Gets or sets the Shadowsocks access URL.</summary>
        public string AccessUrl { get; set; } = "";
    }
}
