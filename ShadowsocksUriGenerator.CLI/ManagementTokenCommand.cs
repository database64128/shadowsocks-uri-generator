using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.CLI;

internal static class ManagementTokenCommand
{
    public static void Generate()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        string token = Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string hash = Convert.ToHexString(SHA256.HashData(secret));
        Console.WriteLine($"Management token: {token}");
        Console.WriteLine($"SHA-256: {hash}");
        Console.WriteLine("Store the hash in server configuration and deliver the token to the user securely. The token cannot be recovered from the hash.");
    }
}
