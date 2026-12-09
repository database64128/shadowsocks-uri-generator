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
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            var result = await new NodeDatabase(store.Options).AddAsync(group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, owner, tags, identityPSKs, cancellationToken);
            switch (result.Status)
            {
                case NodeMutationStatus.Success:
                    Console.WriteLine($"Added {nodename} to group {group}.");
                    return 0;
                case NodeMutationStatus.Conflict:
                    Console.WriteLine($"Error: A node with the name {nodename} already exists in group {group}.");
                    return -1;
                case NodeMutationStatus.GroupNotFound:
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    return -2;
                case NodeMutationStatus.InvalidInput:
                    Console.WriteLine($"Error: Invalid port number: {port}.");
                    return -3;
                case NodeMutationStatus.OwnerNotFound:
                    Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
                    return -4;
                default:
                    return -1;
            }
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
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            var result = await new NodeDatabase(store.Options).EditAsync(group, nodename, host, port, pluginName, pluginVersion, pluginOptions, pluginArguments, unsetPlugin, owner, unsetOwner, clearTags, addTags, removeTags, identityPSKs, clearIPSKs, cancellationToken);
            switch (result.Status)
            {
                case NodeMutationStatus.Success:
                    return 0;
                case NodeMutationStatus.NodeNotFound:
                    Console.WriteLine($"Error: Node {nodename} doesn't exist.");
                    return -1;
                case NodeMutationStatus.GroupNotFound:
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    return -2;
                case NodeMutationStatus.OwnerNotFound:
                    Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
                    return 0;
                default:
                    return -1;
            }
        }

        public static async Task<int> Rename(string group, string oldName, string newName, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var result = await new NodeDatabase(store.Options).RenameAsync(group, oldName, newName, cancellationToken);
            switch (result.Status)
            {
                case NodeMutationStatus.Success:
                    Console.WriteLine($"Renamed {oldName} to {newName}.");
                    return 0;
                case NodeMutationStatus.NodeNotFound:
                    Console.WriteLine($"Error: Node {oldName} doesn't exist.");
                    return -1;
                case NodeMutationStatus.Conflict:
                    Console.WriteLine($"Error: A node with the same name already exists: {newName}");
                    return -2;
                case NodeMutationStatus.GroupNotFound:
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    return -3;
                default:
                    return -1;
            }
        }

        public static async Task<int> Remove(string group, string[] nodenames, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var results = await new NodeDatabase(store.Options).RemoveAsync(group, nodenames, cancellationToken);
            int result = 0;
            foreach (var mutation in results)
            {
                switch (mutation.Status)
                {
                    case NodeMutationStatus.Success:
                        Console.WriteLine($"Removed {mutation.Name} from {group}.");
                        break;
                    case NodeMutationStatus.NodeNotFound:
                        Console.WriteLine($"Error: node {mutation.Name} doesn't exist.");
                        result--;
                        break;
                    case NodeMutationStatus.GroupNotFound:
                        Console.WriteLine($"Error: Group {group} doesn't exist.");
                        result -= 2;
                        break;
                }
            }
            return result;
        }

        public static async Task<int> List(string[] groups, bool namesOnly, bool onePerLine, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var nodes = await new NodeDatabase(store.Options).ListAsync(groups, cancellationToken);
            if (namesOnly)
            {
                foreach (var group in nodes.GroupBy(x => x.Group).OrderBy(x => x.Key, StringComparer.Ordinal))
                {
                    Console.WriteLine($"Group: {group.Key}");
                    Console.WriteLine($"Nodes: {group.Count()}");
                    ConsoleHelper.PrintNameList(group.Select(x => x.Name), onePerLine);
                    Console.WriteLine();
                }
                return 0;
            }
            Console.WriteLine($"Nodes: {nodes.Count}");
            if (nodes.Count == 0)
                return 0;
            int nameWidth = Math.Max(4, nodes.Max(x => x.Name.Length)) + 2;
            int groupWidth = Math.Max(5, nodes.Max(x => x.Group.Length)) + 2;
            int hostWidth = Math.Max(4, nodes.Max(x => x.Host.Length)) + 2;
            bool hasPlugin = nodes.Any(x => x.Plugin is not null || x.PluginVersion is not null || x.PluginArguments is not null || x.PluginOptions is not null);
            if (!hasPlugin)
            {
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5);
                Console.WriteLine($"|Status|{"Node".PadRight(nameWidth)}|{"Group".PadRight(groupWidth)}|{"UUID",36}|{"Host".PadLeft(hostWidth)}|{"Port",5}|");
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5);
                foreach (var node in nodes)
                    Console.WriteLine($"|{(node.Deactivated ? "    🛑" : "    ✅")}|{node.Name.PadRight(nameWidth)}|{node.Group.PadRight(groupWidth)}|{node.Uuid,36}|{node.Host.PadLeft(hostWidth)}|{node.Port,5}|");
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5);
            }
            else
            {
                int pluginInfoLength = nodes.Max(x => (x.Plugin?.Length ?? 0) + (x.PluginVersion?.Length ?? 0) + (x.PluginArguments?.Length ?? 0));
                int pluginWidth = pluginInfoLength > 6 ? pluginInfoLength + 2 : 8;
                int pluginOptionsWidth = nodes.Max(x => x.PluginOptions?.Length ?? 0) > 14 ? nodes.Max(x => x.PluginOptions?.Length ?? 0) + 2 : 16;
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5, pluginWidth, pluginOptionsWidth);
                Console.WriteLine($"|Status|{"Node".PadRight(nameWidth)}|{"Group".PadRight(groupWidth)}|{"UUID",36}|{"Host".PadLeft(hostWidth)}|{"Port",5}|{"Plugin".PadLeft(pluginWidth)}|{"Plugin Options".PadLeft(pluginOptionsWidth)}|");
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5, pluginWidth, pluginOptionsWidth);
                foreach (var node in nodes)
                {
                    string plugin = $"{node.Plugin}{(node.PluginVersion is null ? "" : $"@{node.PluginVersion}")}{(node.PluginArguments is null ? "" : $" {node.PluginArguments}")}";
                    Console.WriteLine($"|{(node.Deactivated ? "    🛑" : "    ✅")}|{node.Name.PadRight(nameWidth)}|{node.Group.PadRight(groupWidth)}|{node.Uuid,36}|{node.Host.PadLeft(hostWidth)}|{node.Port,5}|{plugin.PadLeft(pluginWidth)}|{(node.PluginOptions ?? "").PadLeft(pluginOptionsWidth)}|");
                }
                ConsoleHelper.PrintTableBorder(6, nameWidth, groupWidth, 36, hostWidth, 5, pluginWidth, pluginOptionsWidth);
            }
            return 0;
        }

        public static async Task<int> ListAnnotations(string[] groups, bool onePerLine, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var nodes = await new NodeDatabase(store.Options).ListAsync(groups, cancellationToken);
            foreach (var node in nodes)
            {
                if (!onePerLine)
                {
                    Console.WriteLine($"Group: {node.Group}");
                    Console.WriteLine($"Node:  {node.Name}");
                    Console.WriteLine(node.OwnerUserId is null ? "Owner: N/A" : $"Owner: {node.Owner} (user ID {node.OwnerUserId})");
                    Console.WriteLine($"Tags:  {node.Tags.Count}");
                    foreach (string tag in node.Tags)
                        Console.WriteLine($"- {tag}");
                    Console.WriteLine($"iPSKs: {node.IdentityPsks.Count}");
                    foreach (string psk in node.IdentityPsks)
                        Console.WriteLine($"- {psk}");
                    Console.WriteLine();
                }
                else
                {
                    Console.Write($"Group {node.Group} Node {node.Name} Owner {node.Owner} Tags {node.Tags.Count}");
                    foreach (string tag in node.Tags)
                        Console.Write($" {tag}");
                    Console.Write($" iPSKs {node.IdentityPsks.Count}");
                    foreach (string psk in node.IdentityPsks)
                        Console.Write($" {psk}");
                    Console.WriteLine();
                }
            }
            return 0;
        }

        public static async Task<int> Activate(string group, string[] nodenames, bool allNodes, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            int result = await new NodeDatabase(store.Options).SetActiveAsync(group, nodenames, allNodes, true, cancellationToken);
            if (result == -2)
                Console.WriteLine($"Error: {group} is not found.");
            else if (result == -1)
                Console.WriteLine($"Error: node is not found in {group}.");
            else
                Console.WriteLine(allNodes ? $"Successfully activated all nodes in {group}" : $"Successfully activated nodes in {group}.");
            return result;
        }

        public static async Task<int> Deactivate(string group, string[] nodenames, bool allNodes, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            int result = await new NodeDatabase(store.Options).SetActiveAsync(group, nodenames, allNodes, false, cancellationToken);
            if (result == -2)
                Console.WriteLine($"Error: {group} is not found.");
            else if (result == -1)
                Console.WriteLine($"Error: node is not found in {group}.");
            else
                Console.WriteLine(allNodes ? $"Successfully deactivated all nodes in {group}" : $"Successfully deactivated nodes in {group}.");
            return result;
        }

        public static Task<int> AddTags(
            string[] tags,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            EditTags(groups, allGroups, nodenames, allNodes, false, tags, [], store, cancellationToken);

        public static async Task<int> EditTags(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            bool clearTags,
            string[] addTags,
            string[] removeTags,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            await new NodeDatabase(store.Options).EditTagsAsync(groups, allGroups, nodenames, allNodes, clearTags, addTags, removeTags, cancellationToken);
            return 0;
        }

        public static Task<int> RemoveTags(
            string[] tags,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            EditTags(groups, allGroups, nodenames, allNodes, false, [], tags, store, cancellationToken);

        public static Task<int> ClearTags(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            EditTags(groups, allGroups, nodenames, allNodes, true, [], [], store, cancellationToken);

        public static Task<int> SetOwner(
            string owner,
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            EditOwner(groups, allGroups, nodenames, allNodes, owner, false, store, cancellationToken);

        public static async Task<int> EditOwner(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            string owner,
            bool unsetOwner,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            await new NodeDatabase(store.Options).SetOwnerAsync(groups, allGroups, nodenames, allNodes, owner, unsetOwner, cancellationToken);
            return 0;
        }

        public static Task<int> UnsetOwner(
            string[] groups,
            bool allGroups,
            string[] nodenames,
            bool allNodes,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            EditOwner(groups, allGroups, nodenames, allNodes, string.Empty, true, store, cancellationToken);
    }
}
