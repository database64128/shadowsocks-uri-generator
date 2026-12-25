using ShadowsocksUriGenerator.Storage;
using ShadowsocksUriGenerator.Utils;
using System.CommandLine;
using System.CommandLine.Parsing;

namespace ShadowsocksUriGenerator.CLI
{
    public static class UserCommand
    {
        public static async Task<int> Add(string[] usernames, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var results = await new AdminDatabase(store.Options).AddUsersAsync(usernames, cancellationToken);
            bool hasError = false;
            foreach (var result in results)
            {
                if (result.Changed)
                    Console.WriteLine($"Added {result.Name}.");
                else
                {
                    Console.Error.WriteLine(result.Error == "already exists" ? $"Error: {result.Name} already exists." : $"Error: invalid username {result.Name}.");
                    hasError = true;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> Rename(string oldName, string newName, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var result = await new AdminDatabase(store.Options).RenameUserAsync(oldName, newName, cancellationToken);
            if (!result.Changed)
            {
                Console.Error.WriteLine($"Error: {result.Error}.");
                return 1;
            }
            Console.WriteLine($"Successfully renamed {oldName} to {newName}.");
            return 0;
        }

        public static async Task<int> Remove(string[] usernames, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var results = await new AdminDatabase(store.Options).RemoveUsersAsync(usernames, cancellationToken);
            bool hasError = false;
            foreach (var result in results)
            {
                if (!result.Changed)
                {
                    Console.Error.WriteLine($"Error: User {result.Name} doesn't exist.");
                    hasError = true;
                    continue;
                }
                if (result.Error is not null)
                    Console.WriteLine($"{result.Name}: {result.Error}.");
                Console.WriteLine($"Removed user {result.Name}.");
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> List(bool namesOnly, bool onePerLine, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var users = await new AdminDatabase(store.Options).ListUsersAsync(cancellationToken);
            Console.WriteLine($"Users: {users.Count}");
            if (users.Count == 0)
                return 0;
            if (namesOnly)
            {
                Console.Out.WriteNameList(users.Select(x => x.Name), onePerLine);
                return 0;
            }

            var rows = users.Select(user => (
                Id: user.Id.ToString(),
                user.Name,
                user.DeliverySecret,
                Memberships: user.MembershipCount.ToString())).ToArray();
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("ID", rows.Select(x => x.Id)),
                ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Delivery Secret", rows.Select(x => x.DeliverySecret)),
                ConsoleHelper.MeasureTableColumn("Associated Groups", rows.Select(x => x.Memberships)),
            ];
            ReadOnlySpan<TableColumnAlignment> alignments = [
                TableColumnAlignment.Right,
                TableColumnAlignment.Left,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["ID", "User", "Delivery Secret", "Associated Groups"], alignments);
            Console.Out.WriteTableBorder(widths);
            foreach (var row in rows)
                Console.Out.WriteTableRow(widths, [row.Id, row.Name, row.DeliverySecret, row.Memberships], alignments);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> JoinGroups(string username, string[] groups, bool allGroups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            if (await admin.GetUserAsync(username, cancellationToken) is null)
            {
                Console.Error.WriteLine($"Error: User not found: {username}");
                return 1;
            }
            if (allGroups)
                groups = [.. await admin.ListGroupNamesAsync(cancellationToken)];
            bool hasError = false;
            foreach (string group in groups)
            {
                var result = await admin.JoinGroupAsync(username, group, cancellationToken);
                switch (result.Status)
                {
                    case AdminMutationStatus.Success:
                        Console.WriteLine($"Successfully added {username} to {group}.");
                        break;
                    case AdminMutationStatus.Conflict:
                        Console.WriteLine($"The user is already in group {group}.");
                        break;
                    case AdminMutationStatus.UserNotFound:
                        Console.Error.WriteLine($"Error: User not found: {username}");
                        return 1;
                    case AdminMutationStatus.GroupNotFound:
                    case AdminMutationStatus.NotFound:
                        Console.Error.WriteLine($"Error: Group not found: {group}");
                        hasError = true;
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> LeaveGroups(string username, string[] groups, bool allGroups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            var results = await admin.LeaveGroupsAsync(username, groups, allGroups, cancellationToken);
            bool hasError = false;
            foreach (var result in results)
            {
                switch (result.Status)
                {
                    case AdminMutationStatus.Success:
                        if (result.Changed)
                            Console.WriteLine($"Successfully removed {username} from {result.GroupName}.");
                        break;
                    case AdminMutationStatus.PublicGroup:
                        Console.Error.WriteLine($"Error: Group {result.GroupName} is public; users cannot leave it. Switch it to private first.");
                        hasError = true;
                        break;
                    case AdminMutationStatus.UserNotFound:
                    case AdminMutationStatus.NotFound:
                        Console.Error.WriteLine($"Error: User not found: {username}");
                        hasError = true;
                        break;
                    case AdminMutationStatus.GroupNotFound:
                        Console.Error.WriteLine($"Error: Group not found: {result.GroupName}");
                        hasError = true;
                        break;
                    case AdminMutationStatus.NotMember:
                        Console.Error.WriteLine($"Error: User {username} is not in group {result.GroupName}.");
                        hasError = true;
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> AddCredential(
            string username,
            string method,
            string password,
            string[] groups,
            bool allGroups,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            if (allGroups)
                groups = [.. await admin.ListGroupNamesAsync(cancellationToken)];
            var knownGroups = (await admin.ListGroupNamesAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            string? missingGroup = groups.FirstOrDefault(x => !knownGroups.Contains(x));
            if (missingGroup is not null)
            {
                Console.Error.WriteLine($"Error: Group {missingGroup} doesn't exist.");
                return 1;
            }
            if (await admin.GetUserAsync(username, cancellationToken) is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            bool hasError = false;
            foreach (string group in groups)
            {
                var result = await admin.SetCredentialAsync(username, group, method, password, cancellationToken);
                switch (result.Status)
                {
                    case AdminMutationStatus.Success:
                        Console.WriteLine($"Added {username} => {group}");
                        break;
                    case AdminMutationStatus.Conflict:
                        Console.WriteLine("The user already has a credential for the group.");
                        break;
                    case AdminMutationStatus.UserNotFound:
                        Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                        return 1;
                    case AdminMutationStatus.NotMember:
                        Console.Error.WriteLine($"Error: user {username} doesn't exist or is not in group {group}.");
                        hasError = true;
                        break;
                    case AdminMutationStatus.GroupNotFound:
                    case AdminMutationStatus.NotFound:
                        Console.Error.WriteLine($"Error: Group {group} doesn't exist.");
                        hasError = true;
                        break;
                    case AdminMutationStatus.InvalidInput:
                        Console.Error.WriteLine("Error: The provided credential is invalid.");
                        hasError = true;
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> RemoveCredentials(string username, string[] groups, bool allGroups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var results = await new AdminDatabase(store.Options).RemoveCredentialsAsync(username, groups, allGroups, cancellationToken);
            bool hasError = false;
            foreach (var result in results)
            {
                switch (result.Status)
                {
                    case AdminMutationStatus.Success when result.Changed:
                        Console.WriteLine($"Removed credential of {result.GroupName} from {username}.");
                        break;
                    case AdminMutationStatus.NoCredential:
                        Console.WriteLine($"Warning: user {username} is in group {result.GroupName} but has no associated credential.");
                        break;
                    case AdminMutationStatus.UserNotFound:
                    case AdminMutationStatus.NotFound:
                        Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                        hasError = true;
                        break;
                    case AdminMutationStatus.GroupNotFound:
                        Console.Error.WriteLine($"Error: group {result.GroupName} doesn't exist.");
                        hasError = true;
                        break;
                    case AdminMutationStatus.NotMember:
                        Console.Error.WriteLine($"Error: user {username} is not in group {result.GroupName}.");
                        hasError = true;
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> ListCredentials(string[] usernames, string[] groups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var credentials = await new AdminDatabase(store.Options).ListCredentialsAsync(usernames, groups, cancellationToken);
            Console.WriteLine($"Credentials: {credentials.Count}");
            if (credentials.Count == 0)
                return 0;
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("User", credentials.Select(x => x.UserName)),
                ConsoleHelper.MeasureTableColumn("Group", credentials.Select(x => x.GroupName)),
                ConsoleHelper.MeasureTableColumn("Method", credentials.Select(x => x.Method)),
                ConsoleHelper.MeasureTableColumn("Password", credentials.Select(x => x.Password)),
            ];
            ReadOnlySpan<TableColumnAlignment> alignments = [
                TableColumnAlignment.Left,
                TableColumnAlignment.Left,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["User", "Group", "Method", "Password"], alignments);
            Console.Out.WriteTableBorder(widths);
            foreach (var credential in credentials)
                Console.Out.WriteTableRow(widths, [credential.UserName, credential.GroupName, credential.Method, credential.Password], alignments);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> GetSSLinks(string username, string[] groups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            var user = await admin.GetUserAsync(username, cancellationToken);
            if (user is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            if (groups.Length > 0)
            {
                var groupDb = new GroupDatabase(store.Options);
                bool missingGroup = false;
                foreach (string group in groups.Distinct(StringComparer.Ordinal))
                {
                    if (await groupDb.GetAsync(group, cancellationToken) is null)
                    {
                        Console.Error.WriteLine($"Error: Group {group} doesn't exist.");
                        missingGroup = true;
                    }
                }
                if (missingGroup)
                    return 1;
            }
            var servers = await admin.GetUserServersAsync(username, groups, cancellationToken);
            foreach (var server in servers)
                Console.WriteLine(server.ToUri().AbsoluteUri);
            return 0;
        }

        public static async Task<int> GetDataUsage(string username, SortBy? sortBy, string? from, string? to, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            if (!TrafficRange.TryParseRange(from, to, out var range))
            {
                Console.Error.WriteLine("Error: invalid time range. Use --from yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant --to is exclusive.");
                return 1;
            }
            var admin = new AdminDatabase(store.Options);
            var user = await admin.GetUserAsync(username, cancellationToken);
            if (user is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            var records = (await new TrafficDatabase(store.Options).GetUserUsageAsync(user.Id, user.Name, range, cancellationToken)).ToList();
            var settings = await admin.GetSettingsAsync(cancellationToken);
            SortBy sortByInEffect = sortBy ?? settings.UserDataUsageDefaultSortBy;
            records = sortByInEffect switch
            {
                SortBy.DefaultDescending => [.. records.AsEnumerable().Reverse()],
                SortBy.NameAscending => [.. records.OrderBy(x => x.Group)],
                SortBy.NameDescending => [.. records.OrderByDescending(x => x.Group)],
                SortBy.DataUsedAscending => [.. records.OrderBy(x => x.CombinedBytes)],
                SortBy.DataUsedDescending => [.. records.OrderByDescending(x => x.CombinedBytes)],
                SortBy.DataRemainingAscending => [.. records.OrderBy(x => x.BytesRemaining)],
                SortBy.DataRemainingDescending => [.. records.OrderByDescending(x => x.BytesRemaining)],
                _ => records,
            };

            long rangeTotal = records.Aggregate(0L, (total, record) => total + record.CombinedBytes);
            long rangeDownload = records.Aggregate(0L, (total, record) => total + record.Traffic.DownlinkBytes);
            long rangeUpload = records.Aggregate(0L, (total, record) => total + record.Traffic.UplinkBytes);
            long outlineBytes = records.Aggregate(0L, (total, record) => total + record.OutlineBytes);
            Console.WriteLine($"{"User",-18}{username}");
            Console.WriteLine($"{"Range",-18}{range.Describe()}");
            Console.WriteLine($"{"Total",-18}{InteractionHelper.HumanReadableDataString1024(rangeTotal)}");
            Console.WriteLine($"{"Download",-18}{InteractionHelper.HumanReadableDataString1024(rangeDownload)}");
            Console.WriteLine($"{"Upload",-18}{InteractionHelper.HumanReadableDataString1024(rangeUpload)}");
            if (outlineBytes != 0L)
                Console.WriteLine($"{"Outline current",-18}{InteractionHelper.HumanReadableDataString1024(outlineBytes)}");
            Console.WriteLine($"{"Lifetime used",-18}{InteractionHelper.HumanReadableDataString1024(user.BytesUsed)}");
            if (user.DataLimitInBytes > user.BytesUsed)
                Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes - user.BytesUsed)}");
            if (user.DataLimitInBytes != 0L)
                Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes)}");

            if (records.Count == 0)
                return 0;
            var rows = records.Select(record => (
                record.Group,
                Total: InteractionHelper.HumanReadableDataString1024(record.CombinedBytes),
                Download: InteractionHelper.HumanReadableDataString1024(record.Traffic.DownlinkBytes),
                Upload: InteractionHelper.HumanReadableDataString1024(record.Traffic.UplinkBytes),
                Remaining: record.BytesRemaining != 0L ? InteractionHelper.HumanReadableDataString1024(record.BytesRemaining) : string.Empty)).ToArray();
            bool showRemaining = rows.Any(x => x.Remaining.Length != 0);
            int[] widths = showRemaining
                ? [
                    ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Group)),
                    ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                    ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
                    ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
                    ConsoleHelper.MeasureTableColumn("Data Remaining", rows.Select(x => x.Remaining)),
                ]
                : [
                    ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Group)),
                    ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                    ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
                    ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
                ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(
                widths,
                showRemaining ? ["Group", "Total", "Download", "Upload", "Data Remaining"] : ["Group", "Total", "Download", "Upload"]);
            Console.Out.WriteTableBorder(widths);
            foreach (var (Group, Total, Download, Upload, Remaining) in rows)
            {
                Console.Out.WriteTableRow(
                    widths,
                    showRemaining
                        ? [Group, Total, Download, Upload, Remaining]
                        : [Group, Total, Download, Upload]);
            }
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> GetDataLimit(string username, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            var user = await admin.GetUserAsync(username, cancellationToken);
            if (user is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            Console.WriteLine($"{"User",-24}{username}");
            if (user.DataLimitInBytes != 0L)
                Console.WriteLine($"{"Global data limit",-24}{InteractionHelper.HumanReadableDataString1024(user.DataLimitInBytes)}");
            if (user.PerGroupDataLimitInBytes != 0L)
                Console.WriteLine($"{"Per-group data limit",-24}{InteractionHelper.HumanReadableDataString1024(user.PerGroupDataLimitInBytes)}");
            var customLimits = (await admin.ListMembershipsAsync(username, null, cancellationToken)).Where(x => x.DataLimitInBytes > 0L).ToArray();
            if (customLimits.Length == 0)
                return 0;
            var rows = customLimits.Select(membership => (
                membership.GroupName,
                Limit: InteractionHelper.HumanReadableDataString1024(membership.DataLimitInBytes))).ToArray();
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.GroupName)),
                ConsoleHelper.MeasureTableColumn("Custom Data Limit", rows.Select(x => x.Limit)),
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["Group", "Custom Data Limit"]);
            Console.Out.WriteTableBorder(widths);
            foreach (var (GroupName, Limit) in rows)
                Console.Out.WriteTableRow(widths, [GroupName, Limit]);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static Action<CommandResult> ValidateSetDataLimit(
            Option<long?> globalDataLimitOption,
            Option<long?> perGroupDataLimitOption,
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

        public static async Task<int> SetDataLimit(string[] usernames, long? global, long? perGroup, string[] groups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            bool hasError = false;
            foreach (string username in usernames)
            {
                var result = await admin.SetUserDataLimitAsync(username, global, perGroup, groups, cancellationToken);
                if (result.User is null)
                {
                    Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                    hasError = true;
                    continue;
                }
                if (global is not null)
                    Console.WriteLine($"Global data limit set on {username}.");
                if (perGroup is not null)
                {
                    if (groups.Length == 0)
                        Console.WriteLine($"Per-group data limit set on {username}.");
                    else
                    {
                        var missingSet = result.MissingGroups.ToHashSet(StringComparer.Ordinal);
                        var notMemberSet = result.NotMemberGroups.ToHashSet(StringComparer.Ordinal);
                        foreach (string group in groups.Distinct(StringComparer.Ordinal))
                        {
                            if (missingSet.Contains(group))
                            {
                                Console.Error.WriteLine($"Error: group {group} doesn't exist.");
                                hasError = true;
                            }
                            else if (notMemberSet.Contains(group))
                            {
                                Console.Error.WriteLine($"Error: user {username} is not in group {group}.");
                                hasError = true;
                            }
                            else
                            {
                                Console.WriteLine($"Custom data limit set on {username} in {group}.");
                            }
                        }
                    }
                }
            }
            return hasError ? 1 : 0;
        }

        public static Task<int> OwnGroups(string username, string[] groups, bool allGroups, bool force, StorageDatabase store, CancellationToken cancellationToken = default) =>
            ManageGroupOwnership(username, own: true, groups, allGroups, force, store, cancellationToken);

        public static Task<int> DisownGroups(string username, string[] groups, bool allGroups, StorageDatabase store, CancellationToken cancellationToken = default) =>
            ManageGroupOwnership(username, own: false, groups, allGroups, force: false, store, cancellationToken);

        public static async Task<int> ManageGroupOwnership(string username, bool own, string[] groups, bool allGroups, bool force, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var result = await new AdminDatabase(store.Options).SetGroupOwnershipAsync(username, own, groups, allGroups, force, cancellationToken);
            if (!result.UserExists)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            bool hasError = false;
            foreach (var item in result.Items)
            {
                switch (item.Status)
                {
                    case OwnershipMutationStatus.Success:
                        Console.WriteLine(own ? $"Owned group {item.GroupName}." : $"Disowned group {item.GroupName}.");
                        break;
                    case OwnershipMutationStatus.GroupNotFound:
                        Console.Error.WriteLine($"Error: group {item.GroupName} doesn't exist.");
                        hasError = true;
                        break;
                    case OwnershipMutationStatus.AlreadyOwned:
                        Console.Error.WriteLine($"Error: group {item.GroupName} already has an owner. Use --force to transfer ownership.");
                        hasError = true;
                        break;
                    case OwnershipMutationStatus.NotOwnedByUser:
                        Console.WriteLine($"Warning: group {item.GroupName} is not owned by user {username}. Skipping.");
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static Task<int> OwnNodes(string username, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool force, StorageDatabase store, CancellationToken cancellationToken = default) =>
            ManageNodeOwnership(username, own: true, groups, allGroups, nodenames, allNodes, force, store, cancellationToken);

        public static Task<int> DisownNodes(string username, string[] groups, bool allGroups, string[] nodenames, bool allNodes, StorageDatabase store, CancellationToken cancellationToken = default) =>
            ManageNodeOwnership(username, own: false, groups, allGroups, nodenames, allNodes, force: false, store, cancellationToken);

        public static async Task<int> ManageNodeOwnership(string username, bool own, string[] groups, bool allGroups, string[] nodenames, bool allNodes, bool force, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var result = await new AdminDatabase(store.Options).SetNodeOwnershipAsync(username, own, groups, allGroups, nodenames, allNodes, force, cancellationToken);
            if (!result.UserExists)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            bool hasError = false;
            foreach (string missingGroup in result.MissingGroups)
            {
                Console.Error.WriteLine($"Error: group {missingGroup} doesn't exist.");
                hasError = true;
            }
            foreach (var item in result.Items)
            {
                switch (item.Status)
                {
                    case OwnershipMutationStatus.Success:
                        Console.WriteLine(own ? $"Owned node {item.NodeName}." : $"Disowned node {item.NodeName}.");
                        break;
                    case OwnershipMutationStatus.AlreadyOwned:
                        Console.Error.WriteLine($"Error: node {item.NodeName} already has an owner. Use --force to transfer ownership.");
                        hasError = true;
                        break;
                    case OwnershipMutationStatus.NotOwnedByUser:
                        Console.WriteLine($"Warning: node {item.NodeName} is not owned by user {username}. Skipping.");
                        break;
                }
            }
            return hasError ? 1 : 0;
        }

        public static async Task<int> ListOwnedGroups(string username, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            var user = await admin.GetUserAsync(username, cancellationToken);
            if (user is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            var groups = await admin.GetOwnedGroupsAsync(username, cancellationToken);
            Console.WriteLine($"Owned groups: {groups.Count}");
            foreach (string group in groups)
                Console.WriteLine(group);
            return 0;
        }

        public static async Task<int> ListOwnedNodes(string username, string[] groups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var admin = new AdminDatabase(store.Options);
            var user = await admin.GetUserAsync(username, cancellationToken);
            if (user is null)
            {
                Console.Error.WriteLine($"Error: user {username} doesn't exist.");
                return 1;
            }
            var nodes = await admin.GetOwnedNodesAsync(username, groups, cancellationToken);
            Console.WriteLine($"Owned nodes: {nodes.Count}");
            foreach (var group in nodes.GroupBy(x => x.Group).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                Console.WriteLine($"Group: {group.Key}");
                foreach (var (_, node) in group.OrderBy(x => x.Node, StringComparer.Ordinal))
                    Console.WriteLine($"  {node}");
            }
            return 0;
        }
    }
}
