using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;
using System.CommandLine.Parsing;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace ShadowsocksUriGenerator.CLI
{
    public static class GroupCommand
    {
        public static async Task<int> Add(
            string[] groups,
            string? owner,
            string? groupType,
            Uri? ssmv1BaseUri,
            string? ssmv1ServerMethod,
            SnapshotStore? store = null,
            CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(AddGroups(snapshot.Nodes, snapshot.Users, groups, owner, groupType, ssmv1BaseUri, ssmv1ServerMethod)), cancellationToken);

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;

            Users? users = null;
            if (!string.IsNullOrEmpty(owner))
            {
                var (loadedUsers, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
                if (loadUsersErrMsg is not null)
                {
                    Console.WriteLine(loadUsersErrMsg);
                    return 1;
                }
                users = loadedUsers;
            }
            var commandResult = AddGroups(nodes, users, groups, owner, groupType, ssmv1BaseUri, ssmv1ServerMethod);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int AddGroups(Nodes nodes, Users? users, string[] groups, string? owner, string? groupType, Uri? ssmv1BaseUri, string? ssmv1ServerMethod)
        {
            bool? isPublic = groupType switch
            {
                null => null,
                "public" => true,
                "private" => false,
                _ => null,
            };
            if (groupType is not null && isPublic is null)
            {
                Console.WriteLine("Error: Group type must be public or private.");
                return -1;
            }

            int? ownerId = null;
            if (!string.IsNullOrEmpty(owner))
            {
                if (users is not null && users.UserDict.TryGetValue(owner, out var targetUser))
                    ownerId = targetUser.Id;
                else
                    Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
            }
            var commandResult = 0;
            foreach (var group in groups)
            {
                var result = nodes.AddGroup(group, ownerId, ssmv1BaseUri, ssmv1ServerMethod);
                if (result == 0 && isPublic is bool isPublicValue)
                    nodes.Groups[group].IsPublic = isPublicValue;
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Added {group}.");
                        break;
                    case 1:
                        Console.WriteLine($"{group} already exists.");
                        break;
                    default:
                        Console.WriteLine($"Unknown error.");
                        break;
                }
                commandResult += result;
            }
            return commandResult;
        }

        public static async Task<int> Edit(
            string[] groups,
            string? owner,
            string? groupType,
            Uri? ssmv1BaseUri,
            string? ssmv1ServerMethod,
            bool unsetOwner,
            bool unsetSSMv1BaseUri,
            SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(EditGroups(snapshot.Users, snapshot.Nodes, groups, owner, groupType, ssmv1BaseUri, ssmv1ServerMethod, unsetOwner, unsetSSMv1BaseUri)), cancellationToken);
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
            var (commandResult, save) = EditGroups(users, nodes, groups, owner, groupType, ssmv1BaseUri, ssmv1ServerMethod, unsetOwner, unsetSSMv1BaseUri);
            if (!save)
                return commandResult;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static (int Result, bool Changed) EditGroups(Users users, Nodes nodes, string[] groups, string? owner, string? groupType, Uri? ssmv1BaseUri, string? ssmv1ServerMethod, bool unsetOwner, bool unsetSSMv1BaseUri)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            bool? isPublic = groupType switch
            {
                null => null,
                "public" => true,
                "private" => false,
                _ => null,
            };
            if (groupType is not null && isPublic is null)
            {
                Console.WriteLine("Error: Group type must be public or private.");
                return (-1, false);
            }

            int? ownerId = null;
            if (!string.IsNullOrEmpty(owner))
            {
                if (users.UserDict.TryGetValue(owner, out var targetUser))
                {
                    ownerId = targetUser.Id;
                }
                else
                {
                    Console.WriteLine($"Error: The specified owner {owner} is not a user.");
                    return (-1, false);
                }
            }

            var commandResult = 0;

            foreach (var group in groups)
            {
                if (nodes.Groups.TryGetValue(group, out var targetGroup))
                {
                    if (ownerId is not null)
                    {
                        targetGroup.OwnerId = ownerId;
                        targetGroup.OwnerUuid = null;
                        Console.WriteLine($"Set user {owner} as owner of group {group}.");
                    }

                    if (isPublic is bool isPublicValue)
                    {
                        targetGroup.IsPublic = isPublicValue;
                        Console.WriteLine($"Set group {group} to {(isPublicValue ? "public" : "private")}.");
                    }

                    if (ssmv1BaseUri is not null)
                    {
                        targetGroup.SSMv1Server = new()
                        {
                            BaseUri = ssmv1BaseUri,
                        };
                        Console.WriteLine($"Set SSMv1 base URI of group {group} to {ssmv1BaseUri.OriginalString}.");
                    }

                    if (ssmv1ServerMethod is not null)
                    {
                        if (targetGroup.SSMv1Server is not null)
                        {
                            targetGroup.SSMv1Server.ServerMethod = ssmv1ServerMethod;
                            Console.WriteLine($"Set SSMv1 server method of group {group} to {ssmv1ServerMethod}.");
                        }
                        else
                        {
                            Console.WriteLine("Error: SSMv1 server method can only be set if SSMv1 base URI is set.");
                            commandResult -= 1;
                        }
                    }

                    if (unsetOwner)
                    {
                        targetGroup.OwnerId = null;
                        targetGroup.OwnerUuid = null;
                        Console.WriteLine($"Unset owner of group {group}.");
                    }

                    if (unsetSSMv1BaseUri)
                    {
                        targetGroup.RemoveSSMv1Server(group, users);
                        Console.WriteLine($"Unset SSMv1 base URI of group {group}.");
                    }
                }
                else
                {
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    commandResult -= 2;
                }
            }

            return (commandResult, true);
        }

        public static async Task<int> Rename(string oldName, string newName, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RenameGroup(snapshot.Users, snapshot.Nodes, oldName, newName)), cancellationToken);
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
            var result = RenameGroup(users, nodes, oldName, newName);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return result;
        }

        private static int RenameGroup(Users users, Nodes nodes, string oldName, string newName)
        {
            var result = nodes.RenameGroup(oldName, newName);
            switch (result)
            {
                case 0:
                    users.UpdateCredentialGroupsForAllUsers(oldName, newName);
                    break;
                case -1:
                    Console.WriteLine($"Error: Group {oldName} doesn't exist.");
                    break;
                case -2:
                    Console.WriteLine($"A group with the new name already exists: {newName}");
                    break;
                default:
                    Console.WriteLine($"Unknown error.");
                    break;
            }

            return result;
        }

        public static async Task<int> Remove(string[] groups, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RemoveGroups(snapshot.Users, snapshot.Nodes, groups)), cancellationToken);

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
            var commandResult = RemoveGroups(users, nodes, groups);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int RemoveGroups(Users users, Nodes nodes, string[] groups)
        {
            var commandResult = 0;
            users.RemoveAllUsersFromGroups(groups);

            foreach (var group in groups)
            {
                if (nodes.RemoveGroup(group))
                    Console.WriteLine($"Removed {group}.");
                else
                {
                    Console.WriteLine($"Error: {group} doesn't exist.");
                    commandResult -= 1;
                }
            }

            return commandResult;
        }

        public static async Task<int> List(bool namesOnly, bool onePerLine, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintGroups(snapshot.Users, snapshot.Nodes, namesOnly, onePerLine);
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
            return PrintGroups(users, nodes, namesOnly, onePerLine);
        }

        private static int PrintGroups(Users users, Nodes nodes, bool namesOnly, bool onePerLine)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            List<(string group, int nodesCount, string owner, string type, string ssmv1Status, string outlineServerStatus)> groups = [];

            foreach (var groupEntry in nodes.Groups)
            {
                var group = groupEntry.Key;
                var nodesCount = groupEntry.Value.NodeDict.Count;
                var ownerId = groupEntry.Value.OwnerId;
                var owner = ownerId is null
                    ? "N/A"
                    : users.TryGetUserById(ownerId.Value, out var userEntry)
                    ? userEntry.Key
                    : "N/A";
                var groupType = groupEntry.Value.IsPublic ? "public" : "private";
                var ssmv1Status = groupEntry.Value.SSMv1Server is not null ? "Yes" : "No";
                var outlineServerStatus = groupEntry.Value.OutlineApiKey is not null ? "Yes" : "No";

                groups.Add((group, nodesCount, owner, groupType, ssmv1Status, outlineServerStatus));
            }

            Console.WriteLine($"Groups: {groups.Count}");

            if (groups.Count == 0)
            {
                return 0;
            }

            if (namesOnly)
            {
                var groupNames = groups.Select(x => x.group);
                ConsoleHelper.PrintNameList(groupNames, onePerLine);
                return 0;
            }

            var maxGroupNameLength = groups.Max(x => x.group.Length);
            var maxOwnerNameLength = groups.Max(x => x.owner?.Length ?? 0);
            var maxTypeLength = groups.Max(x => x.type.Length);

            const string groupNameColumnHeading = "Group";
            const string nrNodesColumnHeading = "Number of Nodes";
            const string ownerNameColumnHeading = "Owner";
            const string typeColumnHeading = "Type";
            const string ssmv1ColumnHeading = "SSMv1";
            const string outlineServerColumnHeading = "Outline Server";
            int groupNameFieldWidth = maxGroupNameLength > groupNameColumnHeading.Length ? maxGroupNameLength + 1 : groupNameColumnHeading.Length + 1;
            int nrNodesColumnWidth = 1 + nrNodesColumnHeading.Length;
            int ownerNameFieldWidth = maxOwnerNameLength > ownerNameColumnHeading.Length ? 1 + maxOwnerNameLength : 1 + ownerNameColumnHeading.Length;
            int typeColumnWidth = 1 + (maxTypeLength > typeColumnHeading.Length ? maxTypeLength : typeColumnHeading.Length);
            int ssmv1ColumnWidth = 1 + ssmv1ColumnHeading.Length;
            int outlineServerColumnWidth = 1 + outlineServerColumnHeading.Length;

            ConsoleHelper.PrintTableBorder(groupNameFieldWidth, nrNodesColumnWidth, ownerNameFieldWidth, typeColumnWidth, ssmv1ColumnWidth, outlineServerColumnWidth);
            Console.WriteLine($"|{groupNameColumnHeading.PadRight(groupNameFieldWidth)}|{nrNodesColumnHeading.PadLeft(nrNodesColumnWidth)}|{ownerNameColumnHeading.PadLeft(ownerNameFieldWidth)}|{typeColumnHeading.PadLeft(typeColumnWidth)}|{ssmv1ColumnHeading.PadLeft(ssmv1ColumnWidth)}|{outlineServerColumnHeading.PadLeft(outlineServerColumnWidth)}|");
            ConsoleHelper.PrintTableBorder(groupNameFieldWidth, nrNodesColumnWidth, ownerNameFieldWidth, typeColumnWidth, ssmv1ColumnWidth, outlineServerColumnWidth);

            foreach (var (group, nodesCount, owner, type, ssmv1Status, outlineServerStatus) in groups)
            {
                Console.WriteLine($"|{group.PadRight(groupNameFieldWidth)}|{nodesCount.ToString().PadLeft(nrNodesColumnWidth)}|{owner.PadLeft(ownerNameFieldWidth)}|{type.PadLeft(typeColumnWidth)}|{ssmv1Status.PadLeft(ssmv1ColumnWidth)}|{outlineServerStatus.PadLeft(outlineServerColumnWidth)}|");
            }

            ConsoleHelper.PrintTableBorder(groupNameFieldWidth, nrNodesColumnWidth, ownerNameFieldWidth, typeColumnWidth, ssmv1ColumnWidth, outlineServerColumnWidth);

            return 0;
        }

        public static async Task<int> Get(string group, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintGroup(snapshot.Users, snapshot.Nodes, group);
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
            return PrintGroup(users, nodes, group);
        }

        private static int PrintGroup(Users users, Nodes nodes, string group)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            if (!nodes.Groups.TryGetValue(group, out var targetGroup))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return -2;
            }

            var ownerId = targetGroup.OwnerId;
            var owner = ownerId is null
                ? "N/A"
                : users.TryGetUserById(ownerId.Value, out var userEntry)
                ? userEntry.Key
                : "N/A";
            var ssmv1Status = targetGroup.SSMv1Server is null ? "N/A" : "Configured";

            Console.WriteLine($"Group: {group}");
            Console.WriteLine($"Owner: {owner}");
            Console.WriteLine($"Type: {(targetGroup.IsPublic ? "public" : "private")}");
            Console.WriteLine($"SSMv1: {ssmv1Status}");

            if (targetGroup.SSMv1Server is not null)
            {
                Console.WriteLine($"    * Base URI:      {targetGroup.SSMv1Server.BaseUri}");
                Console.WriteLine($"    * Server method: {targetGroup.SSMv1Server.ServerMethod}");
                if (targetGroup.SSMv1Server.ServerInfo is not null)
                {
                    Console.WriteLine($"    * API server:    {targetGroup.SSMv1Server.ServerInfo.Server}");
                    Console.WriteLine($"    * API version:   {targetGroup.SSMv1Server.ServerInfo.ApiVersion}");
                }
            }

            return 0;
        }

        public static async Task<int> AddUsers(string group, string[] usernames, bool allUsers, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(AddGroupUsers(snapshot.Users, snapshot.Nodes, group, usernames, allUsers)), cancellationToken);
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
            var (result, save) = AddGroupUsers(users, nodes, group, usernames, allUsers);
            if (!save)
                return result;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) AddGroupUsers(Users users, Nodes nodes, string group, string[] usernames, bool allUsers)
        {
            var commandResult = 0;
            if (!nodes.Groups.ContainsKey(group))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return (-2, false);
            }
            if (nodes.Groups[group].IsPublic)
            {
                Console.WriteLine($"Group {group} is public; every user is already a member.");
                return (0, false);
            }

            if (allUsers)
            {
                foreach (var userEntry in users.UserDict)
                {
                    var username = userEntry.Key;
                    var user = userEntry.Value;

                    var result = user.AddToGroup(group);
                    if (result)
                        Console.WriteLine($"Successfully added {username} to {group}.");
                    else
                        Console.WriteLine($"User {username} is already in group {group}.");
                }
            }

            foreach (var username in usernames)
            {
                var result = users.AddUserToGroup(username, group);

                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully added {username} to {group}.");
                        break;
                    case 1:
                        Console.WriteLine($"User {username} is already in group {group}.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: user {username} doesn't exist.");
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

        public static async Task<int> RemoveUsers(string group, string[] usernames, bool allUsers, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(RemoveGroupUsers(snapshot.Users, snapshot.Nodes, group, usernames, allUsers)), cancellationToken);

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
            var (result, save) = RemoveGroupUsers(users, nodes, group, usernames, allUsers);
            if (!save)
                return result;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) RemoveGroupUsers(Users users, Nodes nodes, string group, string[] usernames, bool allUsers)
        {
            var commandResult = 0;
            if (!nodes.Groups.ContainsKey(group))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return (-2, false);
            }
            if (nodes.Groups[group].IsPublic)
            {
                Console.WriteLine($"Error: Group {group} is public. Switch it to private before removing members.");
                return (-1, false);
            }

            if (allUsers)
            {
                foreach (var userEntry in users.UserDict)
                    _ = userEntry.Value.RemoveFromGroup(group);
            }

            foreach (var username in usernames)
            {
                var result = users.RemoveUserFromGroup(username, group);
                switch (result)
                {
                    case 1:
                        Console.WriteLine($"User {username} is not in group {group}.");
                        break;
                    case -2:
                        Console.WriteLine($"Error: user {username} doesn't exist.");
                        commandResult += result;
                        break;
                }
            }

            return (commandResult, true);
        }

        public static async Task<int> ListUsers(string group, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintGroupUsers(snapshot.Users, group);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            return PrintGroupUsers(users, group);
        }

        private static int PrintGroupUsers(Users users, string group)
        {
            List<(string username, string method, string password)> members = [];

            foreach (var user in users.UserDict)
            {
                if (user.Value.Memberships.TryGetValue(group, out var memberInfo))
                {
                    members.Add((user.Key, memberInfo.Method, memberInfo.Password));
                }
            }

            Console.WriteLine($"Group: {group}");
            Console.WriteLine($"Members: {members.Count}");

            if (members.Count == 0)
            {
                return 0;
            }

            var maxUsernameLength = members.Max(x => x.username.Length);
            var maxMethodLength = members.Max(x => x.method.Length);
            var maxPasswordLength = members.Max(x => x.password.Length);

            var usernameFieldWidth = maxUsernameLength > 4 ? maxUsernameLength + 2 : 6;
            var methodFieldWidth = maxMethodLength > 6 ? maxMethodLength + 2 : 8;
            var passwordFieldWidth = maxPasswordLength > 8 ? maxPasswordLength + 2 : 10;

            ConsoleHelper.PrintTableBorder(usernameFieldWidth, methodFieldWidth, passwordFieldWidth);
            Console.WriteLine($"|{"User".PadRight(usernameFieldWidth)}|{"Method".PadLeft(methodFieldWidth)}|{"Password".PadLeft(passwordFieldWidth)}|");
            ConsoleHelper.PrintTableBorder(usernameFieldWidth, methodFieldWidth, passwordFieldWidth);

            foreach (var (username, method, password) in members)
            {
                Console.WriteLine($"|{username.PadRight(usernameFieldWidth)}|{method.PadLeft(methodFieldWidth)}|{password.PadLeft(passwordFieldWidth)}|");
            }

            ConsoleHelper.PrintTableBorder(usernameFieldWidth, methodFieldWidth, passwordFieldWidth);

            return 0;
        }

        public static async Task<int> ListUserPSKs(string group, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return await PrintGroupPsks(snapshot.Users, group);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }
            return await PrintGroupPsks(users, group);
        }

        private static async Task<int> PrintGroupPsks(Users users, string group)
        {
            JsonWriterOptions options = new()
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                Indented = true,
                IndentSize = 4,
            };

            await using (Stream stream = Console.OpenStandardOutput())
            {
                await using Utf8JsonWriter writer = new(stream, options);

                writer.WriteStartObject();

                foreach (var user in users.UserDict)
                {
                    if (user.Value.Memberships.TryGetValue(group, out var memberInfo) && memberInfo.HasCredential)
                    {
                        writer.WriteString(user.Key, memberInfo.Password);
                    }
                }

                writer.WriteEndObject();
            }

            Console.WriteLine();
            return 0;
        }

        public static async Task<int> AddCredential(
            string group,
            string method,
            string password,
            string[] usernames,
            bool allUsers,
            SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(AddGroupCredentials(snapshot.Users, snapshot.Nodes, group, method, password, usernames, allUsers)), cancellationToken);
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
            var (result, save) = AddGroupCredentials(users, nodes, group, method, password, usernames, allUsers);
            if (!save)
                return result;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) AddGroupCredentials(Users users, Nodes nodes, string group, string method, string password, string[] usernames, bool allUsers)
        {
            var commandResult = 0;
            if (!nodes.Groups.ContainsKey(group))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return (-2, false);
            }

            if (allUsers)
            {
                foreach (var userEntry in users.UserDict)
                {
                    var result = userEntry.Value.AddCredential(group, method, password);
                    switch (result)
                    {
                        case 0:
                            Console.WriteLine($"Added group credential to {userEntry.Key}.");
                            break;
                        case 2:
                            Console.WriteLine($"User {userEntry.Key} already has a credential for the group.");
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
            }

            foreach (var username in usernames)
            {
                var result = users.AddCredentialToUser(username, group, method, password);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Added group credential to {username}.");
                        break;
                    case 2:
                        Console.WriteLine($"User {username} already has a credential for the group.");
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

        public static async Task<int> GenerateCredentials(
            string group,
            string method,
            string[] usernames,
            bool allUsers,
            bool overwriteExisting,
            SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(GenerateGroupCredentials(snapshot.Users, snapshot.Nodes, group, method, usernames, allUsers, overwriteExisting)), cancellationToken);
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
            var (result, save) = GenerateGroupCredentials(users, nodes, group, method, usernames, allUsers, overwriteExisting);
            if (!save)
                return result;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) GenerateGroupCredentials(Users users, Nodes nodes, string group, string method, string[] usernames, bool allUsers, bool overwriteExisting)
        {
            var commandResult = 0;
            if (!nodes.Groups.ContainsKey(group))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return (-2, false);
            }

            if (allUsers)
            {
                foreach (var userEntry in users.UserDict)
                {
                    var result = userEntry.Value.GenerateCredential(group, method, overwriteExisting);
                    switch (result)
                    {
                        case 0:
                            Console.WriteLine($"Generated group credential for {userEntry.Key}.");
                            break;
                        case 2:
                            Console.WriteLine($"User {userEntry.Key} already has a credential for the group. Remove it first or use `--force` to overwrite it.");
                            break;
                        default:
                            Console.WriteLine($"Unknown error: {result}.");
                            commandResult += result;
                            break;
                    }
                }
            }

            foreach (var username in usernames)
            {
                var result = users.GenerateCredentialForUser(username, group, method, overwriteExisting);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Generated group credential for {username}.");
                        break;
                    case 2:
                        Console.WriteLine($"User {username} already has a credential for the group. Remove it first or use `--force` to overwrite it.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: user {username} doesn't exist.");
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

        public static async Task<int> RemoveCredentials(string group, string[] usernames, bool allUsers, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, _) => Task.FromResult(RemoveGroupCredentials(snapshot.Users, snapshot.Nodes, group, usernames, allUsers)), cancellationToken);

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
            var (result, save) = RemoveGroupCredentials(users, nodes, group, usernames, allUsers);
            if (!save)
                return result;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            return result;
        }

        private static (int Result, bool Changed) RemoveGroupCredentials(Users users, Nodes nodes, string group, string[] usernames, bool allUsers)
        {
            var commandResult = 0;
            if (!nodes.Groups.ContainsKey(group))
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return (-2, false);
            }

            if (allUsers)
            {
                users.RemoveCredentialsFromAllUsers(group);
            }

            foreach (var username in usernames)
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

            return (commandResult, true);
        }

        public static async Task<int> GetDataUsage(string group, SortBy? sortBy, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintGroupDataUsage(snapshot.Users, snapshot.Nodes, snapshot.Settings, group, sortBy);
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
            return PrintGroupDataUsage(users, nodes, settings, group, sortBy);
        }

        private static int PrintGroupDataUsage(Users users, Nodes nodes, Settings settings, string group, SortBy? sortBy)
        {
            var records = nodes.GetGroupDataUsage(group, users);

            if (records is null)
            {
                Console.WriteLine($"Error: group {group} doesn't exist.");
                return -2;
            }

            var maxNameLength = records.Select(x => x.username.Length)
                                       .DefaultIfEmpty()
                                       .Max();
            var nameFieldWidth = maxNameLength > 4 ? maxNameLength + 2 : 6;

            var sortByInEffect = settings.GroupDataUsageDefaultSortBy;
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
                    records = [.. records.OrderBy(x => x.username)];
                    break;
                case SortBy.NameDescending:
                    records = [.. records.OrderByDescending(x => x.username)];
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

            Console.WriteLine($"{"Group",-16}{group,-32}");

            if (nodes.Groups.TryGetValue(group, out var targetGroup))
            {
                Console.WriteLine($"{"Data used",-16}{InteractionHelper.HumanReadableDataString1024(targetGroup.BytesUsed),-32}");
                if (targetGroup.BytesRemaining != 0UL)
                    Console.WriteLine($"{"Data remaining",-16}{InteractionHelper.HumanReadableDataString1024(targetGroup.BytesRemaining),-32}");
                if (targetGroup.DataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Data limit",-16}{InteractionHelper.HumanReadableDataString1024(targetGroup.DataLimitInBytes),-32}");
            }

            if (records.All(x => x.bytesRemaining == 0UL)) // Omit data remaining column if no data.
            {
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);
                Console.WriteLine($"|{"User".PadRight(nameFieldWidth)}|{"Data Used",11}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);

                foreach (var (username, bytesUsed, _) in records)
                {
                    Console.WriteLine($"|{username.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11);
            }
            else
            {
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);
                Console.WriteLine($"|{"User".PadRight(nameFieldWidth)}|{"Data Used",11}|{"Data Remaining",16}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);

                foreach (var (username, bytesUsed, bytesRemaining) in records)
                {
                    Console.Write($"|{username.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(bytesUsed),11}|");

                    if (bytesRemaining != 0UL)
                        Console.WriteLine($"{InteractionHelper.HumanReadableDataString1024(bytesRemaining),16}|");
                    else
                        Console.WriteLine($"{string.Empty,16}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 11, 16);
            }

            return 0;
        }

        public static async Task<int> GetDataLimit(string group, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintGroupDataLimit(snapshot.Nodes, group);
            }
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            return PrintGroupDataLimit(nodes, group);
        }

        private static int PrintGroupDataLimit(Nodes nodes, string group)
        {
            if (nodes.Groups.TryGetValue(group, out var targetGroup))
            {
                Console.WriteLine($"{"Group",-24}{group,-32}");
                if (targetGroup.DataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Global data limit",-24}{InteractionHelper.HumanReadableDataString1024(targetGroup.DataLimitInBytes),-32}");
                if (targetGroup.PerUserDataLimitInBytes != 0UL)
                    Console.WriteLine($"{"Per-user data limit",-24}{InteractionHelper.HumanReadableDataString1024(targetGroup.PerUserDataLimitInBytes),-32}");

                var outlineAccessKeyCustomLimits = targetGroup.OutlineAccessKeys?.Where(x => x.DataLimit is not null).Select(x => (x.Name, x.DataLimit!.Bytes));

                if (outlineAccessKeyCustomLimits is null || !outlineAccessKeyCustomLimits.Any())
                {
                    return 0;
                }

                var maxNameLength = outlineAccessKeyCustomLimits.Select(x => x.Name.Length)
                                                                .DefaultIfEmpty()
                                                                .Max();
                var nameFieldWidth = maxNameLength > 4 ? maxNameLength + 2 : 6;

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);
                Console.WriteLine($"|{"User".PadRight(nameFieldWidth)}|{"Custom Data Limit",19}|");
                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);

                foreach ((var username, var dataLimitInBytes) in outlineAccessKeyCustomLimits)
                {
                    Console.WriteLine($"|{username.PadRight(nameFieldWidth)}|{InteractionHelper.HumanReadableDataString1024(dataLimitInBytes),19}|");
                }

                ConsoleHelper.PrintTableBorder(nameFieldWidth, 19);

                return 0;
            }
            else
            {
                Console.WriteLine($"Error: group {group} doesn't exist.");
                return -2;
            }
        }

        public static Action<CommandResult> ValidateSetDataLimit(
            Option<ulong?> globalDataLimitOption,
            Option<ulong?> perUserDataLimitOption,
            Option<string[]> usernamesOption) =>
            commandResult =>
        {
            bool hasGlobal = commandResult.GetResult(globalDataLimitOption) is not null;
            bool hasPerUser = commandResult.GetResult(perUserDataLimitOption) is not null;
            bool hasUsernames = commandResult.GetResult(usernamesOption) is not null;

            if (!hasGlobal && !hasPerUser)
                commandResult.AddError("Please specify either a global data limit with `--global`, or a per-user data limit with `--per-user`.");

            if (!hasPerUser && hasUsernames)
                commandResult.AddError("Custom user targets must be used with per-user limits.");
        };

        public static async Task<int> SetDataLimit(
            string[] groups,
            ulong? global,
            ulong? perUser,
            string[] usernames,
            SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(SetGroupDataLimit(snapshot.Users, snapshot.Nodes, groups, global, perUser, usernames)), cancellationToken);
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
            var commandResult = SetGroupDataLimit(users, nodes, groups, global, perUser, usernames);
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int SetGroupDataLimit(Users users, Nodes nodes, string[] groups, ulong? global, ulong? perUser, string[] usernames)
        {
            var commandResult = 0;
            if (global is ulong globalDataLimit)
            {
                foreach (var group in groups)
                {
                    var result = nodes.SetGroupGlobalDataLimit(group, globalDataLimit);
                    switch (result)
                    {
                        case 0:
                            Console.WriteLine($"Global data limit set on {group}.");
                            break;
                        case -2:
                            Console.WriteLine($"Error: Group {group} doesn't exist.");
                            break;
                        default:
                            Console.WriteLine($"Unknown error.");
                            break;
                    }
                    commandResult += result;
                }
            }

            if (perUser is ulong perUserDataLimit)
            {
                foreach (var group in groups)
                {
                    if (usernames.Length == 0)
                    {
                        var result = nodes.SetGroupPerUserDataLimit(group, perUserDataLimit);
                        switch (result)
                        {
                            case 0:
                                Console.WriteLine($"Per-user data limit set on {group}.");
                                break;
                            case -2:
                                Console.WriteLine($"Error: Group {group} doesn't exist.");
                                break;
                            default:
                                Console.WriteLine($"Unknown error.");
                                break;
                        }
                        commandResult += result;
                    }
                    else
                    {
                        foreach (var username in usernames)
                        {
                            var result = users.SetUserDataLimitInGroup(username, group, perUserDataLimit);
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

        public static async Task<int> PullAsync(ReadOnlyMemory<string> groupNames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, token) => SyncGroups(snapshot.Users, snapshot.Nodes, snapshot.Settings, groupNames, true, token), cancellationToken);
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

            var (commandResult, save) = await SyncGroups(users, nodes, settings, groupNames, true, cancellationToken);
            if (!save)
                return commandResult;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }

            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }

            return commandResult;
        }

        public static async Task<int> DeployAsync(ReadOnlyMemory<string> groupNames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
                return await store.ExecuteWriteIfChangedAsync((snapshot, token) => SyncGroups(snapshot.Users, snapshot.Nodes, snapshot.Settings, groupNames, false, token), cancellationToken);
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

            var (commandResult, save) = await SyncGroups(users, nodes, settings, groupNames, false, cancellationToken);
            if (!save)
                return commandResult;
            var saveUsersErrMsg = await Users.SaveUsersAsync(users, cancellationToken);
            if (saveUsersErrMsg is not null)
            {
                Console.WriteLine(saveUsersErrMsg);
                return 1;
            }

            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }

            return commandResult;
        }

        private static async Task<(int Result, bool Changed)> SyncGroups(Users users, Nodes nodes, Settings settings, ReadOnlyMemory<string> groupNames, bool pull, CancellationToken cancellationToken)
        {
            try
            {
                if (pull)
                    await nodes.PullGroupsAsync(groupNames, users, settings, cancellationToken);
                else
                    await nodes.DeployGroupsAsync(groupNames, users, settings, cancellationToken);
                return (0, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (AggregateException ex)
            {
                Console.Error.WriteLine(ex);
                return (1, true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return (1, false);
            }
        }
    }
}
