using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class RegistrationTokenStorageTests
{
    private sealed class Database : IAsyncDisposable
    {
        public string DirectoryPath { get; } = Path.Combine(Environment.CurrentDirectory, $"registration-tests-{Guid.NewGuid():N}");
        public StorageDatabase Store { get; private set; } = null!;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(DirectoryPath);
            Store = await ApplicationDatabase.OpenAsync(DirectoryPath);
        }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(DirectoryPath)) TestDirectory.Delete(DirectoryPath, true);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task IssuingNewTokensRemovesExpiredBearerRows()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var clock = new Clock();
        var tokens = new RegistrationTokenStore(db.Store.Options, clock);
        var expired = await tokens.IssueRegistrationAsync(TimeSpan.FromSeconds(1));
        clock.Now = expired.ExpiresAt;
        _ = await tokens.IssueRegistrationAsync(TimeSpan.FromHours(1));
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(db.DirectoryPath, ApplicationDatabase.DefaultFileName)};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM bearer_tokens";
        await Assert.That((long)(await command.ExecuteScalarAsync())!).IsEqualTo(1L);
    }

    [Test]
    public async Task RegistrationIsSingleUseAndCreatesAuthorizedManagementAndBotAssociation()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store.Options);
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
        var authorized = await new ManagementTokenStore(db.Store.Options).ReadAuthorizedAsync(ManagementToken.HashBearer(result.ManagementToken!)!);
        await Assert.That(authorized.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(authorized.Value).IsEqualTo("alice");
        var bot = await new TelegramStore(db.Store.Options).GetLinkedUserAsync(42);
        await Assert.That(bot.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(bot.Value!.Id).IsEqualTo(result.UserId);
    }

    [Test]
    public async Task RegistrationAcceptsNamesPreviouslyReservedForStaticFiles()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store.Options);
        var issued = await tokens.IssueRegistrationAsync();
        var result = await tokens.RedeemRegistrationAsync(issued.Token, "CON");
        await Assert.That(result.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(await db.Store.FindUserAsync("CON")).IsNotNull();
    }

    [Test]
    public async Task PurposeExpiryAndConflictsDoNotConsumeValidTokens()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var clock = new Clock();
        var tokens = new RegistrationTokenStore(db.Store.Options, clock);
        var aliceToken = await tokens.IssueRegistrationAsync();
        var alice = await tokens.RedeemRegistrationAsync(aliceToken.Token, "alice", 42);
        var pending = await tokens.IssueRegistrationAsync(TimeSpan.FromSeconds(5));
        await Assert.That((await tokens.RedeemBotLinkAsync(pending.Token, 43)).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "../escape")).Status).IsEqualTo(RegistrationTokenStatus.InvalidUsername);
        await Assert.That((await tokens.RedeemRegistrationAsync(pending.Token, "alice")).Status).IsEqualTo(RegistrationTokenStatus.UsernameTaken);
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
        var tokens = new RegistrationTokenStore(db.Store.Options);
        await db.Store.WriteAsync(db =>
        {
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = "token", AllowChatAssociation = false });
            return Task.CompletedTask;
        });
        var registration = await tokens.IssueRegistrationAsync();
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", 0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", -1)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemRegistrationAsync(registration.Token, "alice", 42)).Status).IsEqualTo(RegistrationTokenStatus.Disabled);
        await Assert.That(await db.Store.ReadAsync(db => db.Users.AsNoTracking().CountAsync())).IsEqualTo(0);
        await Assert.That(await db.Store.ReadAsync(db => db.BotAssociations.AsNoTracking().CountAsync())).IsEqualTo(0);
        var web = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "web");
        await Assert.That(web.Status).IsEqualTo(RegistrationTokenStatus.Success);
        var link = await tokens.IssueBotLinkAuthorizedAsync(web.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value!.Token, 0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, -1)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value.Token, 43)).Status).IsEqualTo(RegistrationTokenStatus.Disabled);
        await Assert.That((await tokens.RotateDeliverySecretForTelegramAsync(0)).Status).IsEqualTo(RegistrationTokenStatus.InvalidTelegramId);
        await db.Store.ExecuteAsync(db => db.BotSettings.Where(x => x.Id == 1)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AllowChatAssociation, true)));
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
        var tokens = new RegistrationTokenStore(db.Store.Options);
        var token = await tokens.IssueRegistrationAsync();
        var results = await Task.WhenAll(
            Task.Run(() => tokens.RedeemRegistrationAsync(token.Token, "alice")),
            Task.Run(() => tokens.RedeemRegistrationAsync(token.Token, "bob")));
        await Assert.That(results.Count(x => x.Status == RegistrationTokenStatus.Success)).IsEqualTo(1);
        await Assert.That(results.Count(x => x.Status == RegistrationTokenStatus.InvalidToken)).IsEqualTo(1);
        await Assert.That(await db.Store.ReadAsync(db => db.Users.AsNoTracking().CountAsync())).IsEqualTo(1);
    }

    [Test]
    public async Task FailedDatabaseWriteRollsBackTokenConsumptionAndUserCreation()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store.Options);
        var issued = await tokens.IssueRegistrationAsync();
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(db.DirectoryPath, ApplicationDatabase.DefaultFileName)};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER reject_registration BEFORE INSERT ON Users BEGIN SELECT RAISE(ABORT, 'rejected'); END";
        await command.ExecuteNonQueryAsync();
        await Assert.That(() => tokens.RedeemRegistrationAsync(issued.Token, "alice", 42)).Throws<DbUpdateException>();
        command.CommandText = "DROP TRIGGER reject_registration";
        await command.ExecuteNonQueryAsync();
        await Assert.That(await db.Store.ReadAsync(db => db.Users.AsNoTracking().CountAsync())).IsEqualTo(0);
        var retry = await tokens.RedeemRegistrationAsync(issued.Token, "alice", 42);
        await Assert.That(retry.Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task RotationRequiresAuthorizationAndPreservesIdentityAndBotApproval()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store.Options);
        var registered = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "alice", 42);
        string oldSecret = (await db.Store.FindUserAsync("alice"))!.DeliverySecret;
        await Assert.That((await tokens.RotateDeliverySecretAuthorizedAsync("invalid")).Status).IsEqualTo(RegistrationTokenStatus.InvalidToken);
        await Assert.That((await tokens.RotateDeliverySecretForTelegramAsync(43)).Status).IsEqualTo(RegistrationTokenStatus.NotLinked);
        await Assert.That((await db.Store.FindUserAsync("alice"))!.DeliverySecret).IsEqualTo(oldSecret);
        var firstRotation = await tokens.RotateDeliverySecretAuthorizedAsync(registered.ManagementToken!);
        await Assert.That(firstRotation.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(firstRotation.DeliverySecret).IsNotEqualTo(oldSecret);
        var secondRotation = await tokens.RotateDeliverySecretForTelegramAsync(42);
        await Assert.That(secondRotation.Status).IsEqualTo(RegistrationTokenStatus.Success);
        await Assert.That(secondRotation.DeliverySecret).IsNotEqualTo(firstRotation.DeliverySecret);
        var user = await db.Store.FindUserAsync("alice");
        await Assert.That(user!.Id).IsEqualTo(registered.UserId!.Value);
        await Assert.That(user.DeliverySecret).IsEqualTo(secondRotation.DeliverySecret);
        await Assert.That((await db.Store.ReadAsync(db => db.BotAssociations.AsNoTracking().SingleAsync(x => x.TelegramUserId == 42))).UserId).IsEqualTo(registered.UserId.Value);
        await Assert.That((await tokens.IssueBotLinkAuthorizedAsync(registered.ManagementToken!)).Status).IsEqualTo(RegistrationTokenStatus.Success);
    }

    [Test]
    public async Task AssociationAuthorizesImmediatelyAndLinkTokenCannotRebindAnotherUser()
    {
        await using var db = new Database();
        await db.InitializeAsync();
        var tokens = new RegistrationTokenStore(db.Store.Options);
        var first = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "alice");
        var second = await tokens.RedeemRegistrationAsync((await tokens.IssueRegistrationAsync()).Token, "bob");
        await db.Store.WriteAsync(db =>
        {
            db.BotSettings.Add(new BotSettingsRecord { Id = 1, BotToken = "token" });
            db.BotAssociations.Add(new BotAssociationRecord { TelegramUserId = 42, UserId = first.UserId!.Value });
            return Task.CompletedTask;
        });
        await Assert.That((await new TelegramStore(db.Store.Options).GetLinkedUserAsync(42)).Status).IsEqualTo(ManagementTokenStatus.Success);
        var otherLink = await tokens.IssueBotLinkAuthorizedAsync(second.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(otherLink.Value!.Token, 42)).Status).IsEqualTo(RegistrationTokenStatus.ChatAlreadyLinked);
        var link = await tokens.IssueBotLinkAuthorizedAsync(first.ManagementToken!);
        await Assert.That((await tokens.RedeemBotLinkAsync(link.Value!.Token, 42)).Status).IsEqualTo(RegistrationTokenStatus.Success);
        var linked = await new TelegramStore(db.Store.Options).GetLinkedUserAsync(42);
        await Assert.That(linked.Status).IsEqualTo(ManagementTokenStatus.Success);
        await Assert.That(linked.Value!.Id).IsEqualTo(first.UserId);
    }
}
