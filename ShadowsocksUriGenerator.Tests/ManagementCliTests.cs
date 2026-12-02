using System.Diagnostics;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementCliTests
{
    [Test]
    public async Task ManagementCommandsPersistTokensAndRequireMatchingTelegramUser()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"management-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await Run(directory, "user", "add", "alice", "bob")).ExitCode).IsEqualTo(0);
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Bot = new BotData { ChatAssociations = { [42] = snapshot.Users.UserDict["alice"].Uuid } };
                await store.SaveAsync(snapshot);
            }

            var generated = await Run(directory, "management", "generate", "alice", "phone");
            await Assert.That(generated.ExitCode).IsEqualTo(0);
            var secretLine = generated.Output.Split('\n').Single(line => line.StartsWith("Management token: ", StringComparison.Ordinal));
            var token = secretLine["Management token: ".Length..].Trim();
            var tokenHash = ManagementToken.HashBearer(token);
            await Assert.That(tokenHash).IsNotNull();
            var tokens = new ManagementTokenStore(store);
            var authenticated = await tokens.ExecuteAuthorizedAsync(tokenHash!.ToLowerInvariant(), (_, username, _) => Task.FromResult((username, false)));
            await Assert.That(authenticated.Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That(authenticated.Value).IsEqualTo("alice");
            var list = await Run(directory, "management", "list", "alice");
            await Assert.That(list.ExitCode).IsEqualTo(0);
            await Assert.That(list.Output.Trim()).IsEqualTo("phone");
            await Assert.That(list.Output).DoesNotContain(token);

            var duplicate = await Run(directory, "management", "generate", "alice", "phone");
            await Assert.That(duplicate.ExitCode).IsNotEqualTo(0);
            await Assert.That(duplicate.Output).DoesNotContain("Management token:");
            var hash = new string('A', 64);
            await Assert.That((await Run(directory, "management", "add", "bob", "manual", hash)).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "management", "add", "alice", "other", hash)).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management", "add", "alice", "bad", "invalid")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management", "generate", "missing", "new")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management", "revoke", "alice", "phone")).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "management", "revoke", "alice", "phone")).ExitCode).IsNotEqualTo(0);
            var revoked = await tokens.ExecuteAuthorizedAsync(tokenHash!.ToLowerInvariant(), (_, username, _) => Task.FromResult((username, false)));
            await Assert.That(revoked.Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
            await Assert.That((await Run(directory, "management", "list", "bob")).Output.Trim()).IsEqualTo("manual");

            await Assert.That((await Run(directory, "management", "approve-telegram", "42", "bob")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
            await Assert.That((await Run(directory, "management", "approve-telegram", "42", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That((await Run(directory, "management", "revoke-telegram", "42", "bob")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That((await Run(directory, "management", "revoke-telegram", "42", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
            await Assert.That((await Run(directory, "management", "approve-telegram", "0", "alice")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management", "approve-telegram", "42")).ExitCode).IsNotEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> Run(string directory, params string[] arguments)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, (await stdout) + (await stderr));
    }
}
