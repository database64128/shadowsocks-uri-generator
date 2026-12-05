using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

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
                snapshot.Bot = new BotData { ChatAssociations = { [42] = snapshot.Users.UserDict["alice"].Id } };
                await store.SaveAsync(snapshot);
            }

            var (ExitCode, Output) = await Run(directory, "management", "generate", "alice", "phone");
            await Assert.That(ExitCode).IsEqualTo(0);
            var secretLine = Output.Split('\n').Single(line => line.StartsWith("Management token: ", StringComparison.Ordinal));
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

            var associations = await Run(directory, "management", "telegram", "list");
            await Assert.That(associations.ExitCode).IsEqualTo(0);
            await Assert.That(associations.Output).Contains("42 alice");
            await Assert.That((await Run(directory, "management", "telegram", "remove", "99")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That((await Run(directory, "management", "telegram", "remove", "42")).ExitCode).IsEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.NotLinked);
            await Assert.That((await Run(directory, "management", "telegram", "list")).Output.Trim()).IsEqualTo("");
            await Assert.That((await Run(directory, "management", "telegram", "remove", "0")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management", "telegram", "remove")).ExitCode).IsNotEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task GroupTypeOptionPersistsAndPublicMembershipCannotBeRemoved()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"group-type-cli-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await Run(directory, "user", "add", "alice", "bob")).ExitCode).IsEqualTo(0);

            var added = await Run(directory, "group", "add", "team", "--type", "public");
            await Assert.That(added.ExitCode).IsEqualTo(0);
            using (var snapshot = await store.LoadAsync())
            {
                await Assert.That(snapshot.Nodes.Groups["team"].IsPublic).IsTrue();
                await Assert.That(snapshot.Users.UserDict["alice"].Memberships.ContainsKey("team")).IsTrue();
                await Assert.That(snapshot.Users.UserDict["bob"].Memberships.ContainsKey("team")).IsTrue();
            }

            var remove = await Run(directory, "group", "remove-users", "team", "alice");
            await Assert.That(remove.ExitCode).IsNotEqualTo(0);
            await Assert.That(remove.Output).Contains("public");
            var leave = await Run(directory, "user", "leave", "alice", "team");
            await Assert.That(leave.ExitCode).IsNotEqualTo(0);
            await Assert.That(leave.Output).Contains("public");

            var edited = await Run(directory, "group", "edit", "team", "--type", "private");
            await Assert.That(edited.ExitCode).IsEqualTo(0);
            await Assert.That(edited.Output).Contains("Set group team to private");
            var removed = await Run(directory, "group", "remove-users", "team", "bob");
            await Assert.That(removed.ExitCode).IsEqualTo(0);
            using (var snapshot = await store.LoadAsync())
            {
                await Assert.That(snapshot.Nodes.Groups["team"].IsPublic).IsFalse();
                await Assert.That(snapshot.Users.UserDict["bob"].Memberships.ContainsKey("team")).IsFalse();
            }

            var get = await Run(directory, "group", "get", "team");
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("Type: private");
            var list = await Run(directory, "group", "list");
            await Assert.That(list.ExitCode).IsEqualTo(0);
            await Assert.That(list.Output).Contains("Type");
            await Assert.That(list.Output).Contains("private");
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
