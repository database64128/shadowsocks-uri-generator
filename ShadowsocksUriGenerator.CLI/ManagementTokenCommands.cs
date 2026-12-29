using ShadowsocksUriGenerator.Storage;
using System.CommandLine;

namespace ShadowsocksUriGenerator.CLI;

internal static class ManagementTokenCommands
{
    public static Command Create(Func<CancellationToken, Task<StorageDatabase>> openStore)
    {
        var user = new Argument<string>("username") { Description = "Existing user name." };
        var name = new Argument<string>("name") { Description = "Name of the management token." };
        var hash = new Argument<string>("sha256") { Description = "64-character SHA-256 hash of the token secret, in hexadecimal." };

        var generate = new Command("generate", "Generate an owner-management token and its SHA-256 hash without saving it.");
        generate.SetAction(_ =>
        {
            var (token, tokenHash) = ManagementToken.Generate();
            Console.WriteLine($"Management token: {token}");
            Console.WriteLine($"SHA-256: {tokenHash}");
            Console.WriteLine("Add the hash to the user's database tokens and deliver the token securely. The token cannot be recovered from the hash.");
        });

        var issue = new Command("issue", "Generate and save a named token for a user; the secret is shown once after it is saved.") { user, name };
        issue.SetAction(async (result, ct) => await RunTokenStoreAsync(openStore, async store =>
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

        var add = new Command("add", "Save a named token hash for a user.") { user, name, hash };
        add.SetAction(async (result, ct) => await RunTokenStoreAsync(openStore, async store =>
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

        var list = new Command("list", "List a user's management token names.") { user };
        list.Aliases.Add("l");
        list.Aliases.Add("ls");
        list.SetAction(async (result, ct) => await RunTokenStoreAsync(openStore, async store =>
        {
            var username = result.GetValue(user)!;
            if (!ValidName(username, "User name")) return 1;
            var tokens = await store.ListAsync(username, ct);
            if (tokens.Status != ManagementTokenStatus.Success) return Report(tokens.Status, "");
            foreach (var tokenName in tokens.Value!) Console.WriteLine(tokenName);
            return 0;
        }, ct));

        var revoke = new Command("revoke", "Revoke a named management token.") { user, name };
        revoke.Aliases.Add("rm");
        revoke.Aliases.Add("del");
        revoke.Aliases.Add("delete");
        revoke.SetAction(async (result, ct) => await RunTokenStoreAsync(openStore, async store =>
        {
            var username = result.GetValue(user)!;
            var tokenName = result.GetValue(name)!;
            if (!ValidName(username, "User name") || !ValidName(tokenName, "Token name")) return 1;
            return Report(await store.RevokeAsync(username, tokenName, ct), "Token revoked.");
        }, ct));

        var command = new Command("management-token", "Manage owner-management API tokens.")
        {
            generate,
            issue,
            add,
            list,
            revoke,
        };
        command.Aliases.Add("mt");
        return command;
    }

    internal static async Task<int> RunStoreAsync(
        Func<CancellationToken, Task<StorageDatabase>> openStore,
        Func<StorageDatabase, Task<int>> action,
        string failurePrefix,
        CancellationToken ct)
    {
        try
        {
            var store = await openStore(ct);
            return await action(store);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{failurePrefix}: {ex.Message}");
            return 1;
        }
    }

    private static Task<int> RunTokenStoreAsync(
        Func<CancellationToken, Task<StorageDatabase>> openStore,
        Func<ManagementTokenStore, Task<int>> action,
        CancellationToken ct) =>
        RunStoreAsync(openStore, store => action(new ManagementTokenStore(store.Options)), "Management token operation failed", ct);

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
            ManagementTokenStatus.NotLinked => "Telegram user is not associated with the specified user.",
            ManagementTokenStatus.TokenNotFound => "Token not found.",
            ManagementTokenStatus.DuplicateName => "A token with that name already exists for the user.",
            ManagementTokenStatus.DuplicateHash => "That token hash is already in use.",
            _ => "Management token operation failed.",
        });
        return 1;
    }
}
