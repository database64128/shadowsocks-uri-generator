using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementTokenIntegrationTests
{
    [Test]
    public async Task CliProducesSeparateRandomTokensAndCorrectHashes()
    {
        var first = await Generate();
        var second = await Generate();
        await Assert.That(first.token).IsNotEqualTo(second.token);
        foreach (var (token, hash) in new[] { first, second })
        {
            await Assert.That(token.Length).IsEqualTo(43);
            var secret = Base64Url.DecodeFromChars(token);
            await Assert.That(secret.Length).IsEqualTo(32);
            await Assert.That(Convert.ToHexStringLower(SHA256.HashData(secret))).IsEqualTo(hash);
        }
    }

    private static async Task<(string token, string hash)> Generate()
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        info.ArgumentList.Add(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll")));
        info.ArgumentList.Add("management-token");
        info.ArgumentList.Add("generate");
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start management CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"CLI exited with code {process.ExitCode}: {await stderr}");
        var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        return (lines.Single(line => line.StartsWith("Management token: ", StringComparison.Ordinal))[18..],
            lines.Single(line => line.StartsWith("SHA-256: ", StringComparison.Ordinal))[9..]);
    }
}
