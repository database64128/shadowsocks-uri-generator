using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Creates and validates the distinct owner-management bearer credential format.</summary>
public static class ManagementToken
{
    public static (string Token, string Hash) Generate()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        return (Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'), Convert.ToHexStringLower(SHA256.HashData(secret)));
    }

    public static string? HashBearer(string token)
    {
        if (token.Length != 43 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            return null;
        byte[] secret;
        try
        {
            secret = Convert.FromBase64String(token.Replace('-', '+').Replace('_', '/') + "=");
        }
        catch (FormatException)
        {
            return null;
        }
        if (secret.Length != 32 || Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_') != token)
            return null;
        return Convert.ToHexStringLower(SHA256.HashData(secret));
    }
}
