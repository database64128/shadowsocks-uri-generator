using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.CLI;

internal static class ManagementTokenCommand
{
    public static void Generate()
    {
        var (token, hash) = ManagementToken.Generate();
        Console.WriteLine($"Management token: {token}");
        Console.WriteLine($"SHA-256: {hash}");
        Console.WriteLine("Add the hash to the user's database tokens and deliver the token securely. The token cannot be recovered from the hash.");
    }
}
