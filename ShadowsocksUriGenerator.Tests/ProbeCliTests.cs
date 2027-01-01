using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeCliTests
{
    private const string TokenPrefix = "Probe token: ";

    [Test]
    public async Task ProbeCommandsCoverTheWholeLifecycle()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory.FullName);
            await new AdminDatabase(store.Options).AddUsersAsync(["alice", "bob"]);
            var groups = new GroupDatabase(store.Options);
            await groups.AddAsync(["alpha", "beta"], null, isPublic: false, null, null);
            await groups.SetCredentialAsync("alpha", "aes-256-gcm", "secret-password", ["alice"], allUsers: false, generate: false, overwrite: true);
            await new NodeDatabase(store.Options).AddAsync("alpha", "node", "secret-host.example", 8388, null, null, null, null, null, [], []);
            await new NodeDatabase(store.Options).AddAsync("beta", "other", "192.0.2.1", 8388, null, null, null, null, null, [], []);
            var probes = new ProbeDatabase(store.Options);
            var runs = new ProbeRunDatabase(store.Options);
            async Task<string> RunAsync(int exitCode, params string[] arguments)
            {
                var (actual, output) = await RunCliAsync(directory.FullName, arguments);
                await Assert.That(actual).IsEqualTo(exitCode).Because(output);
                return output;
            }

            string added = await RunAsync(0, "probe", "add", "alice", "one", "--down-consecutive-failures", "1");
            string hash = HashToken(added);
            await Assert.That((await probes.ResolveTokenAsync(hash))!.Owner).IsEqualTo("alice");
            foreach (string[] arguments in new string[][]
            {
                ["p", "add", "bob", "one"],
                ["p", "edit", "one"],
                ["p", "edit", "one", "--owner", "nobody"],
                ["p", "status", "--groups", "missing"],
                ["p", "prune", "--older-than-days", "0"],
            })
                await Assert.That(await RunAsync(1, arguments)).DoesNotContain(TokenPrefix);

            var run = await runs.StartAsync(hash, "one", ipv4: true, ipv6: true);
            await runs.CompleteAsync(hash, run.RunId, [ProbeFixture.Report(run.Targets!.Single(), ProbeOutcome.Success, ProbeOutcome.Timeout)]);
            string down = await RunAsync(0, "probe", "status");
            await Assert.That(down).Contains("Nodes: 2");
            await Assert.That(Row(down, "node")).Contains("| Down ").And.Contains("| 0 ms").And.Contains("| Timeout");
            await Assert.That(Row(down, "other")).Contains("| Unprobeable ").And.Contains("| never");

            // Neither editing without a transfer nor listing reveals a token.
            string renamed = await RunAsync(0, "probe", "edit", "one", "--new-name", "renamed", "--down-consecutive-failures", "2", "--owner", "alice");
            string status = await RunAsync(0, "p", "status", "--groups", "alpha");
            await Assert.That(Row(status, "node")).Contains("| renamed | Up ");
            await Assert.That(status).DoesNotContain("other");
            string list = await RunAsync(0, "probe", "list");
            await Assert.That(Row(list, "renamed")).Contains("| alice | 2 ");
            await Assert.That((await RunAsync(0, "p", "ls", "--owner", "bob")).Trim()).IsEqualTo("Probes: 0");
            await Assert.That(await RunAsync(0, "p", "ls", "-s", "-1")).Contains("renamed");
            foreach (string output in new[] { down, renamed, status, list })
                foreach (string secret in new[] { TokenPrefix, hash, "secret-password", "secret-host.example", ProbeTargets.HashCredential("aes-256-gcm", "secret-password") })
                    await Assert.That(output).DoesNotContain(secret);

            string rotatedHash = HashToken(await RunAsync(0, "probe", "rotate-token", "renamed"));
            await Assert.That(await probes.ResolveTokenAsync(hash)).IsNull();
            await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
                UPDATE ProbeRuns SET StartedAt = StartedAt - 864000, CompletedAt = CompletedAt - 864000;
                INSERT INTO ProbeRuns (ProbeId, StartedAt, IPv4, IPv6) SELECT ProbeId, unixepoch(), 1, 1 FROM ProbeRuns;
                """));
            string transferredHash = HashToken(await RunAsync(0, "probe", "edit", "renamed", "--owner", "bob"));
            await Assert.That(await probes.ResolveTokenAsync(rotatedHash)).IsNull();
            await Assert.That((await probes.ResolveTokenAsync(transferredHash))!.Owner).IsEqualTo("bob");
            await Assert.That(await store.ReadAsync(db => db.ProbeNodeStates.CountAsync())).IsEqualTo(0);
            await Assert.That(await store.ReadAsync(db => db.ProbeRuns.CountAsync())).IsEqualTo(1);

            await Assert.That(await RunAsync(0, "probe", "prune", "--older-than-days", "11")).Contains("Deleted 0 probe runs.");
            await Assert.That(await RunAsync(0, "probe", "prune", "--older-than-days", "9")).Contains("Deleted 1 probe runs.");
            await Assert.That(await RunAsync(1, "probe", "remove", "renamed", "missing")).Contains("Removed probe renamed.").And.Contains("doesn't exist");
            await Assert.That(await probes.ListAsync()).IsEmpty();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    [Test]
    public async Task ReferencedProbeBlocksDirectAndCascadedDeletionBeforeAnyOwnershipChange()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            await using var f = await ProbeFixture.CreateAsync(Path.Combine(directory.FullName, "data.db"));
            await f.AddGroupAsync(owner: "alice");
            await f.AddNodeAsync(owner: "alice");
            await f.AddGroupAsync("other", "bob");
            await f.AddProbeAsync(name: "trusted");
            var rules = new TagRuleDatabase(f.Store.Options);
            await rules.AddAsync("reachable", new Dictionary<TagRuleKind, string[]> { [TagRuleKind.AnyUp] = ["trusted"] });
            long revision = await f.Store.GetRevisionAsync();
            foreach (string[] command in new string[][] { ["probe", "remove", "trusted"], ["user", "remove", "bob", "alice", "alice"] })
            {
                var (exit, output) = await RunCliAsync(directory.FullName, command);
                await Assert.That(exit).IsEqualTo(1);
                await Assert.That(output).Contains("trusted").And.Contains("rule 1").And.Contains("reachable");
                await Assert.That(output.Split("rule 1").Length).IsEqualTo(2);
                await Assert.That(await f.Store.GetRevisionAsync()).IsEqualTo(revision);
                await Assert.That((await f.Store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(1);
                await Assert.That((await f.Store.FindNodeAsync("alpha", "node"))!.OwnerUserId).IsEqualTo(1);
                await Assert.That((await f.Store.FindGroupAsync("other"))!.OwnerUserId).IsEqualTo(2);
                await Assert.That(await f.Store.ReadAsync(db => db.Probes.CountAsync())).IsEqualTo(1);
            }
            await rules.RemoveAsync([1]);
            await Assert.That((await RunCliAsync(directory.FullName, ["user", "remove", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That(await f.Store.ReadAsync(db => db.Probes.CountAsync())).IsEqualTo(0);
            await Assert.That((await f.Store.FindNodeAsync("alpha", "node"))!.OwnerUserId).IsNull();
        }
        finally
        {
            TestDirectory.Delete(directory.FullName, recursive: true);
        }
    }

    private static string HashToken(string output) =>
        ManagementToken.HashBearer(output.Split('\n').Single(x => x.StartsWith(TokenPrefix, StringComparison.Ordinal))[TokenPrefix.Length..].Trim())!;

    private static string Row(string output, string cell) => output.Split('\n').Single(x => x.Contains($"| {cell} ", StringComparison.Ordinal));

    internal static async Task<(int ExitCode, string Output)> RunCliAsync(string directory, string[] arguments)
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        string dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
        var info = new ProcessStartInfo("dotnet", [dll, .. arguments]) { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start the CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException)
        {
            // The process would otherwise keep files in the test directory open.
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        return (process.ExitCode, await stdout + await stderr);
    }
}
