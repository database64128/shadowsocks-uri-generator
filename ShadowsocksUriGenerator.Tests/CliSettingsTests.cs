using ShadowsocksUriGenerator.Storage;
using System.Diagnostics;

namespace ShadowsocksUriGenerator.Tests;

public class CliSettingsTests
{
    [Test]
    public async Task SettingsUseDatabaseAndOtherCommandsCannotFallBackToJson()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-cli-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var (ExitCode, Output) = await Run(directory, ["settings", "set", "--ssm-traffic-retention-days", "42", "--api-server-base-url", "https://example.com/"]);
            await Assert.That(ExitCode).IsEqualTo(0);
            var get = await Run(directory, ["settings", "get"]);
            await Assert.That(get.ExitCode).IsEqualTo(0);
            await Assert.That(get.Output).Contains("https://example.com");
            var store = await ApplicationDatabase.OpenAsync(directory);
            var settings = await store.GetSettingsAsync();
            await Assert.That(settings.SsmTrafficRetentionDays).IsEqualTo(42);
            await Assert.That(settings.ApiServerBaseUrl).IsEqualTo("https://example.com");
            var parallel = await Task.WhenAll(
                Run(directory, ["settings", "set", "--ssm-traffic-retention-days", "99"]),
                Run(directory, ["settings", "set", "--api-server-base-url", "https://new.example.com"]));
            foreach (var result in parallel)
                await Assert.That(result.ExitCode).IsEqualTo(0);
            settings = await store.GetSettingsAsync();
            await Assert.That(settings.SsmTrafficRetentionDays).IsEqualTo(99);
            await Assert.That(settings.ApiServerBaseUrl).IsEqualTo("https://new.example.com");
            await Assert.That((await Run(directory, ["group", "pull"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "deploy"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["outline-server", "rotate-password", "--all"])).ExitCode).IsEqualTo(0);
            var failedRotation = await Run(directory, ["outline-server", "rotate-password", "--groups", "missing"]);
            await Assert.That(failedRotation.ExitCode).IsNotEqualTo(0);
            await Assert.That(failedRotation.Output).Contains("Group missing not found");
            var clearBaseUrl = await Run(directory, ["settings", "set", "--api-server-base-url", ""]);
            await Assert.That(clearBaseUrl.ExitCode).IsEqualTo(0);
            await Assert.That((await store.GetSettingsAsync()).ApiServerBaseUrl).IsEqualTo("");
            var invalidConcurrency = await Run(directory, ["settings", "set", "--api-request-concurrency", "0"]);
            await Assert.That(invalidConcurrency.ExitCode).IsEqualTo(1);
            var denied = await Run(directory, ["service"]);
            await Assert.That(denied.ExitCode).IsNotEqualTo(0);
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "Settings.json"))).IsFalse();
            var help = await Run(directory, ["user", "--help"]);
            await Assert.That(help.ExitCode).IsEqualTo(0);
            var interactive = await Run(directory, ["interactive"], "user add repl-user\nsettings set --api-server-base-url https://repl.example.com/\nexit\n");
            await Assert.That(await store.FindUserAsync("repl-user")).IsNotNull();
            await Assert.That((await store.GetSettingsAsync()).ApiServerBaseUrl).IsEqualTo("https://repl.example.com");
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            await Assert.That(() => new SettingsDatabase(store.Options).SetAsync(x => x.ApiRequestConcurrency = 0)).Throws<InvalidOperationException>();
            await Assert.That(() => store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ApiRequestConcurrency, 0)))).Throws<Microsoft.Data.Sqlite.SqliteException>();
            await store.ExecuteAsync(db => db.Settings.Where(x => x.Id == 1)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ApiRequestConcurrency, 4)));
            var invalidEdit = await Run(directory, ["group", "edit", "alpha", "--owner", "missing"]);
            await Assert.That(invalidEdit.ExitCode).IsNotEqualTo(0);
            var alice = await store.FindUserAsync("alice");
            var bob = await store.FindUserAsync("bob");
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(alice!.Id);
            var editedGroup = await Run(directory, ["group", "edit", "alpha", "--owner", "bob"]);
            await Assert.That(editedGroup.ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(bob!.Id);
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "alpha"])).ExitCode).IsEqualTo(1);
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsEqualTo(bob.Id);
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "alpha", "--force"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["user", "disown-groups", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsNull();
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
            await Assert.That(await store.FindMembershipAsync("bob", "alpha")).IsNull();
            var joined = await Run(directory, ["user", "join", "bob", "alpha"]);
            await Assert.That(joined.ExitCode).IsEqualTo(0);
            await Assert.That(await store.FindMembershipAsync("bob", "alpha")).IsNotNull();
            var left = await Run(directory, ["user", "leave", "bob", "alpha"]);
            await Assert.That(left.ExitCode).IsEqualTo(0);
            await Assert.That(await store.FindMembershipAsync("bob", "alpha")).IsNull();
            await Assert.That((await Run(directory, ["group", "add-users", "missing", "bob"])).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, ["group", "add-users", "alpha", "bob"])).ExitCode).IsEqualTo(0);
            await Assert.That(await store.FindMembershipAsync("bob", "alpha")).IsNotNull();
            await Assert.That((await Run(directory, ["group", "remove-users", "alpha", "--all-users"])).ExitCode).IsEqualTo(0);
            await Assert.That(await store.FindMembershipAsync("bob", "alpha")).IsNull();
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
            alice = await store.FindUserAsync("alice");
            await Assert.That(alice!.DataLimitInBytes).IsEqualTo(1024L);
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.DataLimitInBytes).IsEqualTo(512L);
            var limitOutput = await Run(directory, ["user", "get-data-limit", "alice"]);
            await Assert.That(limitOutput.ExitCode).IsEqualTo(0);
            await Assert.That(limitOutput.Output).Contains("alpha");
            var usageOutput = await Run(directory, ["user", "get-data-usage", "alice"]);
            await Assert.That(usageOutput.ExitCode).IsEqualTo(0);
            await Assert.That(usageOutput.Output).Contains("alpha");
            await Assert.That((await Run(directory, ["group", "set-data-limit", "alpha", "--global", "2048", "--per-user", "768", "--usernames", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindGroupAsync("alpha"))!.DataLimitInBytes).IsEqualTo(2048L);
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.DataLimitInBytes).IsEqualTo(768L);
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
            var unconfiguredLinks = await Run(directory, ["online-config", "get-links", "alice"]);
            await Assert.That(unconfiguredLinks.ExitCode).IsNotEqualTo(0);
            await Assert.That(unconfiguredLinks.Output).DoesNotContain("///swagger/");
            var settings = await Run(directory, ["settings", "set", "--api-server-base-url", "https://example.com/private/"]);
            await Assert.That(settings.ExitCode).IsEqualTo(0);
            var links = await Run(directory, ["online-config", "get-links", "alice"]);
            await Assert.That(links.ExitCode).IsEqualTo(0);
            await Assert.That(links.Output).Contains("https://example.com/private/sip008/");
            await Assert.That(links.Output).Contains("\"baseUrl\":\"https://example.com\"");
            await Assert.That(links.Output).Contains("\"secret\":\"private\"");
            await Assert.That(links.Output).Contains("https://example.com/private/swagger/");
            await Assert.That((await Run(directory, ["online-config", "generate", "alice"])).ExitCode).IsNotEqualTo(0);
            alice = await store.FindUserAsync("alice");
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.Password).IsEqualTo("password");
            var alpha = await store.FindGroupAsync("alpha");
            await Assert.That(alpha!.OwnerUserId).IsEqualTo(alice!.Id);
            var node1 = await store.FindNodeAsync("alpha", "node1");
            await Assert.That(node1!.OwnerUserId).IsEqualTo(bob.Id);
            await Assert.That(node1.Host).IsEqualTo("new.example.com");
            var tags = await store.ReadAsync(db => db.NodeValues.AsNoTracking()
                .Where(x => x.NodeId == node1.Id && !x.IsIdentityPsk)
                .Select(x => x.Value)
                .ToArrayAsync());
            await Assert.That(tags).Contains("fast");
            var credentials = await Run(directory, ["user", "list-credentials", "--usernames", "alice"]);
            await Assert.That(credentials.ExitCode).IsEqualTo(0);
            await Assert.That(credentials.Output).Contains("password");
            await Assert.That((await Run(directory, ["user", "remove-credentials", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            var membership = await store.FindMembershipAsync("alice", "alpha");
            await Assert.That(membership!.Method).IsEqualTo("");
            await Assert.That(membership.Password).IsEqualTo("");
            await Assert.That((await Run(directory, ["group", "add-credential", "alpha", "aes-256-gcm", "group-password", "alice"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.Password).IsEqualTo("group-password");
            await Assert.That((await Run(directory, ["group", "generate-credentials", "alpha", "aes-256-gcm", "alice", "--force"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindMembershipAsync("alice", "alpha"))!.Password).IsNotEqualTo("group-password");
            await Assert.That((await Run(directory, ["group", "remove-credentials", "alpha", "alice"])).ExitCode).IsEqualTo(0);
            membership = await store.FindMembershipAsync("alice", "alpha");
            await Assert.That(membership!.Method).IsEqualTo("");
            await Assert.That(membership.Password).IsEqualTo("");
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
            membership = await store.FindMembershipAsync("alice", "alpha");
            await Assert.That(membership!.Method).IsEqualTo("");
            await Assert.That(membership.Password).IsEqualTo("");
            await Assert.That(File.Exists(Path.Combine(directory, "Users.json"))).IsFalse();
            await Assert.That(File.Exists(Path.Combine(directory, "Nodes.json"))).IsFalse();
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            await store.WriteAsync(db =>
            {
                db.Groups.AddRange(
                    new GroupRecord { Id = 1, Name = "joined" },
                    new GroupRecord { Id = 2, Name = "not-joined" },
                    new GroupRecord { Id = 3, Name = "shared", IsPublic = true });
                db.Users.Add(new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice" });
                db.Memberships.AddRange(
                    new MembershipRecord { UserId = 1, GroupId = 1, RemoteUserName = "alice" },
                    new MembershipRecord { UserId = 1, GroupId = 2, RemoteUserName = "alice" },
                    new MembershipRecord { UserId = 1, GroupId = 3, RemoteUserName = "alice", Method = "aes-256-gcm", Password = "fixture-password" });
                return Task.CompletedTask;
            });

            var args = new[] { "user", "leave", "alice", "--all-groups" };
            await Assert.That((await Run(directory, args)).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, args)).ExitCode).IsEqualTo(0);
            var memberships = await store.ReadAsync(db => db.Memberships.AsNoTracking().Where(x => x.UserId == 1).ToArrayAsync());
            await Assert.That(memberships.Length).IsEqualTo(1);
            var remainingGroupName = await store.ReadAsync(db => db.Groups.AsNoTracking()
                .Where(x => x.Id == memberships[0].GroupId)
                .Select(x => x.Name)
                .SingleAsync());
            await Assert.That(remainingGroupName).IsEqualTo("shared");
            await Assert.That(memberships[0].Password).IsEqualTo("fixture-password");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            var (ExitCode, Output) = await Run(directory, ["user", "leave", "missing", "--all-groups"]);
            await Assert.That(ExitCode).IsNotEqualTo(0);
            await Assert.That(Output).Contains("User not found: missing");
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task NodeCommandsSetPreserveAndClearTcpFastOpen()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var store = await ApplicationDatabase.OpenAsync(directory);
            await Assert.That((await Run(directory, ["group", "add", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "add", "alpha", "one", "example.com", "8388", "--tcp-fast-open", "true"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "edit", "alpha", "one", "--add-tags", "fast"])).ExitCode).IsEqualTo(0);
            var list = await Run(directory, ["node", "list"]);
            await Assert.That(list.Output).Contains("TFO");
            await Assert.That(list.Output).Contains("true");
            await Assert.That((await store.FindNodeAsync("alpha", "one"))!.EndpointVersion).IsEqualTo(0L);
            await Assert.That((await Run(directory, ["node", "edit", "alpha", "one", "--tcp-fast-open", "false"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "list"])).Output).Contains("false");
            await Assert.That((await Run(directory, ["node", "edit", "alpha", "one", "--tcp-fast-open"])).ExitCode).IsNotEqualTo(0);
            await Assert.That((await Run(directory, ["node", "edit", "alpha", "one", "--tcp-fast-open", "true"])).ExitCode).IsEqualTo(0);
            var node = (await store.FindNodeAsync("alpha", "one"))!;
            await Assert.That((node.TcpFastOpen, node.EndpointVersion)).IsEqualTo((true, 2L));
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            var createdNode = await store.FindNodeAsync("alpha", "one");
            await Assert.That(createdNode).IsNotNull();
            await Assert.That(createdNode!.Uuid.Version).IsEqualTo(7);
            await Assert.That((await Run(directory, ["user", "join", "alice", "alpha"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "rename", "alpha", "beta"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["node", "rename", "beta", "one", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That(await store.FindMembershipAsync("alice", "beta")).IsNotNull();
            var renamed = (await store.FindNodeAsync("beta", "two"))!;
            await Assert.That(renamed.Id).IsEqualTo(createdNode.Id);
            await Assert.That(renamed.Uuid).IsEqualTo(createdNode.Uuid);
            await Assert.That(renamed.EndpointVersion).IsEqualTo(0L);
            await Assert.That(await store.FindGroupAsync("alpha")).IsNull();
            await Assert.That((await Run(directory, ["node", "deactivate", "beta", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.Deactivated).IsTrue();
            await Assert.That((await Run(directory, ["node", "activate", "beta", "--all-nodes"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.Deactivated).IsFalse();
            await Assert.That((await Run(directory, ["node", "add-tags", "fast", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            var tags = await store.ReadAsync(db => db.NodeValues.AsNoTracking()
                .Where(x => x.NodeId == createdNode.Id && !x.IsIdentityPsk)
                .Select(x => x.Value)
                .ToArrayAsync());
            await Assert.That(tags).Contains("fast");
            await Assert.That((await Run(directory, ["node", "remove-tags", "fast", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            tags = await store.ReadAsync(db => db.NodeValues.AsNoTracking()
                .Where(x => x.NodeId == createdNode.Id && !x.IsIdentityPsk)
                .Select(x => x.Value)
                .ToArrayAsync());
            await Assert.That(tags.Length).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.EndpointVersion).IsEqualTo(2L);
            var alice = await store.FindUserAsync("alice");
            await Assert.That((await Run(directory, ["node", "set-owner", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.OwnerUserId).IsEqualTo(alice!.Id);
            await Assert.That((await Run(directory, ["node", "unset-owner", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.OwnerUserId).IsNull();
            await Assert.That((await Run(directory, ["user", "own-nodes", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.OwnerUserId).IsEqualTo(alice.Id);
            var (ExitCode, Output) = await Run(directory, ["user", "list-owned-nodes", "alice"]);
            await Assert.That(ExitCode).IsEqualTo(0);
            await Assert.That(Output).Contains("two");
            await Assert.That((await Run(directory, ["user", "own-groups", "alice", "beta"])).ExitCode).IsEqualTo(0);
            var ownedGroups = await Run(directory, ["user", "list-owned-groups", "alice"]);
            await Assert.That(ownedGroups.ExitCode).IsEqualTo(0);
            await Assert.That(ownedGroups.Output).Contains("beta");
            await Assert.That((await Run(directory, ["user", "disown-nodes", "alice", "--all-groups", "--all-nodes"])).ExitCode).IsEqualTo(0);
            await Assert.That((await store.FindNodeAsync("beta", "two"))!.OwnerUserId).IsNull();
            await Assert.That((await Run(directory, ["node", "remove", "beta", "two"])).ExitCode).IsEqualTo(0);
            await Assert.That((await Run(directory, ["group", "remove", "beta"])).ExitCode).IsEqualTo(0);
            await Assert.That(await store.ReadAsync(db => db.Memberships.AsNoTracking().CountAsync(x => x.UserId == alice.Id))).IsEqualTo(0);
            await Assert.That(await store.ReadAsync(db => db.Groups.AsNoTracking().CountAsync())).IsEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            var alice = await store.FindUserAsync("alice");
            await store.WriteAsync(db =>
            {
                db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = alice!.Id });
                return Task.CompletedTask;
            });
            await Assert.That((await Run(directory, ["user", "rename", "alice", "alicia"])).ExitCode).IsEqualTo(0);
            var alicia = await store.FindUserAsync("alicia");
            await Assert.That(await store.FindMembershipAsync("alicia", "alpha")).IsNotNull();
            var association = await store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 42));
            await Assert.That(association.UserId).IsEqualTo(alicia!.Id);
            await Assert.That((await Run(directory, ["user", "remove", "alicia"])).ExitCode).IsEqualTo(0);
            await Assert.That(await store.ReadAsync(db => db.Users.AsNoTracking().CountAsync())).IsEqualTo(0);
            await Assert.That((await store.FindGroupAsync("alpha"))!.OwnerUserId).IsNull();
            await Assert.That((await store.FindNodeAsync("alpha", "one"))!.OwnerUserId).IsNull();
            await Assert.That(await store.ReadAsync(db => db.BotAssociations.AsNoTracking().CountAsync())).IsEqualTo(0);
        }
        finally
        {
            TestDirectory.Delete(directory, recursive: true);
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
            TestDirectory.Delete(directory, recursive: true);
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
            TestDirectory.Delete(directory, recursive: true);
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
