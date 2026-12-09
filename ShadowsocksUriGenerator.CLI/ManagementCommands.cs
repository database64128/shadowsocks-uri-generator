using ShadowsocksUriGenerator.Storage;
using System.CommandLine;

namespace ShadowsocksUriGenerator.CLI;

internal static class ManagementCommands
{
    public static Command Create()
    {
        var user = new Argument<string>("username") { Description = "Existing user name." };
        var name = new Argument<string>("name") { Description = "Name of the management token." };
        var hash = new Argument<string>("sha256") { Description = "64-character SHA-256 hash of the token secret, in hexadecimal." };
        var telegramId = new Argument<long>("telegram-user-id") { Description = "Telegram user ID of the existing association." };

        var add = new Command("add", "Save a named token hash for a user.") { user, name, hash };
        add.SetAction(async (result, ct) => await Run(async store =>
        {
            var username = result.GetValue(user)!;
            var tokenName = result.GetValue(name)!;
            var tokenHash = result.GetValue(hash)!;
            if (!ValidName(username, "User name") || !ValidName(tokenName, "Token name")) return 1;
            if (tokenHash.Length != 64 || tokenHash.Any(c => !char.IsAsciiHexDigit(c)))
            {
                Console.Error.WriteLine("Hash must be 64 hexadecimal SHA-256 characters.");
                return 1;
            }
            return Report(await store.CreateAsync(username, tokenName, tokenHash.ToLowerInvariant(), ct), "Token saved.");
        }, ct));

        var generate = new Command("generate", "Generate and save a named token; the secret is shown once after it is saved.") { user, name };
        generate.SetAction(async (result, ct) => await Run(async store =>
        {
            var username = result.GetValue(user)!;
            var tokenName = result.GetValue(name)!;
            if (!ValidName(username, "User name") || !ValidName(tokenName, "Token name")) return 1;
            var (token, tokenHash) = ManagementToken.Generate();
            var status = await store.CreateAsync(username, tokenName, tokenHash.ToLowerInvariant(), ct);
            if (status != ManagementTokenStatus.Success) return Report(status, "");
            Console.WriteLine($"Management token: {token}");
            Console.WriteLine("Save this token securely; it cannot be recovered.");
            return 0;
        }, ct));

        var list = new Command("list", "List a user's management token names.") { user };
        list.SetAction(async (result, ct) => await Run(async store =>
        {
            var username = result.GetValue(user)!;
            if (!ValidName(username, "User name")) return 1;
            var tokens = await store.ListAsync(username, ct);
            if (tokens.Status != ManagementTokenStatus.Success) return Report(tokens.Status, "");
            foreach (var tokenName in tokens.Value!) Console.WriteLine(tokenName);
            return 0;
        }, ct));

        var revoke = new Command("revoke", "Revoke a named management token.") { user, name };
        revoke.SetAction(async (result, ct) => await Run(async store =>
        {
            var username = result.GetValue(user)!;
            var tokenName = result.GetValue(name)!;
            if (!ValidName(username, "User name") || !ValidName(tokenName, "Token name")) return 1;
            return Report(await store.RevokeAsync(username, tokenName, ct), "Token revoked.");
        }, ct));

        var telegramList = new Command("list", "List Telegram associations.");
        telegramList.SetAction(async (_, ct) => await RunTelegram(async store =>
        {
            var associations = await store.ListAssociationsAsync(ct);
            foreach (var association in associations)
                Console.WriteLine($"{association.TelegramUserId} {association.UserName ?? "(unknown user)"}");
            return 0;
        }, ct));
        var telegramRemove = new Command("remove", "Remove a Telegram association.") { telegramId };
        telegramRemove.SetAction(async (result, ct) => await RunTelegram(async store =>
        {
            var id = result.GetValue(telegramId);
            if (id <= 0)
            {
                Console.Error.WriteLine("Telegram user ID must be positive.");
                return 1;
            }
            if (!await store.RemoveAssociationAsync(id, ct))
            {
                Console.Error.WriteLine("Telegram user is not associated.");
                return 1;
            }
            Console.WriteLine("Telegram association removed.");
            return 0;
        }, ct));
        var telegram = new Command("telegram", "Inspect and remove Telegram associations.") { telegramList, telegramRemove };

        return new Command("management", "Manage user management tokens and Telegram associations in the current directory's database.")
        {
            add, generate, list, revoke, telegram,
        };
    }

    private static Task<int> Run(Func<ManagementTokenStore, Task<int>> action, CancellationToken ct) =>
        RunStore(store => action(new ManagementTokenStore(store.Options)), ct);

    private static Task<int> RunTelegram(Func<TelegramStore, Task<int>> action, CancellationToken ct) =>
        RunStore(store => action(new TelegramStore(store.Options)), ct);

    private static async Task<int> RunStore(Func<SnapshotStore, Task<int>> action, CancellationToken ct)
    {
        try
        {
            var snapshotStore = await ApplicationDatabase.OpenAsync(Environment.CurrentDirectory, ct);
            return await action(snapshotStore);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Management operation failed: {ex.Message}");
            return 1;
        }
    }

    private static bool ValidName(string value, string label)
    {
        if (!string.IsNullOrWhiteSpace(value)) return true;
        Console.Error.WriteLine($"{label} must not be empty.");
        return false;
    }

    private static int Report(ManagementTokenStatus status, string success)
    {
        if (status == ManagementTokenStatus.Success)
        {
            Console.WriteLine(success);
            return 0;
        }
        Console.Error.WriteLine(status switch
        {
            ManagementTokenStatus.UserNotFound => "User not found.",
            ManagementTokenStatus.AmbiguousUser => "User UUID is ambiguous.",
            ManagementTokenStatus.NotLinked => "Telegram user is not associated with the specified user.",
            ManagementTokenStatus.TokenNotFound => "Token not found.",
            ManagementTokenStatus.DuplicateName => "A token with that name already exists for the user.",
            ManagementTokenStatus.DuplicateHash => "That token hash is already in use.",
            _ => "Management operation failed.",
        });
        return 1;
    }
}
