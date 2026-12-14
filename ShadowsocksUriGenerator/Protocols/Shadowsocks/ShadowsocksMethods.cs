using System.Diagnostics.CodeAnalysis;

namespace ShadowsocksUriGenerator.Protocols.Shadowsocks;

/// <summary>Validates and canonicalizes Shadowsocks encryption method names.</summary>
public static class ShadowsocksMethods
{
    /// <summary>The maximum allowed length for a stored Shadowsocks password.</summary>
    public const int MaxPasswordLength = 1024;
    /// <summary>The default Shadowsocks 2022 encryption method for SSMv1 servers.</summary>
    public const string DefaultSsmv1ServerMethod = "2022-blake3-aes-128-gcm";

    /// <summary>Canonicalizes a supported AEAD or Shadowsocks 2022 method name.</summary>
    public static bool TryNormalize(string? method, out string normalized)
    {
        normalized = method switch
        {
            "AEAD_AES_128_GCM" or "aes-128-gcm" => "aes-128-gcm",
            "AEAD_AES_256_GCM" or "aes-256-gcm" => "aes-256-gcm",
            "AEAD_CHACHA20_POLY1305" or "chacha20-poly1305" or "chacha20-ietf-poly1305" => "chacha20-ietf-poly1305",
            "2022-blake3-aes-128-gcm" or "2022-blake3-aes-256-gcm" or "2022-blake3-chacha8-poly1305"
                or "2022-blake3-chacha12-poly1305" or "2022-blake3-chacha20-poly1305" => method,
            _ => string.Empty,
        };
        return normalized.Length != 0;
    }

    /// <summary>Gets whether a canonical method name uses the Shadowsocks 2022 protocol.</summary>
    public static bool Is2022(string method) =>
        method is "2022-blake3-aes-128-gcm" or "2022-blake3-aes-256-gcm" or "2022-blake3-chacha8-poly1305"
            or "2022-blake3-chacha12-poly1305" or "2022-blake3-chacha20-poly1305";

    /// <summary>Gets whether a password can be stored as a group credential.</summary>
    public static bool IsValidPassword([NotNullWhen(true)] string? password) =>
        !string.IsNullOrEmpty(password) && password.Length <= MaxPasswordLength;
}
