using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using System.CommandLine;
using System.CommandLine.Parsing;

namespace ShadowsocksUriGenerator.CLI
{
    public static class OutlineServerCommand
    {
        public static async Task<int> Add(string group, string apiKey, SnapshotStore store, CancellationToken cancellationToken = default)
        {
                return await store.ExecuteWriteIfChangedAsync((snapshot, token) => AssociateOutlineServer(snapshot.Users, snapshot.Nodes, snapshot.Settings, group, apiKey, token), cancellationToken);
        }

        private static async Task<(int Result, bool Changed)> AssociateOutlineServer(Users users, Nodes nodes, Settings settings, string group, string apiKey, CancellationToken cancellationToken)
        {
            try
            {
                var error = await nodes.AssociateOutlineServerWithGroup(group, apiKey, users,
                    settings.OutlineServerApplyDefaultUserOnAssociation ? settings.OutlineServerGlobalDefaultUser : null,
                    settings.OutlineServerApplyDataLimitOnAssociation, cancellationToken);
                if (error is not null)
                {
                    Console.WriteLine(error);
                    return (-1, false);
                }
                Console.WriteLine($"Successfully associated the Outline server with {group}");
                return (0, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex);
                return (-1, false);
            }
        }

        public static async Task<int> Get(string group, SnapshotStore store, CancellationToken cancellationToken = default)
        {
            using var snapshot = await store.LoadAsync(cancellationToken);
            return PrintOutlineServer(snapshot.Nodes, group);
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
            else
            {
                Console.WriteLine("The group is not linked to any Outline server.");
                return 1;
            }
        }

        public static async Task<int> Set(
            string group,
            string? name,
            string? hostname,
            int? port,
            bool? metrics,
            string? defaultUser,
            SnapshotStore store, CancellationToken cancellationToken = default)
        {
                return await store.ExecuteWriteAsync((snapshot, token) => SetOutlineServer(snapshot.Nodes, group, name, hostname, port, metrics, defaultUser, token), cancellationToken);
        }

        private static async Task<int> SetOutlineServer(Nodes nodes, string group, string? name, string? hostname, int? port, bool? metrics, string? defaultUser, CancellationToken cancellationToken)
        {
            var commandResult = 0;
            var errMsg = await nodes.SetOutlineServerInGroup(group, name, hostname, port, metrics, defaultUser, cancellationToken);
            if (errMsg is not null)
            {
                Console.WriteLine(errMsg);
                commandResult = -2;
            }
            else
            {
                Console.WriteLine($"Successfully applied new settings to {group}.");
            }

            return commandResult;
        }

        public static async Task<int> Remove(string[] groups, bool removeCreds, SnapshotStore store, CancellationToken cancellationToken = default)
        {
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RemoveOutlineServers(snapshot.Users, snapshot.Nodes, groups, removeCreds)), cancellationToken);
        }

        private static int RemoveOutlineServers(Users users, Nodes nodes, string[] groups, bool removeCreds)
        {
            var commandResult = 0;
            foreach (var group in groups)
            {
                var result = nodes.RemoveOutlineServerFromGroup(group, users);
                switch (result)
                {
                    case 0:
                        break;
                    case -1:
                        Console.WriteLine($"Error: Group {group} doesn't exist.");
                        commandResult -= 2;
                        break;
                    default:
                        Console.WriteLine($"Unknown error.");
                        break;
                }
            }

            if (removeCreds)
                users.RemoveCredentialsFromAllUsers(groups);

            return commandResult;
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

        public static async Task<int> RotatePassword(string[] usernames, string[] groups, bool allGroups, SnapshotStore store, CancellationToken cancellationToken = default)
        {
                return await store.ExecuteWriteIfChangedAsync((snapshot, token) => RotateOutlinePasswords(snapshot.Users, snapshot.Nodes, usernames, groups, allGroups, token), cancellationToken);
        }

        private static async Task<(int Result, bool Changed)> RotateOutlinePasswords(Users users, Nodes nodes, string[] usernames, string[] groups, bool allGroups, CancellationToken cancellationToken)
        {
            var commandResult = 0;
            int capacity = allGroups ? nodes.Groups.Count : groups.Length;
            List<IAsyncEnumerable<Task>> tasks = [with(capacity)];

            if (allGroups)
            {
                foreach (KeyValuePair<string, Group> groupEntry in nodes.Groups)
                {
                    tasks.Add(nodes.RotateGroupPassword(groupEntry.Key, groupEntry.Value, users, cancellationToken, usernames));
                }
            }
            else if (groups.Length > 0)
            {
                // Rotate for specified or all users in these groups.
                foreach (string groupName in groups)
                {
                    if (nodes.Groups.TryGetValue(groupName, out Group? group))
                    {
                        tasks.Add(nodes.RotateGroupPassword(groupName, group, users, cancellationToken, usernames));
                    }
                    else
                    {
                        Console.WriteLine($"Group {groupName} not found.");
                        commandResult--;
                    }
                }
            }
            else if (usernames.Length > 0)
            {
                // Find the groups these users are in and rotate for them in these groups.
                foreach (string username in usernames)
                {
                    if (users.UserDict.TryGetValue(username, out User? user))
                    {
                        foreach (string groupName in user.Memberships.Keys)
                        {
                            if (nodes.Groups.TryGetValue(groupName, out var group))
                            {
                                tasks.Add(nodes.RotateGroupPassword(groupName, group, users, cancellationToken, usernames));
                            }
                            else
                            {
                                Console.WriteLine($"Group {groupName} not found.");
                                commandResult--;
                            }
                        }
                    }
                    else
                    {
                        Console.WriteLine($"User {username} not found.");
                        commandResult--;
                    }
                }
            }
            else
            {
                Console.WriteLine("Please provide either a username or a group, or both.");
                return (-3, false);
            }

            await Task.WhenAll(tasks.Select(async tasks =>
            {
                try
                {
                    await foreach (Task task in tasks)
                    {
                        try
                        {
                            await task;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(ex);
                            Interlocked.Decrement(ref commandResult);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex);
                    Interlocked.Decrement(ref commandResult);
                }
            }));

            return (commandResult, true);
        }
    }
}
