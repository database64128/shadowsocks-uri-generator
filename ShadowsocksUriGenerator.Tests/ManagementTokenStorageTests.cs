using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class ManagementTokenStorageTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private sealed class Database : IAsyncDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Environment.CurrentDirectory, $"storage-tests-{Guid.NewGuid():N}");
        public string PathName => Path.Combine(DirectoryPath, ApplicationDatabase.DefaultFileName);
        public SnapshotStore Store { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(DirectoryPath);
            Store = await ApplicationDatabase.OpenAsync(DirectoryPath);
        }

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
        }
    }

    private static async Task SeedAsync(SnapshotStore store)
    {
        await store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Users.UserDict.Add("alice", new User { Uuid = "alice-id" });
            snapshot.Users.UserDict.Add("bob", new User { Uuid = "bob-id" });
            snapshot.Bot = new BotData { ChatAssociations = { [42] = "alice-id" } };
            return Task.FromResult(true);
        });
    }

    [Test]
    public async Task FreshCrudPersistsAndRejectsDuplicateAndInvalidHashes()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        await Assert.That(await tokens.CreateAsync("missing", "one", HashA)).IsEqualTo(ManagementTokenStatus.UserNotFound);
        await Assert.That(() => tokens.CreateAsync("alice", "one", HashA.ToUpperInvariant())).Throws<ArgumentException>();
        await Assert.That(() => tokens.CreateAsync("alice", "one", "plaintext")).Throws<ArgumentException>();
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashB)).IsEqualTo(ManagementTokenStatus.DuplicateName);
        await Assert.That(await tokens.CreateAsync("bob", "two", HashA)).IsEqualTo(ManagementTokenStatus.DuplicateHash);
        var reopened = await ApplicationDatabase.OpenAsync(db.DirectoryPath);
        var persisted = new ManagementTokenStore(reopened);
        await Assert.That((await persisted.ListAsync("alice")).Value!).IsEquivalentTo(new[] { "one" });
        await Assert.That((await persisted.ExecuteAuthorizedAsync(HashA, (_, user, _) => Task.FromResult((user, false)))).Value).IsEqualTo("alice");
        await Assert.That(await persisted.RevokeAsync("alice", "one")).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await persisted.RevokeAsync("alice", "one")).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        await Assert.That((await persisted.ExecuteAuthorizedAsync(HashA, (_, _, _) => Task.FromResult((true, false)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
    }

    [Test]
    public async Task UpgradeRetainsDataAndDoesNotApproveExistingLinks()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        await using (var connection = new SqliteConnection($"Data Source={db.PathName};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE ManagementTokens; DROP TABLE TelegramApprovals; UPDATE Revisions SET SchemaVersion=1 WHERE Id=1";
            await command.ExecuteNonQueryAsync();
        }
        var upgraded = await ApplicationDatabase.OpenAsync(db.DirectoryPath);
        using (var snapshot = await upgraded.LoadAsync())
        {
            await Assert.That(snapshot.Users.UserDict.ContainsKey("alice")).IsTrue();
            await Assert.That(snapshot.Bot!.ChatAssociations[42]).IsEqualTo("alice-id");
        }
        var tokens = new ManagementTokenStore(upgraded);
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await using var verify = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await verify.OpenAsync();
        await using var read = verify.CreateCommand();
        read.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await read.ExecuteScalarAsync())).IsEqualTo(2);
    }

    [Test]
    public async Task ApprovalIsBoundToLiveAssociationAndDeletionButSurvivesRename()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        var telegram = new TelegramStore(db.Store);
        await Assert.That((await telegram.ExecuteApprovedAsync(42, (_, uuid, _) => Task.FromResult((uuid, false)))).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        await Assert.That(await telegram.ExecuteWithApprovedAssociationsAsync((_, associations, _) => Task.FromResult((associations.Count, false)))).IsEqualTo(0);
        await Assert.That((await telegram.ApplyOwnedDetailedAsync(42, (manager, user) => manager.CreateGroup(user, "g"))).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        await Assert.That(await telegram.ApplyOwnedAsync(42, (manager, user) => manager.CreateGroup(user, "g"))).IsNull();
        await Assert.That(await tokens.CreateForTelegramAsync(42, "one", HashA)).IsEqualTo(ManagementTokenStatus.Unapproved);
        await Assert.That(await tokens.SetTelegramApprovalAsync(42, "bob", true)).IsEqualTo(ManagementTokenStatus.NotLinked);
        await Assert.That(await tokens.SetTelegramApprovalAsync(42, "alice", true)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That((await telegram.ExecuteApprovedAsync(42, (_, uuid, _) => Task.FromResult((uuid, false)))).Value).IsEqualTo("alice-id");
        await Assert.That(await telegram.ExecuteWithApprovedAssociationsAsync((_, associations, _) => Task.FromResult((associations[42], false)))).IsEqualTo("alice-id");
        await Assert.That(await tokens.CreateForTelegramAsync(42, "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await telegram.ApplyOwnedAsync(42, (manager, user) => manager.CreateGroup(user, "g"))).IsEqualTo(OwnedResourceResult.Success);
        await db.Store.ExecuteWriteAsync((snapshot, _) =>
        {
            var alice = snapshot.Users.UserDict["alice"];
            snapshot.Users.UserDict.Remove("alice");
            snapshot.Users.UserDict.Add("renamed", alice);
            return Task.FromResult(true);
        });
        await Assert.That((await tokens.ListForTelegramAsync(42)).Value!).IsEquivalentTo(new[] { "one" });
        await Assert.That((await tokens.ExecuteAuthorizedAsync(HashA, (_, user, _) => Task.FromResult((user, false)))).Value).IsEqualTo("renamed");
        await Assert.That(await telegram.UnlinkAsync(42)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkAsync(42, "alice-id")).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        await Assert.That(await telegram.ExecuteWithApprovedAssociationsAsync((_, associations, _) => Task.FromResult((associations.Count, false)))).IsEqualTo(0);
        await Assert.That(await tokens.SetTelegramApprovalAsync(42, "renamed", true)).IsEqualTo(ManagementTokenStatus.Success);
        await db.Store.ExecuteWriteAsync((snapshot, _) => { snapshot.Users.UserDict.Remove("renamed"); return Task.FromResult(true); });
        await Assert.That((await tokens.ExecuteAuthorizedAsync(HashA, (_, _, _) => Task.FromResult((true, false)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        await db.Store.ExecuteWriteAsync((snapshot, _) => { snapshot.Users.UserDict.Add("renamed", new User { Uuid = "alice-id" }); return Task.FromResult(true); });
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
    }

    [Test]
    public async Task AmbiguousUserIdsDenyAuthenticationAndAdministration()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await db.Store.ExecuteWriteAsync((snapshot, _) => { snapshot.Users.UserDict["bob"].Uuid = "ALICE-ID"; return Task.FromResult(true); });
        await Assert.That(await tokens.CreateAsync("alice", "two", HashB)).IsEqualTo(ManagementTokenStatus.AmbiguousUser);
        await Assert.That(await tokens.SetTelegramApprovalAsync(42, "alice", true)).IsEqualTo(ManagementTokenStatus.AmbiguousUser);
        await Assert.That(await new TelegramStore(db.Store).LinkAsync(43, "alice-id")).IsEqualTo(TelegramAssociationResult.AmbiguousUser);
        await Assert.That((await tokens.ExecuteAuthorizedAsync(HashA, (_, _, _) => Task.FromResult((true, false)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        await db.Store.ExecuteWriteAsync((snapshot, _) => { snapshot.Users.UserDict.Remove("alice"); return Task.FromResult(true); });
        await Assert.That((await tokens.ExecuteAuthorizedAsync(HashA, (_, _, _) => Task.FromResult((true, false)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
    }

    [Test]
    public async Task ConcurrentDuplicateCreationAndRevocationAreSerialized()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        var attempts = await Task.WhenAll(Task.Run(() => tokens.CreateAsync("alice", "one", HashA)), Task.Run(() => tokens.CreateAsync("bob", "two", HashA)));
        await Assert.That(attempts.Count(x => x == ManagementTokenStatus.Success)).IsEqualTo(1);
        await Assert.That(attempts.Count(x => x == ManagementTokenStatus.DuplicateHash)).IsEqualTo(1);
        var owner = attempts[0] == ManagementTokenStatus.Success ? "alice" : "bob";
        var name = owner == "alice" ? "one" : "two";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mutation = Task.Run(() => tokens.ExecuteAuthorizedAsync(HashA, async (snapshot, user, _) =>
        {
            entered.SetResult();
            await release.Task;
            snapshot.Users.UserDict[user].AddBytesUsed(3);
            return (true, true);
        }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = Task.Run(() => tokens.RevokeAsync(owner, name));
        await Task.Delay(100);
        release.SetResult();
        await Assert.That((await mutation).Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await revoke).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That((await tokens.ExecuteAuthorizedAsync(HashA, (_, _, _) => Task.FromResult((true, true)))).Status).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        using var snapshot = await db.Store.LoadAsync();
        await Assert.That(snapshot.Users.UserDict[owner].BytesUsed).IsEqualTo(3UL);
    }

    [Test]
    public async Task AuthorizedReadDoesNotWaitForWalWriter()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() => db.Store.ExecuteWriteAsync(async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
            return true;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var read = await Task.Run(() => tokens.ReadAuthorizedAsync(HashA, (_, user) => user)).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(read.Value).IsEqualTo("alice");
        }
        finally
        {
            release.TrySetResult();
            await writer;
        }
    }

    [Test]
    public async Task StaleSnapshotsCannotUndoCredentialMutations()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        using var stale = await db.Store.LoadAsync();
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        stale.Users.UserDict.Remove("alice");
        await Assert.That(() => db.Store.SaveAsync(stale)).Throws<DbUpdateConcurrencyException>();
        await Assert.That((await tokens.ListAsync("alice")).Value!).IsEquivalentTo(new[] { "one" });
    }

    [Test]
    public async Task FailedUpgradeRollsBackSchemaAndData()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        await using var connection = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE ManagementTokens; DROP TABLE TelegramApprovals; CREATE TABLE TelegramApprovals (Id INTEGER); UPDATE Revisions SET SchemaVersion=1 WHERE Id=1";
        await command.ExecuteNonQueryAsync();
        await Assert.That(() => db.Store.UpgradeAsync()).Throws<SqliteException>();
        command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(1);
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ManagementTokens'";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(0);
        command.CommandText = "SELECT COUNT(*) FROM Users";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(2);
    }

    [Test]
    public async Task ApprovalRevocationSerializesWithBotAccess()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store);
        var telegram = new TelegramStore(db.Store);
        await tokens.SetTelegramApprovalAsync(42, "alice", true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(() => telegram.ExecuteApprovedAsync(42, async (snapshot, _, _) =>
        {
            entered.SetResult();
            await release.Task;
            snapshot.Users.UserDict["alice"].AddBytesUsed(4);
            return (true, true);
        }));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var revoke = Task.Run(() => tokens.SetTelegramApprovalAsync(42, "alice", false));
        await Task.Delay(100);
        release.SetResult();
        await Assert.That((await operation).Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await revoke).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That((await telegram.ExecuteApprovedAsync(42, (_, _, _) => Task.FromResult((true, true)))).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        using var snapshot = await db.Store.LoadAsync();
        await Assert.That(snapshot.Users.UserDict["alice"].BytesUsed).IsEqualTo(4UL);
    }

    [Test]
    public async Task DatabaseEnforcesHashFormatAndUniqueness()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        await Assert.That(await new ManagementTokenStore(db.Store).CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await using var connection = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Hash FROM ManagementTokens";
        await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo(HashA);
        command.CommandText = "INSERT INTO ManagementTokens (UserUuid, Name, Hash) VALUES ('bob-id', 'two', 'not-a-hash')";
        await Assert.That(() => command.ExecuteNonQueryAsync()).Throws<SqliteException>();
        command.CommandText = $"INSERT INTO ManagementTokens (UserUuid, Name, Hash) VALUES ('bob-id', 'two', '{HashA}')";
        await Assert.That(() => command.ExecuteNonQueryAsync()).Throws<SqliteException>();
    }
}
