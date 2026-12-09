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
                var syncStore = new GroupSyncStore(store.Options);
                using var state = await syncStore.LoadAsync([group], cancellationToken);
                var error = await state.Nodes.AssociateOutlineServerWithGroup(group, apiKey, state.Users,
                    state.Settings.OutlineServerApplyDefaultUserOnAssociation ? state.Settings.OutlineServerGlobalDefaultUser : null,
                    state.Settings.OutlineServerApplyDataLimitOnAssociation, cancellationToken);
                if (error is not null)
                {
                    Console.WriteLine(error);
                    return -1;
                }
                await syncStore.SaveAsync(state, [group], cancellationToken);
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
            var syncStore = new GroupSyncStore(store.Options);
            using var state = await syncStore.LoadAsync([group], cancellationToken);
            return PrintOutlineServer(state.Nodes, group);
        }

        private static int PrintOutlineServer(Nodes nodes, string group)
        {
            var outlineApiKeyString = nodes.GetOutlineApiKeyStringFromGroup(group);
            var outlineServerInfo = nodes.GetOutlineServerInfoFromGroup(group);
            var outlineDefaultUser = nodes.GetOutlineDefaultUserFromGroup(group);
            if (outlineApiKeyString is not null && outlineServerInfo is not null)
            {
                Console.WriteLine($"{"Name",-32}{outlineServerInfo.Name,-36}");
                Console.WriteLine($"{"ID",-32}{outlineServerInfo.ServerId,-36}");
                Console.WriteLine($"{"API key",-32}{outlineApiKeyString,-36}");
                Console.WriteLine($"{"Date created",-32}{outlineServerInfo.CreatedTimestampMs,-36}");
                Console.WriteLine($"{"Version",-32}{outlineServerInfo.Version,-36}");
                Console.WriteLine($"{"Hostname",-32}{outlineServerInfo.HostnameForAccessKeys,-36}");
                Console.WriteLine($"{"Port for new keys",-32}{outlineServerInfo.PortForNewAccessKeys,-36}");
                Console.WriteLine($"{"Telemetry enabled",-32}{outlineServerInfo.MetricsEnabled,-36}");
                if (outlineDefaultUser is not null)
                    Console.WriteLine($"{"Admin key username",-32}{outlineDefaultUser,-36}");
                return 0;
            }
            Console.WriteLine("The group is not linked to any Outline server.");
            return 1;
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
            var syncStore = new GroupSyncStore(store.Options);
            using var state = await syncStore.LoadAsync([group], cancellationToken);
            var error = await state.Nodes.SetOutlineServerInGroup(group, name, hostname, port, metrics, defaultUser, cancellationToken);
            if (error is not null)
            {
                Console.WriteLine(error);
                return -2;
            }
            await syncStore.SaveAsync(state, [group], cancellationToken);
            Console.WriteLine($"Successfully applied new settings to {group}.");
            return 0;
        }

        public static async Task<int> Remove(string[] groups, bool removeCreds, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var syncStore = new GroupSyncStore(store.Options);
            using var state = await syncStore.LoadAsync(groups, cancellationToken);
            int result = 0;
            foreach (string group in groups)
            {
                if (state.Nodes.RemoveOutlineServerFromGroup(group, state.Users) != 0)
                {
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    result -= 2;
                }
            }
            if (removeCreds)
                state.Users.RemoveCredentialsFromAllUsers(groups);
            await syncStore.SaveAsync(state, groups, cancellationToken);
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
            var syncStore = new GroupSyncStore(store.Options);
            using var state = await syncStore.LoadAsync(allGroups ? null : groups, cancellationToken);
            int result = 0;
            int capacity = allGroups ? state.Nodes.Groups.Count : groups.Length;
            List<IAsyncEnumerable<Task>> tasks = [with(capacity)];
            if (allGroups || groups.Length > 0)
            {
                foreach (var groupEntry in state.Nodes.Groups)
                {
                    if (!allGroups && !groups.Contains(groupEntry.Key))
                        continue;
                    tasks.Add(state.Nodes.RotateGroupPassword(groupEntry.Key, groupEntry.Value, state.Users, cancellationToken, usernames));
                }
                if (!allGroups)
                {
                    foreach (string group in groups)
                    {
                        if (!state.Nodes.Groups.ContainsKey(group))
                        {
                            Console.WriteLine($"Group {group} not found.");
                            result--;
                        }
                    }
                }
            }
            else if (usernames.Length > 0)
            {
                foreach (string username in usernames)
                {
                    if (!state.Users.UserDict.TryGetValue(username, out User? user))
                    {
                        Console.WriteLine($"User {username} not found.");
                        result--;
                        continue;
                    }
                    foreach (string groupName in user.Memberships.Keys)
                        if (state.Nodes.Groups.TryGetValue(groupName, out var group))
                            tasks.Add(state.Nodes.RotateGroupPassword(groupName, group, state.Users, cancellationToken, usernames));
                }
            }
            else
            {
                Console.WriteLine("Please provide either a username or a group, or both.");
                return -3;
            }

            foreach (var task in tasks)
            {
                try
                {
                    await foreach (Task item in task)
                        await item;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex);
                    result--;
                }
            }
            await syncStore.SaveAsync(state, allGroups ? [.. state.Nodes.Groups.Keys] : groups, cancellationToken);
            return result;
        }
    }
}
