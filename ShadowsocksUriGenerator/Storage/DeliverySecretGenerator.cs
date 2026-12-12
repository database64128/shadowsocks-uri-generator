using System.Buffers.Text;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Storage;

internal static class DeliverySecretGenerator
{
    public static string Generate()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64Url.EncodeToString(bytes);
    }
}
