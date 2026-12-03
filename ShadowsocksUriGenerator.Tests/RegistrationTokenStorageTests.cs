using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class RegistrationTokenStorageTests
{
    private sealed class Database : IAsyncDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Environment.CurrentDirectory, $"registration-tests-{Guid.NewGuid():N}");
        public SnapshotStore Store { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(DirectoryPath);
            Store = await ApplicationDatabase.OpenAsync(DirectoryPath);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task RegistrationIsSingleUseAndCreatesAuthorizedManagementAndBotAssociation()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var issued = await tokens.IssueRegistrationAsync();
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(db.DirectoryPath, ApplicationDatabase.DefaultFileName)};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT token_hash, purpose FROM bearer_tokens";
            await using var reader = await command.ExecuteReaderAsync();
            await Assert.That(await reader.ReadAsync()).IsTrue();
            await Assert.That(Convert.ToHexStringLower((byte[])reader.GetValue(0))).IsEqualTo(ManagementToken.HashBearer(issued.Token));
            await Assert.That(reader.GetString(1)).IsEqualTo("registration");
        }
        var result = await tokens.RedeemRegistrationAsync(issued.Token, "alice", 42);
        await Assert.That(result.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(result.UserId > 0).IsTrue();
        await Assert.That(result.ManagementToken).IsNotNull();
        await Assert.That((await tokens.RedeemRegistrationAsync(issued.Token, "another")).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        var authorized = await new ManagementTokenStore(db.Store).ReadAuthorizedAsync(ManagementToken.HashBearer(result.ManagementToken!)!, (_, name) => name);
        await Assert.That(authorized.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(authorized.Value).IsEqualTo("alice");
        var bot = await new TelegramStore(db.Store).ExecuteApprovedAsync(42, (snapshot, secret, _) => Task.FromResult((snapshot.Users.TryGetUserByDeliverySecret(secret, out var user) && user.Value.Id == result.UserId, false)));
        await Assert.That(bot.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(bot.Value).IsTrue();
    }

    [Test]
    public async Task RegistrationAcceptsNamesPreviouslyReservedForStaticFiles()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var issued = await tokens.IssueRegistrationAsync();
        var result = await tokens.RedeemRegistrationAsync(issued.Token, "CON");
        await Assert.That(result.Status).IsEqualTo(RegistrationTokenStatus.Success);
        using var snapshot = await db.Store.LoadAsync();
        await Assert.That(snapshot.Users.UserDict.ContainsKey("CON")).IsTrue();
    }

    [Test]
    public async Task PurposeExpiryAndConflictsDoNotConsumeValidTokens()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var clock = new Clock();
        var tokens = new RegistrationTokenStore(db.Store, clock);
        var aliceToken = await tokens.IssueRegistrationAsync();
        var alice = await tokens.RedeemRegistrationAsync(aliceToken.Token, "alice", 42);
        var pending = await tokens.IssueRegistrationAsync(TimeSpan.FromSeconds(5));
        await Assert.That((await tokens.RedeemBotLinkAsync(pending.Token, 43)).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "../escape")).Status).IsEqualTo(RegistrationTokenStatus.InvalidUsername);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "alice")).Status).IsEqualTo(RegistrationTokenStatus.UsernameTaken);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "ALICE")).Status).IsEqualTo(RegistrationTokenStatus.UsernameTaken);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "bob", 42)).Status).IsEqualTo(RegistrationTokenStatus.ChatAlreadyLinked);
        var bob = await tokens.RedeemRegistrationAsync(pending.Token, "bob");
        await Assert.That(bob.Status).IsEqualTo(RegistrationTokenStatus.Success);
        var link = await tokens.IssueBotLinkAuthorizedAsync(bob.ManagementToken!);
        await Assert.That(link.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(link.Value!.ExpiresAt).IsEqualTo(clock.Now.AddHours(1));
        await Assert.That((await tokens.RedeemRegistrationAsync(link.Value.Token, "third")).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, 42)).Status).IsEqualTo(RegistrationTokenStatus.ChatAlreadyLinked);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, 43)).UserId).IsEqualTo(bob.UserId);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, 44)).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        var expired = await tokens.IssueRegistrationAsync(TimeSpan.FromSeconds(1));
        clock.Now = expired.ExpiresAt;
        await Assert.That((await tokens.RedeemRegistrationAsync(expired.Token, "late")).Status).IsEqualTo(RegistrationTokenStatus.Expired);
        await Assert.That((await tokens.IssueBotLinkAuthorizedAsync("not-a-token")).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That(alice.Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task DisabledAndInvalidTelegramIdsDoNotConsumeEitherToken()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        await db.Store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Bot = new BotData { AllowChatAssociation = false };
            return Task.FromResult(true);
        });
        var registration = await tokens.IssueRegistrationAsync();
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", 0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", -1)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", 42)).Status).IsEqualTo(RegistrationTokenStatus.Disabled);
        using (var snapshot = await db.Store.LoadAsync())
        {
            await Assert.That(snapshot.Users.UserDict.Count).IsEqualTo(0);
            await Assert.That(snapshot.Bot!.ChatAssociations.Count).IsEqualTo(0);
        }
        var web = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "web");
        await Assert.That(web.Status).IsEqualTo(RegistrationTokenStatus.Success);
        var link = await tokens.IssueBotLinkAuthorizedAsync(web.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value!.Token, 0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, -1)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, 43)).Status).IsEqualTo(RegistrationTokenStatus.Disabled);
        await Assert.That((await tokens.RotateDeliverySecretForTelegramAsync(0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await db.Store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Bot!.AllowChatAssociation = true;
            return Task.FromResult(true);
        });
        var registered = await tokens.RedeemRegistrationAsync(registration.Token, "alice", 42);
        await Assert.That(registered.Status).IsEqualTo(RegistrationTokenStatus.Success);
        var linked = await tokens.RedeemBotLinkAsync(link.Value.Token, 43);
        await Assert.That(linked.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(linked.UserId).IsEqualTo(web.UserId);
    }

    [Test]
    public async Task ConcurrentRedemptionsHaveExactlyOneWinner()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var token = await tokens.IssueRegistrationAsync();
        var results = await Task.WhenAll(
            Task.Run(() => tokens.RedeemRegistrationAsync(token.Token, "alice")),
            Task.Run(() => tokens.RedeemRegistrationAsync(token.Token, "bob")));
        await Assert.That(results.Count(x => x.Status == RegistrationTokenStatus.Success)).IsEqualTo(1);
        await Assert.That(results.Count(x => x.Status == RegistrationTokenStatus.InvalidToken)).IsEqualTo(1);
        using var snapshot = await db.Store.LoadAsync();
        await Assert.That(snapshot.Users.UserDict.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FailedDatabaseWriteRollsBackTokenConsumptionAndUserCreation()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var issued = await tokens.IssueRegistrationAsync();
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(db.DirectoryPath, ApplicationDatabase.DefaultFileName)};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_registration BEFORE INSERT ON Users BEGIN SELECT RAISE(ABORT, 'rejected'); END";
        await command.ExecuteNonQueryAsync();
        await Assert.That(() => tokens.RedeemRegistrationAsync(issued.Token, "alice", 42)).Throws<DbUpdateException>();
        command.CommandText = "DROP TRIGGER reject_registration";
        await command.ExecuteNonQueryAsync();
        using (var snapshot = await db.Store.LoadAsync())
            await Assert.That(snapshot.Users.UserDict.Count).IsEqualTo(0);
        var retry = await tokens.RedeemRegistrationAsync(issued.Token, "alice", 42);
        await Assert.That(retry.Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task RotationRequiresAuthorizationAndPreservesIdentityAndBotApproval()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var registered = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "alice", 42);
        string oldSecret;
        using (var beforeRotation = await db.Store.LoadAsync())
            oldSecret = beforeRotation.Users.UserDict["alice"].DeliverySecret;
        await Assert.That((await tokens.RotateDeliverySecretAuthorizedAsync("invalid")).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That((await tokens.RotateDeliverySecretForTelegramAsync(43)).Status).IsEqualTo(RegistrationTokenStatus.NotLinked);
        using (var unchanged = await db.Store.LoadAsync())
            await Assert.That(unchanged.Users.UserDict["alice"].DeliverySecret).IsEqualTo(oldSecret);
        var firstRotation = await tokens.RotateDeliverySecretAuthorizedAsync(registered.ManagementToken!);
        await Assert.That(firstRotation.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(firstRotation.DeliverySecret).IsNotEqualTo(oldSecret);
        var secondRotation = await tokens.RotateDeliverySecretForTelegramAsync(42);
        await Assert.That(secondRotation.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(secondRotation.DeliverySecret).IsNotEqualTo(firstRotation.DeliverySecret);
        using var snapshot = await db.Store.LoadAsync();
        await Assert.That(snapshot.Users.UserDict["alice"].Id).IsEqualTo(registered.UserId!.Value);
        await Assert.That(snapshot.Users.UserDict["alice"].DeliverySecret).IsEqualTo(secondRotation.DeliverySecret);
        await Assert.That(snapshot.Bot!.ChatAssociations[42]).IsEqualTo(registered.UserId.Value);
        await Assert.That((await tokens.IssueBotLinkAuthorizedAsync(registered.ManagementToken!)).Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task SecureProofCanApproveMatchingLegacyAssociationButNotAConflictingChat()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store);
        var first = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "alice");
        var second = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "bob");
        await db.Store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Bot = new BotData { ChatAssociations = { [42] = first.UserId!.Value } };
            return Task.FromResult(true);
        });
        await Assert.That((await new TelegramStore(db.Store).ExecuteApprovedAsync(42, (_, id, _) => Task.FromResult((id, false)))).Status).IsEqualTo(ManagementTokenStatus.Unapproved);
        var otherLink = await tokens.IssueBotLinkAuthorizedAsync(second.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(otherLink.Value!.Token, 42)).Status).IsEqualTo(RegistrationTokenStatus.ChatAlreadyLinked);
        var link = await tokens.IssueBotLinkAuthorizedAsync(first.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value!.Token, 42)).Status).IsEqualTo(RegistrationTokenStatus.Success);
        var approved = await new TelegramStore(db.Store).ExecuteApprovedAsync(42, (snapshot, secret, _) => Task.FromResult((snapshot.Users.TryGetUserByDeliverySecret(secret, out var user) && user.Value.Id == first.UserId, false)));
        await Assert.That(approved.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(approved.Value).IsTrue();
    }
}
