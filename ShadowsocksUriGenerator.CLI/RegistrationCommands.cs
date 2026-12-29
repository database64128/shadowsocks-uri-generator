using ShadowsocksUriGenerator.Storage;
using System.CommandLine;

namespace ShadowsocksUriGenerator.CLI;

internal static class RegistrationCommands
{
    public static Command Create(Func<CancellationToken, Task<StorageDatabase>> openStore)
    {
        var lifetime = new Option<int>("--hours") { Description = "Token lifetime in hours (1-168; default 24).", DefaultValueFactory = _ => 24 };
        var issue = new Command("issue", "Issue a single-use registration token.") { lifetime };
        issue.SetAction(async (result, cancellationToken) =>
        {
            var hours = result.GetValue(lifetime);
            if (hours is < 1 or > 168)
            {
                Console.Error.WriteLine("Lifetime must be between 1 and 168 hours.");
                return 1;
            }
            var store = await openStore(cancellationToken);
            var token = await new RegistrationTokenStore(store.Options).IssueRegistrationAsync(TimeSpan.FromHours(hours), cancellationToken);
            Console.WriteLine($"Registration token: {token.Token}");
            Console.WriteLine($"Expires at: {token.ExpiresAt:O}");
            Console.WriteLine("Give this single-use token to the intended user through a secure channel.");
            return 0;
        });
        return new Command("registration", "Manage user registration.") { issue };
    }
}
