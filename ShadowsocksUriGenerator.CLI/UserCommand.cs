using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;
using System.CommandLine.Parsing;

namespace ShadowsocksUriGenerator.CLI
{
    public static class UserCommand
    {
        public static async Task<int> Add(string[] usernames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(AddToUsers(snapshot.Users, usernames)), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var commandResult = AddToUsers(users, usernames);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }

            return commandResult;
        }

        private static int AddToUsers(Users users, string[] usernames)
        {
            var commandResult = 0;
            foreach (var username in usernames)
            {
                var result = users.AddUser(username);
                commandResult += result;
                if (result == 0)
                    Console.WriteLine($"Added {username}.");
                else
                    Console.WriteLine($"{username} already exists.");
            }
            return commandResult;
        }

        public static async Task<int> Rename(string oldName, string newName, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, token) => RenameUser(snapshot.Users, snapshot.Nodes, oldName, newName, token), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = await RenameUser(users, nodes, oldName, newName, cancellationToken);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static async Task<int> RenameUser(Users users, Nodes nodes, string oldName, string newName, CancellationToken cancellationToken)
        {
            var commandResult = 0;
            var result = await users.RenameUser(oldName, newName, nodes, cancellationToken);
            if (result is null)
            {
                Console.WriteLine($"Successfully renamed {oldName} to {newName}.");
            }
            else
            {
                Console.WriteLine(result);
                commandResult--;
            }

            return commandResult;
        }

        public static async Task<int> Remove(string[] usernames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RemoveUsers(snapshot.Users, snapshot.Nodes, usernames, snapshot.Bot)), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;

            var commandResult = RemoveUsers(users, nodes, usernames, null);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int RemoveUsers(Users users, Nodes nodes, string[] usernames, BotData? bot)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            var commandResult = 0;

            // Remove user entry.
            foreach (var username in usernames)
            {
                if (users.UserDict.TryGetValue(username, out var user))
                {
                    // Clear group and node ownership.
                    var ownedGroupEntries = nodes.Groups.Where(x => x.Value.OwnerId == user.Id);
                    var ownedNodeEntries = nodes.Groups.SelectMany(x => x.Value.NodeDict)
                                                       .Where(x => x.Value.OwnerId == user.Id);

                    foreach (var groupEntry in ownedGroupEntries)
                    {
                        groupEntry.Value.OwnerId = null;
                        groupEntry.Value.OwnerUuid = null;
                        Console.WriteLine($"{username}: Disowned group {groupEntry.Key}.");
                    }

                    foreach (var nodeEntry in ownedNodeEntries)
                    {
                        nodeEntry.Value.OwnerId = null;
                        nodeEntry.Value.OwnerUuid = null;
                        Console.WriteLine($"{username}: Disowned node {nodeEntry.Key}.");
                    }

                    if (bot is not null)
                    {
                        foreach (var association in bot.ChatAssociations.Where(entry => entry.Value == user.Id).ToArray())
                            bot.ChatAssociations.Remove(association.Key);
                    }
                    _ = users.RemoveUser(username);
                    Console.WriteLine($"Removed user {username}.");
                }
                else
                {
                    commandResult--;
                    Console.WriteLine($"Error: User {username} doesn't exist.");
                }
            }

