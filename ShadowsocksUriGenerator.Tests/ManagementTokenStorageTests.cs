using Microsoft.Data.Sqlite;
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
        public StorageDatabase Store { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(DirectoryPath);
            Store = await ApplicationDatabase.OpenAsync(DirectoryPath);
        }

        public async ValueTask DisposeAsync()
        {
            await Task.CompletedTask;
            if (Directory.Exists(DirectoryPath)) TestDirectory.Delete(DirectoryPath, true);
        }
    }

    private static async Task SeedAsync(StorageDatabase store)
    {
        await store.WriteAsync(db =>
        {
            db.Users.AddRange(
                new UserRecord { Name = "alice", Id = 1, DeliverySecret = "alice-id" },
                new UserRecord { Name = "bob", Id = 2, DeliverySecret = "bob-id" });
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = 1 });
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task FreshCrudPersistsAndRejectsDuplicateAndInvalidHashes()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        await Assert.That(await tokens.CreateAsync("missing", "one", HashA)).IsEqualTo(ManagementTokenStatus.UserNotFound);
        await Assert.That(() => tokens.CreateAsync("alice", "one", HashA.ToUpperInvariant())).Throws<ArgumentException>();
        await Assert.That(() => tokens.CreateAsync("alice", "one", "plaintext")).Throws<ArgumentException>();
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashB)).IsEqualTo(ManagementTokenStatus.DuplicateName);
        await Assert.That(await tokens.CreateAsync("bob", "two", HashA)).IsEqualTo(ManagementTokenStatus.DuplicateHash);
        var reopened = await ApplicationDatabase.OpenAsync(db.DirectoryPath);
        var persisted = new ManagementTokenStore(reopened.Options);
        var owned = new OwnedResourceDatabase(reopened.Options);
        await Assert.That((await persisted.ListAsync("alice")).Value!).IsEquivalentTo(["one"]);
        await Assert.That((await owned.ResolveBearerAsync(HashA))?.Name).IsEqualTo("alice");
        await Assert.That(await persisted.RevokeAsync("alice", "one")).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await persisted.RevokeAsync("alice", "one")).IsEqualTo(ManagementTokenStatus.TokenNotFound);
        await Assert.That(await owned.ResolveBearerAsync(HashA)).IsNull();
    }

    [Test]
    public async Task ExistingLinkedUsersCanManageTokensWithoutBotSettings()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);

        var tokens = new ManagementTokenStore(db.Store.Options);
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.CreateForTelegramAsync(42, "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
    }

    [Test]
    public async Task ReopeningRetainsDataAndUsesExistingLinksDirectly()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var upgraded = await ApplicationDatabase.OpenAsync(db.DirectoryPath);
        await Assert.That(await upgraded.FindUserAsync("alice")).IsNotNull();
        await Assert.That(await upgraded.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 42))).IsNotNull();
        var tokens = new ManagementTokenStore(upgraded.Options);
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await using var verify = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await verify.OpenAsync();
        await using var read = verify.CreateCommand();
        read.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await read.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
    }

    [Test]
    public async Task AssociationIsAuthorizedDirectlyAndSurvivesRename()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        var telegram = new TelegramStore(db.Store.Options);
        var owned = new OwnedResourceDatabase(db.Store.Options);
        await Assert.That((await telegram.GetLinkedUserAsync(42)).Value!.DeliverySecret).IsEqualTo("alice-id");
        await Assert.That(await tokens.CreateForTelegramAsync(42, "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        var rename = await new AdminDatabase(db.Store.Options).RenameUserAsync("alice", "renamed");
        await Assert.That(rename.Error).IsNull();
        await Assert.That((await tokens.ListForTelegramAsync(42)).Value!).IsEquivalentTo(["one"]);
        await Assert.That((await owned.ResolveBearerAsync(HashA))?.Name).IsEqualTo("renamed");
        await Assert.That(await telegram.UnlinkAsync(42)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That(await telegram.LinkByUserIdAsync(42, 1)).IsEqualTo(TelegramAssociationResult.Success);
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
        await new AdminDatabase(db.Store.Options).RemoveUsersAsync(["renamed"]);
        await Assert.That(await owned.ResolveBearerAsync(HashA)).IsNull();
        await db.Store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Name = "renamed", Id = 3, DeliverySecret = "other-id" });
            return Task.CompletedTask;
        });
        await Assert.That((await tokens.ListForTelegramAsync(42)).Status).IsEqualTo(ManagementTokenStatus.NotLinked);
    }

    [Test]
    public async Task DuplicateDeliverySecretDoesNotBreakUserIdManagementTokenAuth()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        var owned = new OwnedResourceDatabase(db.Store.Options);

        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await db.Store.ExecuteAsync(context => context.Users.Where(x => x.Name == "bob")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeliverySecret, "alice-id")));
        await Assert.That(await tokens.CreateAsync("alice", "two", HashB)).IsEqualTo(ManagementTokenStatus.Success);

        var resolvedA = await owned.ResolveBearerAsync(HashA);
        var resolvedB = await owned.ResolveBearerAsync(HashB);
        await Assert.That(resolvedA?.Id).IsEqualTo(1);
        await Assert.That(resolvedA?.Name).IsEqualTo("alice");
        await Assert.That(resolvedB?.Id).IsEqualTo(1);
        await Assert.That(resolvedB?.Name).IsEqualTo("alice");

        await new AdminDatabase(db.Store.Options).RemoveUsersAsync(["alice"]);
        await Assert.That(await owned.ResolveBearerAsync(HashA)).IsNull();
        await Assert.That(await owned.ResolveBearerAsync(HashB)).IsNull();
    }

    [Test]
    public async Task ConcurrentDuplicateCreationAndRevocationAreSerialized()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        var owned = new OwnedResourceDatabase(db.Store.Options);
        var attempts = await Task.WhenAll(Task.Run(() => tokens.CreateAsync("alice", "one", HashA)), Task.Run(() => tokens.CreateAsync("bob", "two", HashA)));
        await Assert.That(attempts.Count(x => x == ManagementTokenStatus.Success)).IsEqualTo(1);
        await Assert.That(attempts.Count(x => x == ManagementTokenStatus.DuplicateHash)).IsEqualTo(1);
        var owner = attempts[0] == ManagementTokenStatus.Success ? "alice" : "bob";
        var name = owner == "alice" ? "one" : "two";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerLock = Task.Run(() => db.Store.WriteAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var revoke = Task.Run(() => tokens.RevokeAsync(owner, name));
            await Task.Delay(100);
            await Assert.That(revoke.IsCompleted).IsFalse();
            release.SetResult();
            await writerLock;
            await Assert.That(await revoke).IsEqualTo(ManagementTokenStatus.Success);
            await Assert.That(await owned.ResolveBearerAsync(HashA)).IsNull();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Test]
    public async Task AuthorizedReadDoesNotWaitForWalWriter()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        var owned = new OwnedResourceDatabase(db.Store.Options);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(() => db.Store.WriteAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var read = await Task.Run(() => owned.ResolveBearerAsync(HashA)).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(read?.Name).IsEqualTo("alice");
        }
        finally
        {
            release.TrySetResult();
            await writer;
        }
    }

    [Test]
    public async Task RemovingUserInvalidatesCredentialMutations()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var tokens = new ManagementTokenStore(db.Store.Options);
        var owned = new OwnedResourceDatabase(db.Store.Options);
        await Assert.That(await tokens.CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await new AdminDatabase(db.Store.Options).RemoveUsersAsync(["alice"]);
        await Assert.That(await owned.ResolveBearerAsync(HashA)).IsNull();
        await Assert.That((await tokens.ListAsync("alice")).Status).IsEqualTo(ManagementTokenStatus.UserNotFound);
    }

    [Test]
    public async Task UpgradeFromV4DropsLegacyApprovalsAndKeepsAssociationsUsable()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        await using var connection = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            {TestDatabase.RecreateV14NodesSql}
            CREATE TABLE TelegramApprovals (TelegramUserId INTEGER PRIMARY KEY, UserId INTEGER NOT NULL);
            INSERT INTO TelegramApprovals VALUES (42, 1);
            DROP TRIGGER IF EXISTS TR_Users_PreserveTrafficUserName;
            DROP TABLE SsmUserTrafficSamples;
            DROP TABLE SsmTrafficSamples;
            ALTER TABLE Groups DROP COLUMN IsPublic;
            UPDATE Revisions SET SchemaVersion=4 WHERE Id=1;
            """;
        await command.ExecuteNonQueryAsync();

        await db.Store.UpgradeAsync();

        command.CommandText = "SELECT SchemaVersion FROM Revisions WHERE Id=1";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(StorageDatabase.CurrentSchemaVersion);
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='TelegramApprovals'";
        await Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync())).IsEqualTo(0);
        var linked = await new TelegramStore(db.Store.Options).GetLinkedUserAsync(42);
        await Assert.That(linked.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(linked.Value!.DeliverySecret).IsEqualTo("alice-id");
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
        command.CommandText = "DROP TABLE ManagementTokens; CREATE INDEX IX_ManagementTokens_Hash ON Users(Name); UPDATE Revisions SET SchemaVersion=1 WHERE Id=1";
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
    public async Task UnlinkSerializesWithBotAccess()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        var telegram = new TelegramStore(db.Store.Options);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writerLock = Task.Run(() => db.Store.WriteAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var unlink = Task.Run(() => telegram.UnlinkAsync(42));
            await Task.Delay(100);
            await Assert.That(unlink.IsCompleted).IsFalse();
            release.SetResult();
            await writerLock;
            await Assert.That(await unlink).IsEqualTo(TelegramAssociationResult.Success);
            await Assert.That((await telegram.GetLinkedUserAsync(42)).Status).IsEqualTo(ManagementTokenStatus.NotLinked);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Test]
    public async Task DatabaseEnforcesHashFormatAndUniqueness()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        await SeedAsync(db.Store);
        await Assert.That(await new ManagementTokenStore(db.Store.Options).CreateAsync("alice", "one", HashA)).IsEqualTo(ManagementTokenStatus.Success);
        await using var connection = new SqliteConnection($"Data Source={db.PathName};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Hash FROM ManagementTokens";
        await Assert.That((string)(await command.ExecuteScalarAsync())!).IsEqualTo(HashA);
        command.CommandText = "INSERT INTO ManagementTokens (UserId, Name, Hash) VALUES (2, 'two', 'not-a-hash')";
        await Assert.That(() => command.ExecuteNonQueryAsync()).Throws<SqliteException>();
        command.CommandText = $"INSERT INTO ManagementTokens (UserId, Name, Hash) VALUES (2, 'two', '{HashA}')";
        await Assert.That(() => command.ExecuteNonQueryAsync()).Throws<SqliteException>();
    }
}
