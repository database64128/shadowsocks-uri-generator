using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;
using System.CommandLine.Parsing;

namespace ShadowsocksUriGenerator.CLI
{
    public static class NodeCommand
    {
        public static Action<CommandResult> ValidateNodePlugin(
            Option<string?> pluginNameOption,
            Option<string?> pluginVersionOption,
            Option<string?> pluginOptionsOption,
            Option<string?> pluginArgumentsOption,
            Option<bool> unsetPluginOption) =>
            commandResult =>
        {
            bool hasPluginName = commandResult.GetResult(pluginNameOption) is not null;
            bool hasPluginVersion = commandResult.GetResult(pluginVersionOption) is not null;
            bool hasPluginOptions = commandResult.GetResult(pluginOptionsOption) is not null;
            bool hasPluginArguments = commandResult.GetResult(pluginArgumentsOption) is not null;
            bool hasUnsetPlugin = commandResult.GetValue(unsetPluginOption);

            if (!hasPluginName && (hasPluginVersion || hasPluginOptions || hasPluginArguments))
                commandResult.AddError("You didn't specify a plugin.");

            if (hasPluginName && hasUnsetPlugin)
                commandResult.AddError("You can't set and unset plugin at the same time.");
        };

        public static async Task<int> Add(
            string group,
            string nodename,
            string host,
            int port,
            string? pluginName,
            string? pluginVersion,
            string? pluginOptions,
            string? pluginArguments,
            string? owner,
            string[] tags,
            string[] identityPSKs,
            CancellationToken cancellationToken = default,
            SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(AddNode(snapshot.Nodes, snapshot.Users, group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, owner, tags, identityPSKs)), cancellationToken);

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
            var result = AddNode(nodes, users, group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, owner, tags, identityPSKs);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return result;
        }

        private static int AddNode(Nodes nodes, Users? users, string group, string nodename, string host, int port, string? pluginName, string? pluginVersion, string? pluginOptions, string? pluginArguments, string? owner, string[] tags, string[] identityPSKs)
        {
            int? ownerId = null;
            if (!string.IsNullOrEmpty(owner))
            {
                if (users is not null && users.UserDict.TryGetValue(owner, out var targetUser))
                    ownerId = targetUser.Id;
                else
                    Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
            }

            // Deduplicate tags.
            tags = [.. tags.Distinct(StringComparer.OrdinalIgnoreCase)];

            var result = nodes.AddNodeToGroupByOwnerId(group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, ownerId, tags, identityPSKs);
            switch (result)
            {
                case 0:
                    Console.WriteLine($"Added {nodename} to group {group}.");
                    break;
                case -1:
                    Console.WriteLine($"Error: A node with the name {nodename} already exists in group {group}.");
                    break;
                case -2:
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    break;
                case -3:
                    Console.WriteLine($"Error: Invalid port number: {port}.");
                    break;
                default:
                    Console.WriteLine($"Unknown error.");
                    break;
            }
            return result;
        }