            return commandResult;
        }

        public static async Task<int> List(bool namesOnly, bool onePerLine, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintUsers(snapshot.Users, namesOnly, onePerLine);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            return PrintUsers(users, namesOnly, onePerLine);
        }

        private static int PrintUsers(Users users, bool namesOnly, bool onePerLine)
        {
            Console.WriteLine($"Users: {users.UserDict.Count}");

            if (users.UserDict.Count == 0)
            {
                return 0;
            }

            if (namesOnly)
            {
                ConsoleHelper.PrintNameList(users.UserDict.Keys, onePerLine);
                return 0;
            }

            var maxNameLength = users.UserDict.Max(x => x.Key.Length);
            var nameFieldWidth = maxNameLength > 4 ? maxNameLength + 2 : 6;

            ConsoleHelper.PrintTableBorder(nameFieldWidth, 8, 44, 18);
            Console.WriteLine($"|{"User".PadRight(nameFieldWidth)}|{"ID",8}|{"Delivery Secret",44}|{"Associated Groups",18}|");
            ConsoleHelper.PrintTableBorder(nameFieldWidth, 8, 44, 18);

            foreach (var user in users.UserDict)
            {
                Console.WriteLine($"|{user.Key.PadRight(nameFieldWidth)}|{user.Value.Id,8}|{user.Value.DeliverySecret,44}|{user.Value.Memberships.Count,18}|");
            }

            ConsoleHelper.PrintTableBorder(nameFieldWidth, 8, 44, 18);

            return 0;
        }

        public static async Task<int> JoinGroups(string username, string[] groups, bool allGroups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(Join(snapshot.Users, snapshot.Nodes, username, groups, allGroups)), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = Join(users, nodes, username, groups, allGroups);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int Join(Users users, Nodes nodes, string username, string[] groups, bool allGroups)
        {
            var commandResult = 0;
            if (allGroups)
                groups = [.. nodes.Groups.Keys];

            foreach (var group in groups)
            {
                if (!allGroups && !nodes.Groups.ContainsKey(group)) // check group existence when group is specified by user.
                {
                    Console.WriteLine($"Group not found: {group}");
                    commandResult -= 2;
                    continue;
                }

                var result = users.AddUserToGroup(username, group);

                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully added {username} to {group}.");
                        break;
                    case 1:
                        Console.WriteLine($"The user is already in group {group}.");
                        break;
                    case -1:
                        Console.WriteLine("User not found.");
                        commandResult--;
                        break;
                    default:
                        Console.WriteLine($"Unknown error: {result}.");
                        commandResult += result;
                        break;
                }
            }

            return commandResult;
        }

        public static async Task<int> LeaveGroups(string username, string[] groups, bool allGroups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(Leave(snapshot.Users, snapshot.Nodes, username, groups, allGroups)), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = Leave(users, nodes, username, groups, allGroups);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int Leave(Users users, Nodes nodes, string username, string[] groups, bool allGroups)
        {
            if (allGroups)
            {
                if (!users.UserDict.TryGetValue(username, out var user))
                {
                    Console.WriteLine($"User not found: {username}");
                    return -2;
                }

                foreach (var group in user.Memberships.Keys.ToArray())
                    if (!nodes.Groups.TryGetValue(group, out var targetGroup) || !targetGroup.IsPublic)
                        user.RemoveFromGroup(group);
                return 0;
            }

            var commandResult = 0;
            foreach (var group in groups)
            {
                if (nodes.Groups.TryGetValue(group, out var targetGroup) && targetGroup.IsPublic)
                {
                    Console.WriteLine($"Error: Group {group} is public; users cannot leave it. Switch it to private first.");
                    commandResult--;
                    continue;
                }

                var result = users.RemoveUserFromGroup(username, group);

                if (result == 1)
                {
                    Console.WriteLine($"User {username} is not in group {group}.");
                    commandResult--;
                }
                else if (result == -2)
                {
                    Console.WriteLine($"User not found: {username}");
                    commandResult -= 2;
                }
            }

            return commandResult;
        }

        public static async Task<int> AddCredential(
            string username,
            string method,
            string password,
            string[] groups,
            bool allGroups,
            SnapshotStore? store = null,
            CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(AddCredentials(snapshot.Users, snapshot.Nodes, username, method, password, groups, allGroups)), cancellationToken);

            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var (commandResult, save) = AddCredentials(users, nodes, username, method, password, groups, allGroups);
            if (!save)
                return commandResult;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static (int Result, bool Changed) AddCredentials(Users users, Nodes nodes, string username, string method, string password, string[] groups, bool allGroups)
        {
            var commandResult = 0;
            if (allGroups)
                groups = [.. nodes.Groups.Keys];

            foreach (var group in groups)
            {
                if (!nodes.Groups.ContainsKey(group))
                {
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    return (-1, false);
                }

                var result = users.AddCredentialToUser(username, group, method, password);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Added {username} => {group}");
                        break;
                    case 1:
                        Console.WriteLine($"The user is already in the group.");
                        break;
                    case 2:
                        Console.WriteLine("The user already has a credential for the group.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: user {username} doesn't exist.");
                        commandResult += result;
                        break;
                    case -2:
                        Console.WriteLine("Error: The provided credential is invalid.");
                        commandResult += result;
                        break;
                    default:
                        Console.WriteLine($"Unknown error: {result}.");
                        commandResult += result;
                        break;
                }
            }

            return (commandResult, true);
        }

        public static async Task<int> RemoveCredentials(string username, string[] groups, bool allGroups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RemoveUserCredentials(snapshot.Users, username, groups, allGroups)), cancellationToken);
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            var commandResult = RemoveUserCredentials(users, username, groups, allGroups);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int RemoveUserCredentials(Users users, string username, string[] groups, bool allGroups)
        {
            var commandResult = 0;
            if (allGroups)
            {
                var result = users.RemoveAllCredentialsFromUser(username);
                if (result == -2)
                {
                    Console.WriteLine($"Error: user {username} doesn't exist.");
                    commandResult += result;
                }
            }

            foreach (var group in groups)
            {
                var result = users.RemoveCredentialFromUser(username, group);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Removed credential of {group} from {username}.");
                        break;
                    case 1:
                        Console.WriteLine($"Warning: user {username} is in group {group} but has no associated credential.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: User {username} is not in group {group}.");
                        commandResult += result;
                        break;
                    case -2:
                        Console.WriteLine($"Error: user {username} doesn't exist.");
                        commandResult += result;
                        break;
                }
            }

            return commandResult;
        }

        public static async Task<int> ListCredentials(string[] usernames, string[] groups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintCredentials(snapshot.Users, usernames, groups);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            return PrintCredentials(users, usernames, groups);
        }

        private static int PrintCredentials(Users users, string[] usernames, string[] groups)
        {
            List<(string username, string group, string method, string password)> filteredCreds = [];

            foreach (var user in users.UserDict)
            {
                if (usernames.Length > 0 && !usernames.Contains(user.Key))
                    continue;

                foreach (var membership in user.Value.Memberships)
                {
                    if (groups.Length > 0 && !groups.Contains(membership.Key))
                        continue;

                    filteredCreds.Add((user.Key, membership.Key, membership.Value.Method, membership.Value.Password));
                }
            }

            Console.WriteLine($"Credentials: {filteredCreds.Count}");

            if (filteredCreds.Count == 0)
            {
                return 0;
            }

            var maxUsernameLength = filteredCreds.Max(x => x.username.Length);
            var maxGroupNameLength = filteredCreds.Max(x => x.group.Length);
            var maxMethodLength = filteredCreds.Max(x => x.method.Length);
            var maxPasswordLength = filteredCreds.Max(x => x.password.Length);

            var usernameFieldWidth = maxUsernameLength > 4 ? maxUsernameLength + 2 : 6;
            var groupNameFieldWidth = maxGroupNameLength > 5 ? maxGroupNameLength + 2 : 7;
            var methodFieldWidth = maxMethodLength > 6 ? maxMethodLength + 2 : 8;
            var passwordFieldWidth = maxPasswordLength > 8 ? maxPasswordLength + 2 : 10;

            ConsoleHelper.PrintTableBorder(usernameFieldWidth, groupNameFieldWidth, methodFieldWidth, passwordFieldWidth);
            Console.WriteLine($"|{"User".PadRight(usernameFieldWidth)}|{"Group".PadRight(groupNameFieldWidth)}|{"Method".PadRight(methodFieldWidth)}|{"Password".PadRight(passwordFieldWidth)}|");
            ConsoleHelper.PrintTableBorder(usernameFieldWidth, groupNameFieldWidth, methodFieldWidth, passwordFieldWidth);

            foreach (var (username, group, method, password) in filteredCreds)
            {
                Console.WriteLine($"|{username.PadRight(usernameFieldWidth)}|{group.PadRight(groupNameFieldWidth)}|{method.PadRight(methodFieldWidth)}|{password.PadRight(passwordFieldWidth)}|");
            }

            ConsoleHelper.PrintTableBorder(usernameFieldWidth, groupNameFieldWidth, methodFieldWidth, passwordFieldWidth);

            return 0;
        }

        public static async Task<int> GetSSLinks(string username, string[] groups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintSSLinks(snapshot.Users, snapshot.Nodes, username, groups);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            return PrintSSLinks(users, nodes, username, groups);
        }

        private static int PrintSSLinks(Users users, Nodes nodes, string username, string[] groups)
        {
            var commandResult = 0;
            var uris = users.GetUserSSUris(username, nodes, groups);
            if (uris is not null)
            {
                foreach (var uri in uris)
                    Console.WriteLine($"{uri.AbsoluteUri}");
            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                commandResult = -2;
            }

            return commandResult;
        }

        public static async Task<int> GetDataUsage(string username, SortBy? sortBy, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintUserDataUsage(snapshot.Users, snapshot.Nodes, snapshot.Settings, username, sortBy);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }
            return PrintUserDataUsage(users, nodes, settings, username, sortBy);
        }

        private static int PrintUserDataUsage(Users users, Nodes nodes, Settings settings, string username, SortBy? sortBy)
        {
            var records = users.GetUserDataUsage(username, nodes);
            if (records is null)
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return -2;
            }

            var maxNameLength = records.Select(x => x.group.Length)
                                       .DefaultIfEmpty()
                                       .Max();
            var nameFieldWidth = maxNameLength > 5 ? maxNameLength + 2 : 7;

            var sortByInEffect = settings.UserDataUsageDefaultSortBy;
            if (sortBy is SortBy currentRunSortBy)
                sortByInEffect = currentRunSortBy;
            switch (sortByInEffect)
            {
                case SortBy.DefaultAscending:
                    break;
                case SortBy.DefaultDescending:
                    records.Reverse();
                    break;
                case SortBy.NameAscending:
                    records = [.. records.OrderBy(x => x.group)];
                    break;
                case SortBy.NameDescending:
                    records = [.. records.OrderByDescending(x => x.group)];
                    break;
                case SortBy.DataUsedAscending:
                    records = [.. records.OrderBy(x => x.bytesUsed)];
                    break;
                case SortBy.DataUsedDescending:
                    records = [.. records.OrderByDescending(x => x.bytesUsed)];
                    break;
                case SortBy.DataRemainingAscending:
                    records = [.. records.OrderBy(x => x.bytesRemaining)];
                    break;
                case SortBy.DataRemainingDescending:
                    records = [.. records.OrderByDescending(x => x.bytesRemaining)];
                    break;
            }

            Console.WriteLine($"{"User",-16}{username,-32}");

            if (users.UserDict.TryGetValue(username, out var user))
            {
                Console.WriteLine($"{"Data used",-16}{InteractionHelper.HumanReadableDataString1024(user.BytesUsed),-32}");
                if (user.BytesRemaining != 0UL)
                    Console.WriteLine($"{"Data remaining",-16}{InteractionHelper.HumanReadableDataString1024(user.BytesRemaining),-32}");
                if (user.DataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Data limit",-16}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes),-32}");
            }

            if (records.All(x => x.bytesRemaining == 0UL)) // Omit data remaining column if no data.
            {
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);
                Console.WriteLine($"|{"Group".PadRight(nameFieldWidth)}|{"Data Used",11}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);

                foreach (var (group, bytesUsed, _) in records)
                {
                    Console.WriteLine($"|{group.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);
            }
            else
            {
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);
                Console.WriteLine($"|{"Group".PadRight(nameFieldWidth)}|{"Data Used",11}|{"Data Remaining",16}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);

                foreach (var (group, bytesUsed, bytesRemaining) in records)
                {
                    Console.Write($"|{group.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");

                    if (bytesRemaining != 0UL)
                        Console.WriteLine($"{InteractionHelper.HumanReadableDataString1024(bytesRemaining),16}|");
                    else
                        Console.WriteLine($"{string.Empty,16}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);
            }

            return 0;
        }

        public static async Task<int> GetDataLimit(string username, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintUserDataLimit(snapshot.Users, username);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            return PrintUserDataLimit(users, username);
        }

        private static int PrintUserDataLimit(Users users, string username)
        {
            if (users.UserDict.TryGetValue(username, out var user))
            {
                Console.WriteLine($"{"User",-24}{username,-32}");
                if (user.DataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Global data limit",-24}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes),-32}");
                if (user.PerGroupDataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Per-group data limit",-24}{InteractionHelper.HumanReadableDataString1024(user.PerGroupDataLimitInBytes),-32}");

                var customLimits = user.Memberships.Where(x => x.Value.DataLimitInBytes > 0UL).Select(x => (x.Key, x.Value.DataLimitInBytes));

                if (!customLimits.Any())
                {
                    return 0;
                }

                var maxNameLength = customLimits.Select(x => x.Key.Length)
                                                .DefaultIfEmpty()
                                                .Max();
                var nameFieldWidth = maxNameLength > 5 ? maxNameLength + 2 : 7;

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);
                Console.WriteLine($"|{"Group".PadRight(nameFieldWidth)}|{"Custom Data Limit",19}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);

                foreach ((var group, var dataLimitInBytes) in customLimits)
                {
                    Console.WriteLine($"|{group.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(dataLimitInBytes),19}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);

                return 0;
            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return -2;
            }
        }

        public static Action<CommandResult> ValidateSetDataLimit(
            Option<ulong?> globalDataLimitOption,
            Option<ulong?> perGroupDataLimitOption,
            Option<string[]> groupsOption) =>
            commandResult =>
        {
            bool hasGlobal = commandResult.GetResult(globalDataLimitOption) is not null;
            bool hasPerGroup = commandResult.GetResult(perGroupDataLimitOption) is not null;
            bool hasGroups = commandResult.GetResult(groupsOption) is not null;

            if (!hasGlobal && !hasPerGroup)
                commandResult.AddError("Please specify either a global data limit with `--global`, or a per-group data limit with `--per-group`.");

            if (!hasPerGroup && hasGroups)
                commandResult.AddError("Custom group targets must be used with per-group limits.");
        };

        public static async Task<int> SetDataLimit(string[] usernames, ulong? global, ulong? perGroup, string[] groups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(SetUserDataLimit(snapshot.Users, usernames, global, perGroup, groups)), cancellationToken);
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            var commandResult = SetUserDataLimit(users, usernames, global, perGroup, groups);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int SetUserDataLimit(Users users, string[] usernames, ulong? global, ulong? perGroup, string[] groups)
        {
            var commandResult = 0;
            if (global is ulong globalDataLimit)
            {
                foreach (var username in usernames)
                {
                    var result = users.SetUserGlobalDataLimit(username, globalDataLimit);
                    switch (result)
                    {
                        case 0:
                            Console.WriteLine($"Global data limit set on {username}.");
                            break;
                        case -1:
                            Console.WriteLine($"Error: user {username} doesn't exist.");
                            break;
                        default:
                            Console.WriteLine($"Unknown error.");
                            break;
                    }
                    commandResult += result;
                }
            }

            if (perGroup is ulong perGroupDataLimit)
            {
                foreach (var username in usernames)
                {
                    if (groups.Length == 0)
                    {
                        var result = users.SetUserPerGroupDataLimit(username, perGroupDataLimit);
                        switch (result)
                        {
                            case 0:
                                Console.WriteLine($"Per-group data limit set on {username}.");
                                break;
                            case -1:
                                Console.WriteLine($"Error: user {username} doesn't exist.");
                                break;
                            default:
                                Console.WriteLine($"Unknown error.");
                                break;
                        }
                        commandResult += result;
                    }
                    else
                    {
                        foreach (var group in groups)
                        {
                            var result = users.SetUserDataLimitInGroup(username, group, perGroupDataLimit);
                            switch (result)
                            {
                                case 0:
                                    Console.WriteLine($"Custom data limit set on {username} in {group}.");
                                    break;
                                case -1:
                                    Console.WriteLine($"Error: user {username} doesn't exist.");
                                    break;
                                case -2:
                                    Console.WriteLine($"Error: user {username} is not in group {group}.");
                                    break;
                                default:
                                    Console.WriteLine($"Unknown error.");
                                    break;
                            }
                            commandResult += result;
                        }
                    }
                }
            }

            return commandResult;
        }

        public static Task<int> OwnGroups(string username, string[] groups, bool allGroups, bool force, SnapshotStore? store = null, CancellationToken cancellationToken = default)
            => ManageGroupOwnership(username, true, groups, allGroups, force, store, cancellationToken);

        public static Task<int> DisownGroups(string username, string[] groups, bool allGroups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
            => ManageGroupOwnership(username, false, groups, allGroups, false, store, cancellationToken);

        public static async Task<int> ManageGroupOwnership(string username, bool own, string[] groups, bool allGroups, bool force = false, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(UpdateGroupOwnership(snapshot.Users, snapshot.Nodes, username, own, groups, allGroups, force)), cancellationToken);
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var (result, save) = UpdateGroupOwnership(users, nodes, username, own, groups, allGroups, force);
            if (!save)
                return result;
            var error = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (error is not null)
            {
                Console.WriteLine(error);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) UpdateGroupOwnership(Users users, Nodes nodes, string username, bool own, string[] groups, bool allGroups, bool force)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            if (users.UserDict.TryGetValue(username, out var user))
            {
                foreach (var groupEntry in nodes.Groups)
                {
                    if (!allGroups && !groups.Contains(groupEntry.Key))
                        continue;

                    if (own)
                    {
                        if (force || groupEntry.Value.OwnerId is null || !users.TryGetUserById(groupEntry.Value.OwnerId.Value, out var ownerEntry))
                        {
                            groupEntry.Value.OwnerId = user.Id;
                            groupEntry.Value.OwnerUuid = null;
                            Console.WriteLine($"Set user {username} as owner of group {groupEntry.Key}.");
                        }
                        else if (groupEntry.Value.OwnerId == user.Id)
                        {
                            Console.WriteLine($"User {username} already is the owner of group {groupEntry.Key}.");
                        }
                        else
                        {
                            Console.WriteLine($"Group {groupEntry.Key} already has owner {ownerEntry.Key}. Disown it first or use `--force` to overwrite.");
                        }
                    }
                    else
                    {
                        if (groupEntry.Value.OwnerId == user.Id)
                        {
                            groupEntry.Value.OwnerId = null;
                            groupEntry.Value.OwnerUuid = null;
                            Console.WriteLine($"Disowned group {groupEntry.Key}.");
                        }
                        else
                        {
                            Console.WriteLine($"Warning: Group {groupEntry.Key} is not owned by user {username}. Skipping.");
                        }
                    }
                }

            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return (-2, false);
            }

            return (0, true);
        }

        public static Task<int> OwnNodes(string username, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool force, SnapshotStore? store = null, CancellationToken cancellationToken = default)
            => ManageNodeOwnership(username, true, groups, allGroups, nodenames, allNodes, force, store, cancellationToken);

        public static Task<int> DisownNodes(string username, string[] groups, bool allGroups, string[] nodenames, bool allNodes, SnapshotStore? store = null, CancellationToken cancellationToken = default)
            => ManageNodeOwnership(username, false, groups, allGroups, nodenames, allNodes, false, store, cancellationToken);

        public static async Task<int> ManageNodeOwnership(string username, bool own, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool force = false, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(UpdateNodeOwnership(snapshot.Users, snapshot.Nodes, username, own, groups, allGroups, nodenames, allNodes, force)), cancellationToken);
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var (result, save) = UpdateNodeOwnership(users, nodes, username, own, groups, allGroups, nodenames, allNodes, force);
            if (!save)
                return result;
            var error = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (error is not null)
            {
                Console.WriteLine(error);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) UpdateNodeOwnership(Users users, Nodes nodes, string username, bool own, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool force)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            if (users.UserDict.TryGetValue(username, out var user))
            {
                foreach (var groupEntry in nodes.Groups)
                {
                    if (!allGroups && !groups.Contains(groupEntry.Key))
                        continue;

                    foreach (var nodeEntry in groupEntry.Value.NodeDict)
                    {
                        if (!allNodes && !nodenames.Contains(nodeEntry.Key))
                            continue;

                        var nodename = nodeEntry.Key;
                        var node = nodeEntry.Value;

                        if (own)
                        {
                            if (force || node.OwnerId is null || !users.TryGetUserById(node.OwnerId.Value, out var ownerEntry))
                            {
                                node.OwnerId = user.Id;
                                node.OwnerUuid = null;
                                Console.WriteLine($"Set user {username} as owner of node {nodename} in group {groupEntry.Key}.");
                            }
                            else if (node.OwnerId == user.Id)
                            {
                                Console.WriteLine($"User {username} already is the owner of node {nodename} in group {groupEntry.Key}.");
                            }
                            else
                            {
                                Console.WriteLine($"Node {nodename} in group {groupEntry.Key} already has owner {ownerEntry.Key}. Disown it first or use `--force` to overwrite.");
                            }
                        }
                        else
                        {
                            if (node.OwnerId == user.Id)
                            {
                                node.OwnerId = null;
                                node.OwnerUuid = null;
                                Console.WriteLine($"Disowned node {nodename} in group {groupEntry.Key}.");
                            }
                            else
                            {
                                Console.WriteLine($"Warning: Node {nodename} in group {groupEntry.Key} is not owned by user {username}. Skipping.");
                            }
                        }
                    }
                }

            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return (-2, false);
            }

            return (0, true);
        }

        public static async Task<int> ListOwnedGroups(string username, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintOwnedGroups(snapshot.Users, snapshot.Nodes, username);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            return PrintOwnedGroups(users, nodes, username);
        }

        private static int PrintOwnedGroups(Users users, Nodes nodes, string username)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            if (users.UserDict.TryGetValue(username, out var user))
            {
                var ownedGroupEntries = nodes.Groups.Where(x => x.Value.OwnerId == user.Id);

                Console.WriteLine($"Owned Groups: {ownedGroupEntries.Count()}");

                foreach (var groupEntry in ownedGroupEntries)
                {
                    Console.WriteLine(groupEntry.Key);
                }
            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return -2;
            }

            return 0;
        }

        public static async Task<int> ListOwnedNodes(string username, string[] groups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintOwnedNodes(snapshot.Users, snapshot.Nodes, username, groups);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            return PrintOwnedNodes(users, nodes, username, groups);
        }

        private static int PrintOwnedNodes(Users users, Nodes nodes, string username, string[] groups)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            if (users.UserDict.TryGetValue(username, out var user))
            {
                var totalCount = 0;

                foreach (var groupEntry in nodes.Groups)
                {
                    if (groups.Length > 0 && !groups.Contains(groupEntry.Key))
                        continue;

                    var ownedNodeEntries = groupEntry.Value.NodeDict.Where(x => x.Value.OwnerId == user.Id);

                    if (ownedNodeEntries.Any())
                    {
                        totalCount += ownedNodeEntries.Count();

                        Console.WriteLine($"From group {groupEntry.Key}: {ownedNodeEntries.Count()}");

                        foreach (var nodeEntry in ownedNodeEntries)
                        {
                            Console.WriteLine(nodeEntry.Key);
                        }

                        Console.WriteLine();
                    }
                }

                Console.WriteLine($"Total owned nodes: {totalCount}");
            }
            else
            {
                Console.WriteLine($"Error: user {username} doesn't exist.");
                return -2;
            }

            return 0;
        }
    }
}
