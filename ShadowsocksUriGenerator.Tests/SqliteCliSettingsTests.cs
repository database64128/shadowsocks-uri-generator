using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class SqliteCliSettingsTests
{
    [Test]
    public async Task SettingsUseDatabaseAndOtherCommandsCannotFallBackToJson()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var (ExitCode, Output) = await Run(directory, ["settings", "set", "--service-run-interval-secs", "42", "--api-server-base-url", "https://example.com"]);
            await Assert.That(ExitCode).IsEqualTo(0);
            var get = await Run(directory, ["settings", "get"]);
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("https://example.com");
            var store = await ApplicationDatabase.OpenAsync(directory);
            using var snapshot = await store.LoadAsync();
            await Assert.That(snapshot.Settings.ServiceRunIntervalSecs).IsEqualTo(42);
            await Assert.That(snapshot.Settings.ApiServerBaseUrl).IsEqualTo("https://example.com");
            var parallel = await Task.WhenAll(
                Run(directory, ["settings", "set", "--service-run-interval-secs", "99"]),
                Run(directory, ["settings", "set", "--api-server-base-url", "https://new.example.com"]));
            foreach (var result in parallel)
                await Assert.That(result.ExitCode).IsEqualTo(0);
            using var updated = await store.LoadAsync();
            await Assert.That(updated.Settings.ServiceRunIntervalSecs).IsEqualTo(99);
            await Assert.That(updated.Settings.ApiServerBaseUrl).IsEqualTo("https://new.example.com");
            await Assert.That((await Run(directory, ["group", "pull"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "deploy"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["outline-server", "rotate-password", "--all"])).ExitCode).IsEqualTo(0);
            var failedRotation = await Run(directory, ["outline-server", "rotate-password", "--groups", "missing"]);
            await Assert.That(failedRotation.ExitCode).IsNotEqualTo(0);
            await Assert.That(failedRotation.Output).Contains("Group missing not found");
            var denied = await Run(directory, ["service"]);
            await Assert.That(denied.ExitCode).IsNotEqualTo(0);
            await Assert.That(denied.Output).Contains("moved to the server");
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "Settings.json"))).IsFalse();
            var help = await Run(directory, ["user", "--help"]);
            await Assert.That(help.ExitCode).IsEqualTo(0);
            var interactive = await Run(directory, ["interactive"], "user add repl-user\nservice\nexit\n");
            await Assert.That(interactive.Output).Contains("moved to the server");
            using var afterInteractive = await store.LoadAsync();
            await Assert.That(afterInteractive.Users.UserDict.ContainsKey("repl-user")).IsTrue();
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UserCreationAndListingUseSqliteAcrossProcesses()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-users-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var added = await Task.WhenAll(Run(directory, ["user", "add", "alice"]), Run(directory, ["user", "add", "bob"]));
            foreach (var (ExitCode, Output) in added)
                await Assert.That(ExitCode).IsEqualTo(0);
            var list = await Run(directory, ["user", "list", "--names-only"]);
            await Assert.That(list.ExitCode).IsEqualTo(0);
            await Assert.That(list.Output).Contains("alice");
            await Assert.That(list.Output).Contains("bob");
            var duplicate = await Run(directory, ["user", "add", "alice"]);
            await Assert.That(duplicate.Output).Contains("already exists");
            var group = await Run(directory, ["group", "add", "alpha", "--owner", "alice"]);
            await Assert.That(group.ExitCode).IsEqualTo(0);
            await store.ExecuteWriteAsync((snapshot, _) =>
            {
                snapshot.Settings.ApiRequestConcurrency = 0;
                return Task.FromResult(0);
            });
            var failedPull = await Run(directory, ["group", "pull"]);
            await Assert.That(failedPull.ExitCode).IsNotEqualTo(0);
            await Assert.That(failedPull.Output).Contains("ArgumentOutOfRangeException");
            await store.ExecuteWriteAsync((snapshot, _) =>
            {
                snapshot.Settings.ApiRequestConcurrency = 4;
                return Task.FromResult(0);
            });
            var invalidEdit = await Run(directory, ["group", "edit", "alpha", "--owner", "missing"]);
            await Assert.That(invalidEdit.ExitCode).IsNotEqualTo(0);
            using (var afterInvalidEdit = await store.LoadAsync())
                await Assert.That(afterInvalidEdit.Nodes.Groups["alpha"].OwnerId).IsEqualTo(afterInvalidEdit.Users.UserDict["alice"].Id);
            var editedGroup = await Run(directory, ["group", "edit", "alpha", "--owner", "bob"]);
            await Assert.That(editedGroup.ExitCode).IsEqualTo(0);
            using (var afterEdit = await store.LoadAsync())
                await Assert.That(afterEdit.Nodes.Groups["alpha"].OwnerId).IsEqualTo(afterEdit.Users.UserDict["bob"].Id);
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            using (var notForced = await store.LoadAsync())
                await Assert.That(notForced.Nodes.Groups["alpha"].OwnerId).IsEqualTo(notForced.Users.UserDict["bob"].Id);
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "alpha", "--force"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "disown-groups", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            using (var disowned = await store.LoadAsync())
                await Assert.That(disowned.Nodes.Groups["alpha"].OwnerId).IsNull();
            await Assert.That((await Run(directory, ["group", "edit", "alpha", "--owner", "alice"])).ExitCode).IsEqualTo(0);
            var node = await Run(directory, ["node", "add", "alpha", "node1", "example.com", "8388", "--owner", "alice"]);
            await Assert.That(node.ExitCode).IsEqualTo(0);
            var edited = await Run(directory, ["node", "edit", "alpha", "node1", "--host", "new.example.com", "--owner", "bob", "--add-tags", "fast"]);
            await Assert.That(edited.ExitCode).IsEqualTo(0);
            var annotations = await Run(directory, ["node", "list-annotations", "alpha"]);
            await Assert.That(annotations.ExitCode).IsEqualTo(0);
            await Assert.That(annotations.Output).Contains("bob");
            await Assert.That(annotations.Output).Contains("fast");
            var groupList = await Run(directory, ["group", "list", "--names-only"]);
            var nodeList = await Run(directory, ["node", "list", "--names-only"]);
            await Assert.That(groupList.Output).Contains("alpha");
            await Assert.That(nodeList.Output).Contains("node1");
            var invalid = await Run(directory, ["user", "add-credential", "bob", "aes-256-gcm", "password", "alpha", "missing"]);
            await Assert.That(invalid.ExitCode).IsNotEqualTo(0);
            using (var afterInvalid = await store.LoadAsync())
                await Assert.That(afterInvalid.Users.UserDict["bob"].Memberships.ContainsKey("alpha")).IsFalse();
            var joined = await Run(directory, ["user", "join", "bob", "alpha"]);
            await Assert.That(joined.ExitCode).IsEqualTo(0);
            using (var afterJoin = await store.LoadAsync())
                await Assert.That(afterJoin.Users.UserDict["bob"].Memberships.ContainsKey("alpha")).IsTrue();
            var left = await Run(directory, ["user", "leave", "bob", "alpha"]);
            await Assert.That(left.ExitCode).IsEqualTo(0);
            using (var afterLeave = await store.LoadAsync())
                await Assert.That(afterLeave.Users.UserDict["bob"].Memberships.ContainsKey("alpha")).IsFalse();
            await Assert.That((await Run(directory, ["group", "add-users", "missing", "bob"])).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add-users", "alpha", "bob"])).ExitCode).IsEqualTo(0);
            using (var groupAdded = await store.LoadAsync())
                await Assert.That(groupAdded.Users.UserDict["bob"].Memberships.ContainsKey("alpha")).IsTrue();
            await Assert.That((await Run(directory, ["group", "remove-users", "alpha", "--all-users"])).ExitCode).IsEqualTo(0);
            using (var groupRemoved = await store.LoadAsync())
                await Assert.That(groupRemoved.Users.UserDict["bob"].Memberships.ContainsKey("alpha")).IsFalse();
            var credential = await Run(directory, ["user", "add-credential", "alice", "aes-256-gcm", "password", "alpha"]);
            await Assert.That(credential.ExitCode).IsEqualTo(0);
            var groupInfo = await Run(directory, ["group", "get", "alpha"]);
            await Assert.That(groupInfo.ExitCode).IsEqualTo(0);
            await Assert.That(groupInfo.Output).Contains("Owner: alice");
            var members = await Run(directory, ["group", "list-users", "alpha"]);
            await Assert.That(members.ExitCode).IsEqualTo(0);
            await Assert.That(members.Output).Contains("alice");
            var psks = await Run(directory, ["group", "list-user-psks", "alpha"]);
            await Assert.That(psks.ExitCode).IsEqualTo(0);
            await Assert.That(psks.Output).Contains("\"alice\": \"password\"");
            await Assert.That((await Run(directory, ["user", "set-data-limit", "alice", "--global", "1024", "--per-group", "512", "--groups", "alpha"])).ExitCode).IsEqualTo(0);
            using (var limits = await store.LoadAsync())
            {
                await Assert.That(limits.Users.UserDict["alice"].DataLimitInBytes).IsEqualTo(1024UL);
                await Assert.That(limits.Users.UserDict["alice"].Memberships["alpha"].DataLimitInBytes).IsEqualTo(512UL);
            }
            var limitOutput = await Run(directory, ["user", "get-data-limit", "alice"]);
            await Assert.That(limitOutput.ExitCode).IsEqualTo(0);
            await Assert.That(limitOutput.Output).Contains("alpha");
            var usageOutput = await Run(directory, ["user", "get-data-usage", "alice"]);
            await Assert.That(usageOutput.ExitCode).IsEqualTo(0);
            await Assert.That(usageOutput.Output).Contains("alpha");
            await Assert.That((await Run(directory, ["group", "set-data-limit", "alpha", "--global", "2048", "--per-user", "768", "--usernames", "alice"])).ExitCode).IsEqualTo(0);
            using (var groupLimits = await store.LoadAsync())
            {
                await Assert.That(groupLimits.Nodes.Groups["alpha"].DataLimitInBytes).IsEqualTo(2048UL);
                await Assert.That(groupLimits.Users.UserDict["alice"].Memberships["alpha"].DataLimitInBytes).IsEqualTo(768UL);
            }
            var groupLimit = await Run(directory, ["group", "get-data-limit", "alpha"]);
            await Assert.That(groupLimit.ExitCode).IsEqualTo(0);
            await Assert.That(groupLimit.Output).Contains("alpha");
            var groupUsage = await Run(directory, ["group", "get-data-usage", "alpha"]);
            await Assert.That(groupUsage.ExitCode).IsEqualTo(0);
            await Assert.That(groupUsage.Output).Contains("alice");
            var reportDirectory = Path.Combine(directory, "report");
            var report = await Run(directory, ["report", "--csv-outdir", reportDirectory]);
            await Assert.That(report.ExitCode).IsEqualTo(0);
            await Assert.That(report.Output).Contains("alpha");
            await Assert.That(report.Output).Contains("alice");
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(reportDirectory, "data-usage-by-group.csv"))).Contains("alpha");
            await Assert.That(await File.ReadAllTextAsync(Path.Combine(reportDirectory, "data-usage-by-user.csv"))).Contains("alice");
            var invalidReport = await Run(directory, ["report", "--csv-outdir", Path.Combine(directory, "data.db")]);
            await Assert.That(invalidReport.ExitCode).IsNotEqualTo(0);
            await Assert.That(invalidReport.Output).Contains("Error when saving CSV");
            var ssLinks = await Run(directory, ["user", "get-ss-links", "alice"]);
            await Assert.That(ssLinks.ExitCode).IsEqualTo(0);
            await Assert.That(ssLinks.Output).Contains("ss://");
            await Assert.That(ssLinks.Output).Contains("new.example.com:8388");
            var settings = await Run(directory, ["settings", "set", "--api-server-base-url", "https://example.com", "--api-server-secret-path", "private"]);
            await Assert.That(settings.ExitCode).IsEqualTo(0);
            var links = await Run(directory, ["online-config", "get-links", "alice"]);
            await Assert.That(links.ExitCode).IsEqualTo(0);
            await Assert.That(links.Output).Contains("https://example.com/private/sip008/");
            await Assert.That((await Run(directory, ["online-config", "generate", "alice"])).ExitCode).IsNotEqualTo(0);
            using var snapshot = await store.LoadAsync();
            await Assert.That(snapshot.Users.UserDict.Count).IsEqualTo(2);
            await Assert.That(snapshot.Users.UserDict["alice"].Memberships["alpha"].Password).IsEqualTo("password");
            await Assert.That(snapshot.Nodes.Groups["alpha"].OwnerId).IsEqualTo(snapshot.Users.UserDict["alice"].Id);
            await Assert.That(snapshot.Nodes.Groups["alpha"].NodeDict["node1"].OwnerId).IsEqualTo(snapshot.Users.UserDict["bob"].Id);
            await Assert.That(snapshot.Nodes.Groups["alpha"].NodeDict["node1"].Host).IsEqualTo("new.example.com");
            await Assert.That(snapshot.Nodes.Groups["alpha"].NodeDict["node1"].Tags).Contains("fast");
            var credentials = await Run(directory, ["user", "list-credentials", "--usernames", "alice"]);
            await Assert.That(credentials.ExitCode).IsEqualTo(0);
            await Assert.That(credentials.Output).Contains("password");
            await Assert.That((await Run(directory, ["user", "remove-credentials", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            using (var afterRemoval = await store.LoadAsync())
                await Assert.That(afterRemoval.Users.UserDict["alice"].Memberships["alpha"].HasCredential).IsFalse();
            await Assert.That((await Run(directory, ["group", "add-credential", "alpha", "aes-256-gcm", "group-password", "alice"])).ExitCode).IsEqualTo(0);
            using (var groupCredential = await store.LoadAsync())
                await Assert.That(groupCredential.Users.UserDict["alice"].Memberships["alpha"].Password).IsEqualTo("group-password");
            await Assert.That((await Run(directory, ["group", "generate-credentials", "alpha", "aes-256-gcm", "alice", "--force"])).ExitCode).IsEqualTo(0);
            using (var generatedCredential = await store.LoadAsync())
                await Assert.That(generatedCredential.Users.UserDict["alice"].Memberships["alpha"].Password).IsNotEqualTo("group-password");
            await Assert.That((await Run(directory, ["group", "remove-credentials", "alpha", "alice"])).ExitCode).IsEqualTo(0);
            using (var removedCredential = await store.LoadAsync())
                await Assert.That(removedCredential.Users.UserDict["alice"].Memberships["alpha"].HasCredential).IsFalse();
            var outlineInfo = await Run(directory, ["outline-server", "get", "alpha"]);
            await Assert.That(outlineInfo.ExitCode).IsNotEqualTo(0);
            await Assert.That(outlineInfo.Output).Contains("not linked");
            var missingOutline = await Run(directory, ["outline-server", "add", "missing", "invalid"]);
            await Assert.That(missingOutline.ExitCode).IsNotEqualTo(0);
            await Assert.That(missingOutline.Output).Contains("missing");
            var unsetOutline = await Run(directory, ["outline-server", "set", "alpha", "--name", "new-name"]);
            await Assert.That(unsetOutline.ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add-credential", "alpha", "aes-256-gcm", "password", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["outline-server", "remove", "alpha", "--remove-creds"])).ExitCode).IsEqualTo(0);
            using (var afterOutlineRemoval = await store.LoadAsync())
                await Assert.That(afterOutlineRemoval.Users.UserDict["alice"].Memberships["alpha"].HasCredential).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "Nodes.json"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UserLeaveAllRemovesOnlyNonPublicMemberships()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-leave-all-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Nodes.AddGroup("joined");
                snapshot.Nodes.AddGroup("not-joined");
                snapshot.Nodes.AddGroup("shared");
                snapshot.Nodes.Groups["shared"].IsPublic = true;
                snapshot.Users.UserDict.Add("alice", new User
                {
                    BytesUsed = 65,
                    Memberships =
                    {
                        ["joined"] = new MemberInfo { BytesUsed = 20 },
                        ["obsolete"] = new MemberInfo { BytesUsed = 10 },
                        ["shared"] = new MemberInfo("aes-256-gcm", "fixture-password") { BytesUsed = 35 },
                    },
                });
                await store.SaveAsync(snapshot);
            }

            var args = new[] { "user", "leave", "alice", "--all-groups" };
            await Assert.That((await Run(directory, args)).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, args)).ExitCode).IsEqualTo(0);
            using var updated = await store.LoadAsync();
            var user = updated.Users.UserDict["alice"];
            await Assert.That(user.Memberships.Count).IsEqualTo(1);
            await Assert.That(user.Memberships["shared"].Password).IsEqualTo("fixture-password");
            await Assert.That(user.BytesUsed).IsEqualTo(35UL);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UserLeaveAllReportsUnknownUserEvenWhenThereAreNoPrivateGroups()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-leave-all-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await Assert.That((await Run(directory, ["group", "add", "shared", "--type", "public"])).ExitCode).IsEqualTo(0);
            var result = await Run(directory, ["user", "leave", "missing", "--all-groups"]);
            await Assert.That(result.ExitCode).IsNotEqualTo(0);
            await Assert.That(result.Output).Contains("User not found: missing");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RenameAndRemoveKeepGroupsNodesAndMembershipsConsistent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-rename-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await Run(directory, ["user", "add", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "add", "alpha", "one", "example.com", "8388"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "join", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "rename", "alpha", "beta"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "rename", "beta", "one", "two"])).ExitCode).IsEqualTo(0);
            using (var renamed = await store.LoadAsync())
            {
                await Assert.That(renamed.Users.UserDict["alice"].Memberships.ContainsKey("beta")).IsTrue();
                await Assert.That(renamed.Nodes.Groups["beta"].NodeDict.ContainsKey("two")).IsTrue();
                await Assert.That(renamed.Nodes.Groups.ContainsKey("alpha")).IsFalse();
            }
            await Assert.That((await Run(directory, ["node", "deactivate", "beta", "two"])).ExitCode).IsEqualTo(0);
            using (var deactivated = await store.LoadAsync())
                await Assert.That(deactivated.Nodes.Groups["beta"].NodeDict["two"].Deactivated).IsTrue();
            await Assert.That((await Run(directory, ["node", "activate", "beta", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var activated = await store.LoadAsync())
                await Assert.That(activated.Nodes.Groups["beta"].NodeDict["two"].Deactivated).IsFalse();
            await Assert.That((await Run(directory, ["node", "add-tags", "fast", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var tagged = await store.LoadAsync())
                await Assert.That(tagged.Nodes.Groups["beta"].NodeDict["two"].Tags).Contains("fast");
            await Assert.That((await Run(directory, ["node", "remove-tags", "FAST", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var untagged = await store.LoadAsync())
                await Assert.That(untagged.Nodes.Groups["beta"].NodeDict["two"].Tags.Count).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "set-owner", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var owned = await store.LoadAsync())
                await Assert.That(owned.Nodes.Groups["beta"].NodeDict["two"].OwnerId).IsEqualTo(owned.Users.UserDict["alice"].Id);
            await Assert.That((await Run(directory, ["node", "unset-owner", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var unowned = await store.LoadAsync())
                await Assert.That(unowned.Nodes.Groups["beta"].NodeDict["two"].OwnerId).IsNull();
            await Assert.That((await Run(directory, ["user", "own-nodes", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var ownedAgain = await store.LoadAsync())
                await Assert.That(ownedAgain.Nodes.Groups["beta"].NodeDict["two"].OwnerId).IsEqualTo(ownedAgain.Users.UserDict["alice"].Id);
            var (ExitCode, Output) = await Run(directory, ["user", "list-owned-nodes", "alice"]);
            await Assert.That(ExitCode).IsEqualTo(0);
            await Assert.That(Output).Contains("two");
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "beta"])).ExitCode).IsEqualTo(0);
            var ownedGroups = await Run(directory, ["user", "list-owned-groups", "alice"]);
            await Assert.That(ownedGroups.ExitCode).IsEqualTo(0);
            await Assert.That(ownedGroups.Output).Contains("beta");
            await Assert.That((await Run(directory, ["user", "disown-nodes", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            using (var disownedAgain = await store.LoadAsync())
                await Assert.That(disownedAgain.Nodes.Groups["beta"].NodeDict["two"].OwnerId).IsNull();
            await Assert.That((await Run(directory, ["node", "remove", "beta", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "remove", "beta"])).ExitCode).IsEqualTo(0);
            using var removed = await store.LoadAsync();
            await Assert.That(removed.Users.UserDict["alice"].Memberships.Count).IsEqualTo(0);
            await Assert.That(removed.Nodes.Groups.Count).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task UserRenameAndRemovalPreserveOrClearRelatedRecords()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-user-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await Run(directory, ["user", "add", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add", "alpha", "--owner", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "add", "alpha", "one", "example.com", "8388", "--owner", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "join", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            using (var snapshot = await store.LoadAsync())
            {
                snapshot.Bot = new BotData { ChatAssociations = { [42] = snapshot.Users.UserDict["alice"].Id } };
                await store.SaveAsync(snapshot);
            }
            await Assert.That((await Run(directory, ["user", "rename", "alice", "alicia"])).ExitCode).IsEqualTo(0);
            using (var renamed = await store.LoadAsync())
            {
                await Assert.That(renamed.Users.UserDict["alicia"].Memberships.ContainsKey("alpha")).IsTrue();
                await Assert.That(renamed.Bot!.ChatAssociations[42]).IsEqualTo(renamed.Users.UserDict["alicia"].Id);
            }
            await Assert.That((await Run(directory, ["user", "remove", "alicia"])).ExitCode).IsEqualTo(0);
            using var removed = await store.LoadAsync();
            await Assert.That(removed.Users.UserDict.Count).IsEqualTo(0);
            await Assert.That(removed.Nodes.Groups["alpha"].OwnerId).IsNull();
            await Assert.That(removed.Nodes.Groups["alpha"].NodeDict["one"].OwnerId).IsNull();
            await Assert.That(removed.Bot!.ChatAssociations.Count).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task CommandsUseSqliteWithoutAnOption()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-default-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await Assert.That((await Run(directory, ["user", "add", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "join", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "leave", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "add-credential", "alice", "aes-256-gcm", "password", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "add", "alpha", "one", "example.com", "8388"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "edit", "alpha", "one", "--host", "new.example.com", "--owner", "alice"])).ExitCode).IsEqualTo(0);
            var (ExitCode, Output) = await Run(directory, ["node", "list"]);
            await Assert.That(Output).Contains("new.example.com");
            await Assert.That((await Run(directory, ["group", "rename", "alpha", "beta"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "rename", "beta", "one", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "remove", "beta", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "remove", "beta"])).ExitCode).IsEqualTo(0);
            var users = await Run(directory, ["user", "list", "--names-only"]);
            await Assert.That(users.Output).Contains("alice");
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "data.db"))).IsTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task SqliteSettingsRefuseUnmigratedData()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "Users.json"), "{}");
            var (ExitCode, Output) = await Run(directory, ["settings", "get"]);
            await Assert.That(ExitCode).IsNotEqualTo(0);
            await Assert.That(Output).Contains("migrate-json");
            await Assert.That(File.Exists(Path.Combine(directory, "data.db"))).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<(int ExitCode, string Output)> Run(string directory, string[] arguments, string? input = null)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Name;
        var dll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "ShadowsocksUriGenerator.CLI", configuration, "ss-uri-gen.dll"));
        var info = new ProcessStartInfo("dotnet") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        info.ArgumentList.Add(dll);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Failed to start CLI.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (input is not null)
            await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, (await stdout) + (await stderr));
    }
}