        public static async Task<int> Edit(
            string group,
            string nodename,
            string? host,
            int port,
            string? pluginName,
            string? pluginVersion,
            string? pluginOptions,
            string? pluginArguments,
            bool unsetPlugin,
            string? owner,
            bool unsetOwner,
            bool clearTags,
            string[] addTags,
            string[] removeTags,
            string[] identityPSKs,
            bool clearIPSKs,
            CancellationToken cancellationToken = default,
            SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(EditNode(snapshot.Nodes, snapshot.Users, group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, unsetPlugin, owner, unsetOwner, clearTags, addTags, removeTags, identityPSKs, clearIPSKs)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            Users? users = null;
            if (!string.IsNullOrEmpty(owner) && nodes.Groups.TryGetValue(group, out var target) && target.NodeDict.ContainsKey(nodename))
            {
                var (loadedUsers, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
                if (loadUsersErrMsg is not null)
                {
                    Console.WriteLine(loadUsersErrMsg);
                    return 1;
                }
                users = loadedUsers;
            }
            var result = EditNode(nodes, users, group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, unsetPlugin, owner, unsetOwner, clearTags, addTags, removeTags, identityPSKs, clearIPSKs);
            if (result != 0)
                return result;
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return 0;
        }

        private static int EditNode(Nodes nodes, Users? users, string group, string nodename, string? host, int port, string? pluginName, string? pluginVersion, string? pluginOptions, string? pluginArguments, bool unsetPlugin, string? owner, bool unsetOwner, bool clearTags, string[] addTags, string[] removeTags, string[] identityPSKs, bool clearIPSKs)
        {
            if (nodes.Groups.TryGetValue(group, out var targetGroup))
            {
                if (targetGroup.NodeDict.TryGetValue(nodename, out var node))
                {
                    if (!string.IsNullOrEmpty(host))
                        node.Host = host;

                    if (port > 0)
                        node.Port = port;

                    if (!string.IsNullOrEmpty(pluginName))
                        node.Plugin = pluginName;

                    if (!string.IsNullOrEmpty(pluginVersion))
                        node.PluginVersion = pluginVersion;

                    if (!string.IsNullOrEmpty(pluginOptions))
                        node.PluginOpts = pluginOptions;

                    if (!string.IsNullOrEmpty(pluginArguments))
                        node.PluginArguments = pluginArguments;

                    if (unsetPlugin)
                    {
                        node.Plugin = null;
                        node.PluginVersion = null;
                        node.PluginOpts = null;
                        node.PluginArguments = null;
                    }

                    if (!string.IsNullOrEmpty(owner))
                    {
                        if (users is not null && users.UserDict.TryGetValue(owner, out var targetUser))
                        {
                            node.OwnerId = targetUser.Id;
                            node.OwnerUuid = null;
                        }
                        else
                        {
                            Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
                        }
                    }

                    if (unsetOwner)
                    {
                        node.OwnerId = null;
                        node.OwnerUuid = null;
                    }

                    if (clearTags)
                    {
                        node.Tags.Clear();
                    }

                    if (addTags.Length > 0)
                    {
                        foreach (var tag in addTags)
                        {
                            if (node.Tags.Exists(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)))
                            {
                                Console.WriteLine($"Warning: Tag {tag} already exists. Skipping.");
                            }
                            else
                            {
                                node.Tags.Add(tag);
                            }
                        }
                    }

                    if (removeTags.Length > 0)
                    {
                        foreach (var tag in removeTags)
                        {
                            if (node.Tags.RemoveAll(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)) == 0)
                            {
                                Console.WriteLine($"Warning: Tag {tag} doesn't exist.");
                            }
                        }
                    }

                    if (identityPSKs.Length > 0)
                    {
                        node.IdentityPSKs = [.. identityPSKs];
                    }

                    if (clearIPSKs)
                    {
                        node.IdentityPSKs.Clear();
                    }

                    return 0;
                }
                else
                {
                    Console.WriteLine($"Error: Node {nodename} doesn't exist.");
                    return -1;
                }
            }
            else
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return -2;
            }
        }

        public static async Task<int> Rename(string group, string oldName, string newName, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RenameNode(snapshot.Nodes, group, oldName, newName)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var result = RenameNode(nodes, group, oldName, newName);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return result;
        }

        private static int RenameNode(Nodes nodes, string group, string oldName, string newName)
        {
            var result = nodes.RenameNodeInGroup(group, oldName, newName);
            switch (result)
            {
                case 0:
                    Console.WriteLine($"Renamed {oldName} to {newName}.");
                    break;
                case -1:
                    Console.WriteLine($"Error: Node {oldName} doesn't exist.");
                    break;
                case -2:
                    Console.WriteLine($"Error: A node with the same name already exists: {newName}");
                    break;
                case -3:
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    break;
                default:
                    Console.WriteLine($"Unknown error.");
                    break;
            }

            return result;
        }

        public static async Task<int> Remove(string group, string[] nodenames, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(RemoveNodes(snapshot.Nodes, group, nodenames)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = RemoveNodes(nodes, group, nodenames);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int RemoveNodes(Nodes nodes, string group, string[] nodenames)
        {
            var commandResult = 0;
            foreach (var nodename in nodenames)
            {
                var result = nodes.RemoveNodeFromGroup(group, nodename);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Removed {nodename} from {group}.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: node {nodename} doesn't exist.");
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

            return commandResult;
        }

        public static async Task<int> List(string[] groups, bool namesOnly, bool onePerLine, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintNodes(snapshot.Nodes, groups, namesOnly, onePerLine);
            }
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            return PrintNodes(nodes, groups, namesOnly, onePerLine);
        }

        private static int PrintNodes(Nodes nodes, string[] groups, bool namesOnly, bool onePerLine)
        {
            if (namesOnly)
            {
                foreach (var groupEntry in nodes.Groups)
                {
                    if (groups.Length > 0 && !groups.Contains(groupEntry.Key))
                        continue;

                    var keys = groupEntry.Value.NodeDict.Keys;

                    Console.WriteLine($"Group: {groupEntry.Key}");
                    Console.WriteLine($"Nodes: {keys.Count}");
                    ConsoleHelper.PrintNameList(keys, onePerLine);
                    Console.WriteLine();
                }

                return 0;
            }

            List<(string group, string nodeName, Node node)> filteredNodes = [];

            foreach (var groupEntry in nodes.Groups)
            {
                if (groups.Length > 0 && !groups.Contains(groupEntry.Key))
                    continue;

                foreach (var node in groupEntry.Value.NodeDict)
                    filteredNodes.Add((groupEntry.Key, node.Key, node.Value));
            }

            Console.WriteLine($"Nodes: {filteredNodes.Count}");

            if (filteredNodes.Count == 0)
            {
                return 0;
            }

            var maxNodeNameLength = filteredNodes.Max(x => x.nodeName.Length);
            var maxGroupNameLength = filteredNodes.Max(x => x.group.Length);
            var maxHostnameLength = filteredNodes.Max(x => x.node.Host.Length);
            var maxPluginLength = filteredNodes.Max(x => x.node.Plugin?.Length);
            var maxPluginVersionLength = filteredNodes.Max(x => x.node.PluginVersion?.Length);
            var maxPluginOptsLength = filteredNodes.Max(x => x.node.PluginOpts?.Length);
            var maxPluginArgumentsLength = filteredNodes.Max(x => x.node.PluginArguments?.Length);

            var nodeNameFieldWidth = maxNodeNameLength > 4 ? maxNodeNameLength + 2 : 6;
            var groupNameFieldWidth = maxGroupNameLength > 5 ? maxGroupNameLength + 2 : 7;
            var hostnameFieldWidth = maxHostnameLength > 4 ? maxHostnameLength + 2 : 6;

            // Nodes have no plugins. Do not display plugin and plugin options columns.
            if (maxPluginLength is null && maxPluginVersionLength is null && maxPluginOptsLength is null && maxPluginArgumentsLength is null)
            {
                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5);
                Console.WriteLine($"|Status|{"Node".PadRight(nodeNameFieldWidth)}|{"Group".PadRight(groupNameFieldWidth)}|{"UUID",36}|{"Host".PadLeft(hostnameFieldWidth)}|{"Port",5}|");
                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5);

                foreach (var (group, nodeName, node) in filteredNodes)
                {
                    Console.WriteLine($"|{(node.Deactivated ? "    🛑" : "    ✅")}|{nodeName.PadRight(nodeNameFieldWidth)}|{group.PadRight(groupNameFieldWidth)}|{node.Uuid,36}|{node.Host.PadLeft(hostnameFieldWidth)}|{node.Port,5}|");
                }

                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5);
            }
            else // Nodes have plugins.
            {
                var pluginInfoLengths = new int?[] { maxPluginLength, maxPluginVersionLength, maxPluginArgumentsLength, };
                var pluginInfoLength = pluginInfoLengths.Sum();
                var pluginFieldWidth = pluginInfoLength > 6 ? pluginInfoLength.Value + 2 : 8;
                var pluginOptsFieldWidth = maxPluginOptsLength > 14 ? maxPluginOptsLength.Value + 2 : 16;

                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5, pluginFieldWidth, pluginOptsFieldWidth);
                Console.WriteLine($"|Status|{"Node".PadRight(nodeNameFieldWidth)}|{"Group".PadRight(groupNameFieldWidth)}|{"UUID",36}|{"Host".PadLeft(hostnameFieldWidth)}|{"Port",5}|{"Plugin".PadLeft(pluginFieldWidth)}|{"Plugin Options".PadLeft(pluginOptsFieldWidth)}|");
                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5, pluginFieldWidth, pluginOptsFieldWidth);

                foreach (var (group, nodeName, node) in filteredNodes)
                {
                    Console.WriteLine($"|{(node.Deactivated ? "    🛑" : "    ✅")}|{nodeName.PadRight(nodeNameFieldWidth)}|{group.PadRight(groupNameFieldWidth)}|{node.Uuid,36}|{node.Host.PadLeft(hostnameFieldWidth)}|{node.Port,5}|{($"{node.Plugin}{(node.PluginVersion is null ? "" : $"@{node.PluginVersion}")}{(node.PluginArguments is null ? "" : $" {node.PluginArguments}")}").PadLeft(pluginFieldWidth)}|{(node.PluginOpts ?? string.Empty).PadLeft(pluginOptsFieldWidth)}|");
                }

                ConsoleHelper.PrintTableBorder(6, nodeNameFieldWidth, groupNameFieldWidth, 36, hostnameFieldWidth, 5, pluginFieldWidth, pluginOptsFieldWidth);
            }

            return 0;
        }

        public static async Task<int> ListAnnotations(string[] groups, bool onePerLine, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintAnnotations(snapshot.Users, snapshot.Nodes, groups, onePerLine);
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
            return PrintAnnotations(users, nodes, groups, onePerLine);
        }

        private static int PrintAnnotations(Users users, Nodes nodes, string[] groups, bool onePerLine)
        {
            users.MigrateLegacyOwnerReferences(nodes);
            foreach (var groupEntry in nodes.Groups)
            {
                if (groups.Length > 0 && !groups.Contains(groupEntry.Key))
                    continue;

                foreach (var nodeEntry in groupEntry.Value.NodeDict)
                {
                    var ownerId = nodeEntry.Value.OwnerId;
                    var owner = ownerId is null
                        ? "N/A"
                        : users.TryGetUserById(ownerId.Value, out var userEntry)
                        ? userEntry.Key
                        : "N/A";
                    var tags = nodeEntry.Value.Tags;
                    var iPSKs = nodeEntry.Value.IdentityPSKs;

                    if (!onePerLine) // Full format
                    {
                        Console.WriteLine($"Group: {groupEntry.Key}");
                        Console.WriteLine($"Node:  {nodeEntry.Key}");

                        if (ownerId is not null)
                        {
                            Console.WriteLine($"Owner: {owner} (user ID {ownerId.Value})");
                        }
                        else
                        {
                            Console.WriteLine("Owner: N/A");
                        }

                        Console.WriteLine($"Tags:  {tags.Count}");

                        foreach (var tag in tags)
                        {
                            Console.WriteLine($"- {tag}");
                        }

                        Console.WriteLine($"iPSKs: {iPSKs.Count}");

                        foreach (var iPSK in iPSKs)
                        {
                            Console.WriteLine($"- {iPSK}");
                        }

                        Console.WriteLine();
                    }
                    else // One node per line
                    {
                        Console.Write($"Group {groupEntry.Key} Node {nodeEntry.Key} Owner {owner} Tags {tags.Count}");

                        foreach (var tag in tags)
                        {
                            Console.Write($" {tag}");
                        }

                        Console.Write($" iPSKs {iPSKs.Count}");

                        foreach (var iPSK in iPSKs)
                        {
                            Console.Write($" {iPSK}");
                        }

                        Console.WriteLine();
                    }
                }
            }

            return 0;
        }

        public static async Task<int> Activate(string group, string[] nodenames, bool allNodes, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(ActivateNodes(snapshot.Nodes, group, nodenames, allNodes)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = ActivateNodes(nodes, group, nodenames, allNodes);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int ActivateNodes(Nodes nodes, string group, string[] nodenames, bool allNodes)
        {
            var commandResult = 0;
            if (allNodes)
            {
                var result = nodes.ActivateAllNodesInGroup(group);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully activated all nodes in {group}");
                        break;
                    case -2:
                        Console.WriteLine($"Error: {group} is not found.");
                        break;
                }
                commandResult += result;
            }

            foreach (var nodename in nodenames)
            {
                var result = nodes.ActivateNodeInGroup(group, nodename);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully activated {nodename} in {group}.");
                        break;
                    case 1:
                        Console.WriteLine($"{nodename} in {group} is already activated.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: {nodename} is not found in {group}.");
                        commandResult += result;
                        break;
                    case -2:
                        Console.WriteLine($"Error: {group} is not found.");
                        commandResult += result;
                        break;
                }
            }

            return commandResult;
        }

        public static async Task<int> Deactivate(string group, string[] nodenames, bool allNodes, CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(DeactivateNodes(snapshot.Nodes, group, nodenames, allNodes)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var commandResult = DeactivateNodes(nodes, group, nodenames, allNodes);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return commandResult;
        }

        private static int DeactivateNodes(Nodes nodes, string group, string[] nodenames, bool allNodes)
        {
            var commandResult = 0;
            if (allNodes)
            {
                var result = nodes.DeactivateAllNodesInGroup(group);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully deactivated all nodes in {group}");
                        break;
                    case -2:
                        Console.WriteLine($"Error: {group} is not found.");
                        break;
                }
                commandResult += result;
            }

            foreach (var nodename in nodenames)
            {
                var result = nodes.DeactivateNodeInGroup(group, nodename);
                switch (result)
                {
                    case 0:
                        Console.WriteLine($"Successfully deactivated {nodename} in {group}.");
                        break;
                    case 1:
                        Console.WriteLine($"{nodename} in {group} is already deactivated.");
                        break;
                    case -1:
                        Console.WriteLine($"Error: {nodename} is not found in {group}.");
                        commandResult += result;
                        break;
                    case -2:
                        Console.WriteLine($"Error: {group} is not found.");
                        commandResult += result;
                        break;
                }
            }

            return commandResult;
        }

        public static Task<int> AddTags(
            string[] tags,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
            => EditTags(groups, allGroups, nodenames, allNodes, false, tags, [], cancellationToken, store);

        public static async Task<int> EditTags(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            bool clearTags,
            string[] addTags,
            string[] removeTags,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(EditNodeTags(snapshot.Nodes, groups, allGroups, nodenames, allNodes, clearTags, addTags, removeTags)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            var result = EditNodeTags(nodes, groups, allGroups, nodenames, allNodes, clearTags, addTags, removeTags);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return result;
        }

        private static int EditNodeTags(Nodes nodes, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool clearTags, string[] addTags, string[] removeTags)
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

                    if (clearTags)
                    {
                        node.Tags.Clear();
                        Console.WriteLine($"Cleared all tags on node {nodename}.");
                    }

                    if (addTags.Length > 0)
                    {
                        foreach (var tag in addTags)
                        {
                            if (node.Tags.Exists(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)))
                            {
                                Console.WriteLine($"Warning: Tag {tag} already exists on node {nodename} in group {groupEntry.Key}. Skipping.");
                            }
                            else
                            {
                                node.Tags.Add(tag);
                                Console.WriteLine($"Added tag {tag} to node {nodename} in group {groupEntry.Key}.");
                            }
                        }
                    }

                    if (removeTags.Length > 0)
                    {
                        foreach (var tag in removeTags)
                        {
                            if (node.Tags.RemoveAll(x => string.Equals(x, tag, StringComparison.OrdinalIgnoreCase)) == 0)
                            {
                                Console.WriteLine($"Warning: Tag {tag} doesn't exist on node {nodename} in group {groupEntry.Key}.");
                            }
                            else
                            {
                                Console.WriteLine($"Removed tag {tag} from node {nodename} in group {groupEntry.Key}.");
                            }
                        }
                    }
                }
            }

            return 0;
        }

        public static Task<int> RemoveTags(
            string[] tags,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
            => EditTags(groups, allGroups, nodenames, allNodes, false, [], tags, cancellationToken, store);

        public static Task<int> ClearTags(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
            => EditTags(groups, allGroups, nodenames, allNodes, true, [], [], cancellationToken, store);

        public static Task<int> SetOwner(
            string owner,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
            => EditOwner(groups, allGroups, nodenames, allNodes, owner, false, cancellationToken, store);

        public static async Task<int> EditOwner(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            string owner,
            bool unsetOwner,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
        {
            if (store is not null)
                return await store.ExecuteWriteAsync((snapshot, _) => Task.FromResult(EditNodeOwner(snapshot.Nodes, snapshot.Users, groups, allGroups, nodenames, allNodes, owner, unsetOwner)), cancellationToken);
            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;
            Users? users = null;
            if (!string.IsNullOrEmpty(owner) && nodes.Groups.Any(groupEntry =>
                (allGroups || groups.Contains(groupEntry.Key)) &&
                groupEntry.Value.NodeDict.Keys.Any(nodename => allNodes || nodenames.Contains(nodename))))
            {
                var (loadedUsers, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
                if (loadUsersErrMsg is not null)
                {
                    Console.WriteLine(loadUsersErrMsg);
                    return 1;
                }
                users = loadedUsers;
            }
            var result = EditNodeOwner(nodes, users, groups, allGroups, nodenames, allNodes, owner, unsetOwner);
            var saveNodesErrMsg = await Nodes.SaveNodesAsync(nodes, cancellationToken);
            if (saveNodesErrMsg is not null)
            {
                Console.WriteLine(saveNodesErrMsg);
                return 1;
            }
            return result;
        }

        private static int EditNodeOwner(Nodes nodes, Users? users, string[] groups, bool allGroups, string[] nodenames, bool allNodes, string owner, bool unsetOwner)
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

                    if (!string.IsNullOrEmpty(owner))
                    {
                        if (users is not null && users.UserDict.TryGetValue(owner, out var targetUser))
                        {
                            node.OwnerId = targetUser.Id;
                            node.OwnerUuid = null;
                            Console.WriteLine($"Set user {owner} as owner of node {nodename} in group {groupEntry.Key}.");
                        }
                        else
                        {
                            Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
                        }
                    }

                    if (unsetOwner)
                    {
                        node.OwnerId = null;
                        node.OwnerUuid = null;
                        Console.WriteLine($"Cleared ownership of node {nodename} in group {groupEntry.Key}.");
                    }
                }
            }

            return 0;
        }

        public static Task<int> UnsetOwner(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            CancellationToken cancellationToken = default, SnapshotStore? store = null)
            => EditOwner(groups, allGroups, nodenames, allNodes, string.Empty, true, cancellationToken, store);
    }
}
