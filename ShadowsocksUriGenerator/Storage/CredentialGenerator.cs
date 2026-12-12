using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Storage;

internal static class CredentialGenerator
{
    public static string GeneratePassword(string method)
    {
        int keySize = method == "2022-blake3-aes-128-gcm" ? 16 : 32;
        Span<byte> key = stackalloc byte[keySize];
        RandomNumberGenerator.Fill(key);
        return Convert.ToBase64String(key);
    }
}
