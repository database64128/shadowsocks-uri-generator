using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Creates and validates the distinct owner-management bearer credential format.</summary>
public static class ManagementToken
{
    /// <summary>Generates a new random bearer token and its canonical lowercase SHA-256 hex hash.</summary>
    public static (string Token, string Hash) Generate()
    {
        Span<byte> secret = stackalloc byte[32];
        RandomNumberGenerator.Fill(secret);
        return (Base64Url.EncodeToString(secret), Convert.ToHexStringLower(SHA256.HashData(secret)));
    }

    /// <summary>Validates a bearer token's canonical format and returns its lowercase SHA-256 hex hash, or <see langword="null"/> if invalid.</summary>
    public static string? HashBearer(string token)
    {
        if (token.Length != 43 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            return null;
        Span<byte> secret = stackalloc byte[32];
        if (Base64Url.DecodeFromChars(token, secret, out var consumed, out var written) != OperationStatus.Done ||
            consumed != token.Length || written != secret.Length)
            return null;
        Span<char> canonical = stackalloc char[43];
        Base64Url.EncodeToChars(secret, canonical);
        if (!token.AsSpan().SequenceEqual(canonical))
            return null;
        return Convert.ToHexStringLower(SHA256.HashData(secret));
    }
}
