using ShadowsocksUriGenerator.Server;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.Diagnostics;
using System.Text;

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
            var alice = await store.FindUserAsync("alice");
            await store.WriteAsync(db =>
            {
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = alice!.Id });
                return Task.CompletedTask;
            });

            var (ExitCode, Output) = await Run(directory, "management-token", "issue", "alice", "phone");
            await Assert.That(ExitCode).IsEqualTo(0);
            var secretLine = Output.Split('\n').Single(line => line.StartsWith("Management token: ", StringComparison.Ordinal));
            var token = secretLine["Management token: ".Length..].Trim();
            var tokenHash = ManagementToken.HashBearer(token);
            await Assert.That(tokenHash).IsNotNull();
            var tokens = new ManagementTokenStore(store.Options);
            var owned = new OwnedResourceDatabase(store.Options);
            var authenticated = await owned.ResolveBearerAsync(tokenHash!.ToLowerInvariant());
            await Assert.That(authenticated).IsNotNull();
            await Assert.That(authenticated!.Name).IsEqualTo("alice");
            var list = await Run(directory, "management-token", "list", "alice");
            await Assert.That(list.ExitCode).IsEqualTo(0);
            await Assert.That(list.Output.Trim()).IsEqualTo("phone");
            await Assert.That(list.Output).DoesNotContain(token);

            var duplicate = await Run(directory, "management-token", "issue", "alice", "phone");
            await Assert.That(duplicate.ExitCode).IsNotEqualTo(0);
            await Assert.That(duplicate.Output).DoesNotContain("Management token:");
            var hash = new string('A', 64);
            await Assert.That((await Run(directory, "management-token", "add", "bob", "manual", hash)).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "management-token", "add", "alice", "other", hash)).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management-token", "add", "alice", "bad", "invalid")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management-token", "issue", "missing", "new")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "management-token", "revoke", "alice", "phone")).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "management-token", "revoke", "alice", "phone")).ExitCode).IsNotEqualTo(0);
            var revoked = await owned.ResolveBearerAsync(tokenHash!.ToLowerInvariant());
            await Assert.That(revoked).IsNull();
            await Assert.That((await Run(directory, "management-token", "list", "bob")).Output.Trim()).IsEqualTo("manual");

            var associations = await Run(directory, "telegram", "association", "list");
            await Assert.That(associations.ExitCode).IsEqualTo(0);
            await Assert.That(associations.Output).Contains("Associations: 1");
            await Assert.That(associations.Output).Contains("Telegram User ID");
            await Assert.That(associations.Output).Contains("42");
            await Assert.That(associations.Output).Contains("alice");
            await Assert.That((await Run(directory, "telegram", "association", "remove", "99")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That((await Run(directory, "telegram", "association", "remove", "42")).ExitCode).IsEqualTo(0);
            await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.NotLinked);
            var emptyAssociations = await Run(directory, "telegram", "association", "list");
            await Assert.That(emptyAssociations.ExitCode).IsEqualTo(0);
            await Assert.That(emptyAssociations.Output.Trim()).IsEqualTo("Associations: 0");
            await Assert.That((await Run(directory, "telegram", "association", "remove", "0")).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, "telegram", "association", "remove")).ExitCode).IsNotEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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

            var (ExitCode, Output) = await Run(directory, "group", "add", "team", "--type", "public");
            await Assert.That(ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindGroupAsync("team"))!.IsPublic).IsTrue();
            await Assert.That(await store.FindMembershipAsync("alice", "team")).IsNotNull();
            await Assert.That(await store.FindMembershipAsync("bob", "team")).IsNotNull();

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
            await Assert.That((await store.FindGroupAsync("team"))!.IsPublic).IsFalse();
            await Assert.That(await store.FindMembershipAsync("bob", "team")).IsNull();

            var get = await Run(directory, "group", "get", "team");
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("ID:    1");
            await Assert.That(get.Output).Contains("Type:  private");
            var list = await Run(directory, "group", "list");
            await Assert.That(list.ExitCode).IsEqualTo(0);
            await Assert.That(list.Output).Contains("Type");
            await Assert.That(list.Output).Contains("private");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CliWritesUtf8WithoutBomOrLeadingSpaceAndFormatsTablesCleanly()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"cli-format-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var cliDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
            var rescueDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.Rescue.CLI", configuration, "ss-uri-gen-rescue.dll"));
            foreach (var dll in new[] { cliDll, rescueDll })
            {
                var raw = await RunRawBytes(directory, dll, "--help");
                await Assert.That(raw.ExitCode).IsEqualTo(0);
                await Assert.That(raw.Bytes.Length > 3).IsTrue();
                await Assert.That(raw.Bytes[0] == 0xEF && raw.Bytes[1] == 0xBB && raw.Bytes[2] == 0xBF).IsFalse();
                await Assert.That(raw.Bytes[0] == (byte)' ').IsFalse();
            }

            await Assert.That((await Run(directory, "user", "add", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "group", "add", "alpha", "--owner", "alice")).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "node", "add", "alpha", "node1", "example.com", "8388", "--plugin-name", "v2ray-plugin", "--plugin-version", "1.3.2", "--plugin-arguments", "-fast-open", "--plugin-options", "server;tls")).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, "settings", "set", "--api-server-base-url", "https://very-long-api-server.example.com/custom/prefix")).ExitCode).IsEqualTo(0);

            var userList = await Run(directory, "user", "list");
            await Assert.That(userList.ExitCode).IsEqualTo(0);
            var userHeader = userList.Output.Split('\n').Single(l => l.Contains("Delivery Secret", StringComparison.Ordinal));
            var userRow = userList.Output.Split('\n').Single(l => l.Contains("alice", StringComparison.Ordinal));
            await Assert.That(userHeader).Contains("| ID | User  |");
            await Assert.That(userRow.TrimEnd()).StartsWith("|  1 | alice |");

            var groupList = await Run(directory, "group", "list");
            await Assert.That(groupList.ExitCode).IsEqualTo(0);
            var groupHeader = groupList.Output.Split('\n').Single(l => l.Contains("Members", StringComparison.Ordinal));
            await Assert.That(groupHeader).Contains("| ID | Group |");

            var nodeList = await Run(directory, "node", "list");
            await Assert.That(nodeList.ExitCode).IsEqualTo(0);
            var nodeLines = nodeList.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith('+') || l.StartsWith('|')).ToArray();
            var nodeBorderLength = nodeLines[0].TrimEnd().Length;
            foreach (var line in nodeLines)
                await Assert.That(ConsoleHelper.GetDisplayWidth(line.TrimEnd())).IsEqualTo(nodeBorderLength);

            var settingsGet = await Run(directory, "settings", "get");
            await Assert.That(settingsGet.ExitCode).IsEqualTo(0);
            var settingsLines = settingsGet.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.StartsWith('+') || l.StartsWith('|')).ToArray();
            var settingsBorderLength = settingsLines[0].TrimEnd().Length;
            foreach (var line in settingsLines)
                await Assert.That(line.TrimEnd().Length).IsEqualTo(settingsBorderLength);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CliGeneratesValidDistinctTelegramWebhookSecrets()
    {
        var first = await Run(Environment.CurrentDirectory, "telegram", "generate-webhook-secret");
        var second = await Run(Environment.CurrentDirectory, "telegram", "generate-webhook-secret");
        await Assert.That(first.ExitCode).IsEqualTo(0);
        await Assert.That(second.ExitCode).IsEqualTo(0);
        string ExtractSecret(string output) => output.Split('\n')
            .Single(l => l.StartsWith("Webhook secret token: ", StringComparison.Ordinal))["Webhook secret token: ".Length..].Trim();
        var s1 = ExtractSecret(first.Output);
        var s2 = ExtractSecret(second.Output);
        await Assert.That(s1).IsNotEqualTo(s2);
        _ = new WebhookAuthentication(s1);
        _ = new WebhookAuthentication(s2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CliInteractiveModeRoundTripsRedirectedUtf8Input(bool includeBom)
    {
        var directory = Path.Combine(Environment.CurrentDirectory, $"cli-utf8-stdin-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            const string userName = "节点🚀";
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var payload = $"user add {userName}\nuser list\nexit\n";
            var inputBytes = includeBom
                ? [.. Encoding.UTF8.GetPreamble(), .. utf8NoBom.GetBytes(payload)]
                : utf8NoBom.GetBytes(payload);

            var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
            var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add(dll);
            info.ArgumentList.Add("interactive");

            using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
            using var stdoutMs = new MemoryStream();
            using var stderrMs = new MemoryStream();
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(stdoutMs);
            var stderrTask = process.StandardError.BaseStream.CopyToAsync(stderrMs);
            await process.StandardInput.BaseStream.WriteAsync(inputBytes);
            await process.StandardInput.BaseStream.FlushAsync();
            process.StandardInput.Close();
            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)));

            var stdoutBytes = stdoutMs.ToArray();
            var stdout = utf8NoBom.GetString(stdoutBytes);
            var stderr = utf8NoBom.GetString(stderrMs.ToArray());

            await Assert.That(process.ExitCode).IsEqualTo(0);
            await Assert.That(stdoutBytes.Length >= 3 && stdoutBytes[0] == 0xEF && stdoutBytes[1] == 0xBB && stdoutBytes[2] == 0xBF).IsFalse();
            await Assert.That(stderr).IsEqualTo(string.Empty);
            await Assert.That(stdout).Contains($"Added {userName}.");
            await Assert.That(stdout).Contains(userName);
            await Assert.That(stdout).DoesNotContain('\uFEFF');
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, byte[] Bytes)> RunRawBytes(string directory, string dll, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        using var ms = new MemoryStream();
        var copyTask = process.StandardOutput.BaseStream.CopyToAsync(ms);
        var stderr = process.StandardError.ReadToEndAsync();
        await Task.WhenAll(copyTask, process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        _ = await stderr;
        return (process.ExitCode, ms.ToArray());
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
