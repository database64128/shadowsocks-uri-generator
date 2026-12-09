using ShadowsocksUriGenerator.Data;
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
                var error = await new GroupSyncDatabase(store.Options).AssociateOutlineServerAsync(
                    group,
                    apiKey,
                    applyDefaultUser: defaultUser is not null,
                    defaultUser,
                    settings.OutlineServerApplyDataLimitOnAssociation,
                    cancellationToken);
                if (error is not null)
                {
                    Console.WriteLine(error);
                    return -1;
                }
                Console.WriteLine($"Successfully associated the Outline server with {group}");
                return 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return -1;
            }
        }

        public static async Task<int> Get(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var details = await new GroupSyncDatabase(store.Options).GetOutlineServerAsync(group, cancellationToken);
            if (details is null)
            {
                Console.WriteLine("The group is not linked to any Outline server.");
                return 1;
            }
            var info = details.Info;
            Console.WriteLine($"{"Name",-32}{info.Name,-36}");
            Console.WriteLine($"{"ID",-32}{info.ServerId,-36}");
            Console.WriteLine($"{"API key",-32}{details.ApiKey,-36}");
            Console.WriteLine($"{"Date created",-32}{info.CreatedTimestampMs,-36}");
            Console.WriteLine($"{"Version",-32}{info.Version,-36}");
            Console.WriteLine($"{"Hostname",-32}{info.HostnameForAccessKeys,-36}");
            Console.WriteLine($"{"Port for new keys",-32}{info.PortForNewAccessKeys,-36}");
            Console.WriteLine($"{"Telemetry enabled",-32}{info.MetricsEnabled,-36}");
            if (details.DefaultUser is not null)
                Console.WriteLine($"{"Admin key username",-32}{details.DefaultUser,-36}");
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
                Console.WriteLine($"Error: Group {group} is not linked to any Outline server.");
                return -2;
            }
            Console.WriteLine($"Successfully applied new settings to {group}.");
            return 0;
        }

        public static async Task<int> Remove(string[] groups, bool removeCreds, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var db = new GroupSyncDatabase(store.Options);
            int result = 0;
            foreach (string group in groups)
            {
                if (!await db.RemoveOutlineServerAsync(group, removeCreds, cancellationToken))
                {
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    result -= 2;
                }
            }
            return result;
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
            int result = 0;
            foreach (string user in report.MissingUsers)
            {
                Console.WriteLine($"User {user} not found.");
                result--;
            }
            foreach (string group in report.MissingGroups)
            {
                Console.WriteLine($"Group {group} not found.");
                result--;
            }
            foreach (string group in report.NonOutlineGroups)
            {
                Console.WriteLine($"Warning: Group {group} does not support automatic password rotation, because it is not linked to any Outline server.");
                result--;
            }
            foreach (var (group, message) in report.Failures)
            {
                Console.WriteLine($"Error rotating {group}: {message}");
                result--;
            }
            return result;
        }
    }
}
