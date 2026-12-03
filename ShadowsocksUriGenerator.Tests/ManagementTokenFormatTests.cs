using ShadowsocksUriGenerator.Storage;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementTokenFormatTests
{
    [Test]
    public async Task GeneratedTokenHasCanonicalEncodingAndMatchesHash()
    {
        var (token, hash) = ManagementToken.Generate();
        await Assert.That(token.Length).IsEqualTo(43);
        var raw = Base64Url.DecodeFromChars(token);
        await Assert.That(raw.Length).IsEqualTo(32);
        await Assert.That(hash).IsEqualTo(Convert.ToHexStringLower(SHA256.HashData(raw)));
        await Assert.That(ManagementToken.HashBearer(token)).IsEqualTo(hash);
        await Assert.That(ManagementToken.HashBearer(token + "=")).IsNull();
        await Assert.That(ManagementToken.HashBearer(new string('!', 43))).IsNull();
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var index = alphabet.IndexOf(token[^1]);
        var nonCanonical = token[..^1] + alphabet[index + 1];
        await Assert.That(ManagementToken.HashBearer(nonCanonical)).IsNull();
    }

    [Test]
    public async Task TokenValidationPreservesCanonicalUnpaddedBase64UrlFormat()
    {
        var zeroBytes = new byte[32];
        var canonical = new string('A', 43);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(zeroBytes));
        await Assert.That(ManagementToken.HashBearer(canonical)).IsEqualTo(expectedHash);
        foreach (var invalid in new[]
        {
            canonical[..^1] + "B", canonical + "=", canonical[..^1],
            canonical[..^1] + "+", canonical[..^1] + "/", canonical[..^1] + " ",
        })
            await Assert.That(ManagementToken.HashBearer(invalid)).IsNull();
    }
}
