using ShadowsocksUriGenerator.Storage;
using System.CommandLine;
using System.CommandLine.Parsing;

namespace ShadowsocksUriGenerator.CLI
{
    public static class OutlineServerCommand
    {
        public static async Task<int> Add(string group, string apiKey, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            try
            {
                var settings = await new SettingsDatabase(store.Options).GetAsync(cancellationToken);
                string? defaultUser = settings.OutlineServerApplyDefaultUserOnAssociation
                    ? settings.OutlineServerGlobalDefaultUser
                    : null;
                var result = await new GroupSyncDatabase(store.Options).AssociateOutlineServerAsync(
                    group,
                    apiKey,
                    applyDefaultUser: defaultUser is not null,
                    defaultUser,
                    settings.OutlineServerApplyDataLimitOnAssociation,
                    cancellationToken);
                switch (result.Status)
                {
                    case OutlineAssociationStatus.Success:
                        Console.WriteLine($"Successfully associated the Outline server with {group}");
                        return 0;
                    case OutlineAssociationStatus.GroupNotFound:
                        Console.Error.WriteLine($"Error: Group {group} doesn't exist.");
                        return 1;
                    case OutlineAssociationStatus.InvalidApiKey:
                        Console.Error.WriteLine($"Error: Invalid API key: {result.Detail}");
                        return 1;
                    default:
                        Console.Error.WriteLine($"Error: {result.Detail}");
                        return 1;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        public static async Task<int> Get(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var details = await new GroupSyncDatabase(store.Options).GetOutlineServerAsync(group, cancellationToken);
            if (details is null)
            {
                Console.Error.WriteLine("The group is not linked to any Outline server.");
                return 1;
            }
            var info = details.Info;
            Console.WriteLine($"{"Name",-22}{info.Name}");
            Console.WriteLine($"{"ID",-22}{info.ServerId}");
            Console.WriteLine($"{"API key",-22}{details.ApiKey}");
            Console.WriteLine($"{"Date created",-22}{info.CreatedTimestampMs}");
            Console.WriteLine($"{"Version",-22}{info.Version}");
            Console.WriteLine($"{"Hostname",-22}{info.HostnameForAccessKeys}");
            Console.WriteLine($"{"Port for new keys",-22}{info.PortForNewAccessKeys}");
            Console.WriteLine($"{"Telemetry enabled",-22}{info.MetricsEnabled}");
            if (details.DefaultUser is not null)
                Console.WriteLine($"{"Admin key username",-22}{details.DefaultUser}");
            return 0;
        }

        public static async Task<int> Set(
            string group,
            string? name,
            string? hostname,
            int? port,
            bool? metrics,
            string? defaultUser,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            var info = await new GroupSyncDatabase(store.Options).SetOutlineServerAsync(group, name, hostname, port, metrics, defaultUser, cancellationToken);
            if (info is null)
            {
                Console.Error.WriteLine($"Error: Group {group} is not linked to any Outline server.");
                return 1;
            }
            Console.WriteLine($"Successfully applied new settings to {group}.");
            return 0;
        }

        public static async Task<int> Remove(string[] groups, bool removeCreds, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var db = new GroupSyncDatabase(store.Options);
            bool hasError = false;
            foreach (string group in groups)
            {
                if (!await db.RemoveOutlineServerAsync(group, removeCreds, cancellationToken))
                {
                    Console.Error.WriteLine($"Error: Group {group} doesn't exist.");
                    hasError = true;
                }
            }
            return hasError ? 1 : 0;
        }

        public static Action<CommandResult> ValidateRotatePassword(
            Option<string[]> usernamesOption,
            Option<string[]> groupsOption,
            Option<bool> allGroupsOption) =>
            commandResult =>
        {
            bool hasUsernames = commandResult.GetResult(usernamesOption) is not null;
            bool hasGroups = commandResult.GetResult(groupsOption) is not null;
            bool hasAll = commandResult.GetValue(allGroupsOption);
            if (hasAll && (hasUsernames || hasGroups))
                commandResult.AddError("You are already targeting all groups and users with '--all'. Drop '--all' if you want to target specific users or groups.");
            if (!hasUsernames && !hasGroups && !hasAll)
                commandResult.AddError("Target specific users with '--usernames', groups with '--groups'. You can also combine both, or target all groups and users with '--all'.");
        };

        public static async Task<int> RotatePassword(string[] usernames, string[] groups, bool allGroups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var report = await new GroupSyncDatabase(store.Options).RotatePasswordsAsync(allGroups, groups, usernames, cancellationToken);
            bool hasError = false;
            foreach (string user in report.MissingUsers)
            {
                Console.Error.WriteLine($"Error: User {user} not found.");
                hasError = true;
            }
            foreach (string group in report.MissingGroups)
            {
                Console.Error.WriteLine($"Error: Group {group} not found.");
                hasError = true;
            }
            foreach (string group in report.NonOutlineGroups)
            {
                Console.Error.WriteLine($"Warning: Group {group} does not support automatic password rotation, because it is not linked to any Outline server.");
                hasError = true;
            }
            foreach (var (group, message) in report.Failures)
            {
                Console.Error.WriteLine($"Error rotating {group}: {message}");
                hasError = true;
            }
            return hasError ? 1 : 0;
        }
    }
}
