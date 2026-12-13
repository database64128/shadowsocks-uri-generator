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
            StorageDatabase store,
            CancellationToken cancellationToken = default)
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
            if (!string.IsNullOrEmpty(owner))
            {
                if (await new AdminDatabase(store.Options).GetUserAsync(owner, cancellationToken) is null)
                {
                    Console.WriteLine($"Warning: The specified owner {owner} is not a user. Skipping.");
                    owner = null;
                }
            }
            var results = await new GroupDatabase(store.Options).AddAsync(groups, owner, isPublic, ssmv1BaseUri, ssmv1ServerMethod, cancellationToken);
            int result = 0;
            foreach (var (name, code) in results)
            {
                if (code == 0)
                    Console.WriteLine($"Added {name}.");
                else
                    Console.WriteLine($"{name} already exists.");
                result += code;
            }
            return result;
        }

        public static async Task<int> Edit(
            string[] groups,
            string? owner,
            string? groupType,
            Uri? ssmv1BaseUri,
            string? ssmv1ServerMethod,
            bool unsetOwner,
            bool unsetSSMv1BaseUri,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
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
            var admin = new AdminDatabase(store.Options);
            if (!string.IsNullOrEmpty(owner) && await admin.GetUserAsync(owner, cancellationToken) is null)
            {
                Console.WriteLine($"Error: The specified owner {owner} is not a user.");
                return -1;
            }
            int result = await new GroupDatabase(store.Options).EditAsync(groups, owner, isPublic, ssmv1BaseUri, ssmv1ServerMethod, unsetOwner, unsetSSMv1BaseUri, cancellationToken);
            foreach (string group in groups)
            {
                if (result == -1)
                    break;
                if (result <= -2)
                {
                    Console.WriteLine($"Error: Group {group} doesn't exist.");
                    break;
                }
                if (!string.IsNullOrEmpty(owner))
                    Console.WriteLine($"Set user {owner} as owner of group {group}.");
                if (isPublic is bool value)
                    Console.WriteLine($"Set group {group} to {(value ? "public" : "private")}.");
                if (ssmv1BaseUri is not null)
                    Console.WriteLine($"Set SSMv1 base URI of group {group} to {ssmv1BaseUri.OriginalString}.");
                if (ssmv1ServerMethod is not null)
                    Console.WriteLine($"Set SSMv1 server method of group {group} to {ssmv1ServerMethod}.");
                if (unsetOwner)
                    Console.WriteLine($"Unset owner of group {group}.");
                if (unsetSSMv1BaseUri)
                    Console.WriteLine($"Unset SSMv1 base URI of group {group}.");
            }
            return result;
        }

        public static async Task<int> Rename(string oldName, string newName, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            int result = await new GroupDatabase(store.Options).RenameAsync(oldName, newName, cancellationToken);
            switch (result)
            {
                case 0:
                    Console.WriteLine($"Renamed {oldName} to {newName}.");
                    break;
                case -1:
                    Console.WriteLine($"Error: Group {oldName} doesn't exist.");
                    break;
                case -2:
                    Console.WriteLine($"A group with the new name already exists: {newName}");
                    break;
            }
            return result;
        }

        public static async Task<int> Remove(string[] groups, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var results = await new GroupDatabase(store.Options).RemoveAsync(groups, cancellationToken);
            int result = 0;
            foreach (var (name, changed) in results)
            {
                if (changed)
                    Console.WriteLine($"Removed {name}.");
                else
                {
                    Console.WriteLine($"Error: {name} doesn't exist.");
                    result--;
                }
            }
            return result;
        }

        public static async Task<int> List(bool namesOnly, bool onePerLine, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var groups = await new GroupDatabase(store.Options).ListAsync(null, cancellationToken);
            Console.WriteLine($"Groups: {groups.Count}");
            if (groups.Count == 0)
                return 0;
            if (namesOnly)
            {
                Console.Out.WriteNameList(groups.Select(x => x.Name), onePerLine);
                return 0;
            }
            var rows = groups.Select(g => (
                Id: g.Id.ToString(),
                g.Name,
                Members: g.MemberCount.ToString(),
                g.Owner,
                Type: g.IsPublic ? "public" : "private",
                Ssmv1: g.HasSsmv1 ? "Yes" : "No",
                Outline: g.HasOutline ? "Yes" : "No")).ToArray();
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("ID", rows.Select(x => x.Id)),
                ConsoleHelper.MeasureTableColumn("Group", rows.Select(x => x.Name)),
                ConsoleHelper.MeasureTableColumn("Members", rows.Select(x => x.Members)),
                ConsoleHelper.MeasureTableColumn("Owner", rows.Select(x => x.Owner)),
                ConsoleHelper.MeasureTableColumn("Type", rows.Select(x => x.Type)),
                ConsoleHelper.MeasureTableColumn("SSMv1", rows.Select(x => x.Ssmv1)),
                ConsoleHelper.MeasureTableColumn("Outline", rows.Select(x => x.Outline)),
            ];
            ReadOnlySpan<TableColumnAlignment> alignments = [
                TableColumnAlignment.Right,
                TableColumnAlignment.Left,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
                TableColumnAlignment.Right,
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["ID", "Group", "Members", "Owner", "Type", "SSMv1", "Outline"], alignments);
            Console.Out.WriteTableBorder(widths);
            foreach (var row in rows)
                Console.Out.WriteTableRow(widths, [
                    row.Id,
                    row.Name,
                    row.Members,
                    row.Owner,
                    row.Type,
                    row.Ssmv1,
                    row.Outline,
                ], alignments);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> Get(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var g = await new GroupDatabase(store.Options).GetAsync(group, cancellationToken);
            if (g is null)
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return -2;
            }
            Console.WriteLine($"ID:    {g.Id}");
            Console.WriteLine($"Group: {g.Name}");
            Console.WriteLine($"Owner: {g.Owner}");
            Console.WriteLine($"Type:  {(g.IsPublic ? "public" : "private")}");
            Console.WriteLine($"SSMv1: {(g.SsmBaseUri is null ? "N/A" : "Configured")}");
            if (g.SsmBaseUri is not null)
            {
                Console.WriteLine($"    * Base URI:      {g.SsmBaseUri}");
                Console.WriteLine($"    * Server method: {g.SsmServerMethod}");
                if (g.SsmServerName is not null)
                {
                    Console.WriteLine($"    * API server:    {g.SsmServerName}");
                    Console.WriteLine($"    * API version:   {g.SsmApiVersion}");
                }
            }
            return 0;
        }

        public static async Task<int> AddUsers(string group, string[] usernames, bool allUsers, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            int result = await new GroupDatabase(store.Options).AddMembersAsync(group, usernames, allUsers, cancellationToken);
            if (result == -2)
                Console.WriteLine($"Error: Group {group} doesn't exist.");
            return result;
        }

        public static async Task<int> RemoveUsers(string group, string[] usernames, bool allUsers, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            int result = await new GroupDatabase(store.Options).RemoveMembersAsync(group, usernames, allUsers, cancellationToken);
            if (result == -2)
                Console.WriteLine($"Error: Group {group} doesn't exist.");
            else if (result == -1)
                Console.WriteLine($"Error: Group {group} is public. Switch it to private before removing members.");
            return result;
        }

        public static async Task<int> ListUsers(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var members = await new GroupDatabase(store.Options).ListMembersAsync(group, cancellationToken);
            Console.WriteLine($"Group: {group}");
            Console.WriteLine($"Members: {members.Count}");
            if (members.Count == 0)
                return 0;
            int[] widths = [
                ConsoleHelper.MeasureTableColumn("User", members.Select(x => x.UserName)),
                ConsoleHelper.MeasureTableColumn("Method", members.Select(x => x.Method)),
                ConsoleHelper.MeasureTableColumn("Password", members.Select(x => x.Password)),
            ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(widths, ["User", "Method", "Password"]);
            Console.Out.WriteTableBorder(widths);
            foreach (var member in members)
                Console.Out.WriteTableRow(widths, [member.UserName, member.Method, member.Password]);
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> ListUserPSKs(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var members = await new GroupDatabase(store.Options).ListMembersAsync(group, cancellationToken);
            JsonWriterOptions options = new()
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                Indented = true,
                IndentSize = 4,
            };
            await Console.Out.FlushAsync(cancellationToken);
            await using (Stream stream = Console.OpenStandardOutput())
            {
                await using Utf8JsonWriter writer = new(stream, options);
                writer.WriteStartObject();
                foreach (var member in members.Where(x => !string.IsNullOrEmpty(x.Password)))
                    writer.WriteString(member.UserName, member.Password);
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
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            int result = await new GroupDatabase(store.Options).SetCredentialAsync(group, method, password, usernames, allUsers, generate: false, overwrite: false, cancellationToken);
            return PrintCredentialAddResult(group, result, allUsers ? [] : usernames);
        }

        public static async Task<int> GenerateCredentials(
            string group,
            string method,
            string[] usernames,
            bool allUsers,
            bool overwriteExisting,
            StorageDatabase store,
            CancellationToken cancellationToken = default)
        {
            int result = await new GroupDatabase(store.Options).SetCredentialAsync(group, method, "", usernames, allUsers, generate: true, overwriteExisting, cancellationToken);
            return PrintCredentialAddResult(group, result, allUsers ? [] : usernames);
        }

        public static Task<int> RemoveCredentials(string group, string[] usernames, bool allUsers, StorageDatabase store, CancellationToken cancellationToken = default) =>
            new GroupDatabase(store.Options).RemoveCredentialsAsync(group, usernames, allUsers, cancellationToken);

        private static int PrintCredentialAddResult(string group, int result, string[] users)
        {
            if (result == -2)
            {
                Console.WriteLine($"Error: Group {group} doesn't exist.");
                return -2;
            }
            if (users.Length == 0)
            {
                Console.WriteLine($"Applied credential to group {group}.");
                return result;
            }
            foreach (string user in users)
                Console.WriteLine($"Applied credential to {user} in {group}.");
            return result;
        }

        public static async Task<int> GetDataUsage(string group, SortBy? sortBy, string? from, string? to, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            if (!TrafficRange.TryParseRange(from, to, out var range))
            {
                Console.WriteLine("Error: invalid time range. Use --from yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss (UTC); an instant --to is exclusive.");
                return -1;
            }
            var trafficDb = new TrafficDatabase(store.Options);
            var usage = (await trafficDb.ListGroupUsageAsync(range, cancellationToken))
                .FirstOrDefault(x => string.Equals(x.Group, group, StringComparison.Ordinal));
            if (usage is null)
            {
                Console.WriteLine($"Error: group {group} doesn't exist.");
                return -2;
            }
            var settings = await new AdminDatabase(store.Options).GetSettingsAsync(cancellationToken);
            var records = usage.Members.ToList();
            SortBy sortByInEffect = sortBy ?? settings.GroupDataUsageDefaultSortBy;
            records = sortByInEffect switch
            {
                SortBy.DefaultDescending => [.. records.AsEnumerable().Reverse()],
                SortBy.NameAscending => [.. records.OrderBy(x => x.UserName)],
                SortBy.NameDescending => [.. records.OrderByDescending(x => x.UserName)],
                SortBy.DataUsedAscending => [.. records.OrderBy(x => x.TotalBytes)],
                SortBy.DataUsedDescending => [.. records.OrderByDescending(x => x.TotalBytes)],
                SortBy.DataRemainingAscending => [.. records.OrderBy(x => x.BytesRemaining)],
                SortBy.DataRemainingDescending => [.. records.OrderByDescending(x => x.BytesRemaining)],
                _ => records,
            };
            Console.WriteLine($"{"Group",-18}{group}");
            Console.WriteLine($"{"Range",-18}{range.Describe()}");
            Console.WriteLine($"{"Total",-18}{InteractionHelper.HumanReadableDataString1024(usage.TotalBytes)}");
            Console.WriteLine($"{"Download",-18}{InteractionHelper.HumanReadableDataString1024(usage.Traffic.DownlinkBytes)}");
            Console.WriteLine($"{"Upload",-18}{InteractionHelper.HumanReadableDataString1024(usage.Traffic.UplinkBytes)}");
            if (usage.OutlineBytes != 0UL)
                Console.WriteLine($"{"Outline current",-18}{InteractionHelper.HumanReadableDataString1024(usage.OutlineBytes)}");
            Console.WriteLine($"{"Lifetime used",-18}{InteractionHelper.HumanReadableDataString1024(usage.LifetimeBytesUsed)}");
            if (usage.BytesRemaining != 0UL)
                Console.WriteLine($"{"Data remaining",-18}{InteractionHelper.HumanReadableDataString1024(usage.BytesRemaining)}");
            if (usage.DataLimitInBytes != 0UL)
                Console.WriteLine($"{"Data limit",-18}{InteractionHelper.HumanReadableDataString1024(usage.DataLimitInBytes)}");
            if (records.Count == 0)
                return 0;
            var rows = records.Select(record => (
                record.UserName,
                Total: InteractionHelper.HumanReadableDataString1024(record.TotalBytes),
                Download: InteractionHelper.HumanReadableDataString1024(record.Traffic.DownlinkBytes),
                Upload: InteractionHelper.HumanReadableDataString1024(record.Traffic.UplinkBytes),
                Remaining: record.BytesRemaining != 0UL ? InteractionHelper.HumanReadableDataString1024(record.BytesRemaining) : string.Empty)).ToArray();
            bool showRemaining = rows.Any(x => x.Remaining.Length != 0);
            int[] widths = showRemaining
                ? [
                    ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.UserName)),
                    ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                    ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
                    ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
                    ConsoleHelper.MeasureTableColumn("Data Remaining", rows.Select(x => x.Remaining)),
                ]
                : [
                    ConsoleHelper.MeasureTableColumn("User", rows.Select(x => x.UserName)),
                    ConsoleHelper.MeasureTableColumn("Total", rows.Select(x => x.Total)),
                    ConsoleHelper.MeasureTableColumn("Download", rows.Select(x => x.Download)),
                    ConsoleHelper.MeasureTableColumn("Upload", rows.Select(x => x.Upload)),
                ];
            Console.Out.WriteTableBorder(widths);
            Console.Out.WriteTableRow(
                widths,
                showRemaining ? ["User", "Total", "Download", "Upload", "Data Remaining"] : ["User", "Total", "Download", "Upload"]);
            Console.Out.WriteTableBorder(widths);
            foreach (var (UserName, Total, Download, Upload, Remaining) in rows)
            {
                Console.Out.WriteTableRow(
                    widths,
                    showRemaining
                        ? [UserName, Total, Download, Upload, Remaining]
                        : [UserName, Total, Download, Upload]);
            }
            Console.Out.WriteTableBorder(widths);
            return 0;
        }

        public static async Task<int> GetDataLimit(string group, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var g = await new GroupDatabase(store.Options).GetAsync(group, cancellationToken);
            if (g is null)
            {
                Console.WriteLine($"Error: group {group} doesn't exist.");
                return -2;
            }
            Console.WriteLine($"{"Group",-24}{group}");
            if (g.DataLimitInBytes != 0UL)
                Console.WriteLine($"{"Global data limit",-24}{InteractionHelper.HumanReadableDataString1024(g.DataLimitInBytes)}");
            if (g.PerUserDataLimitInBytes != 0UL)
                Console.WriteLine($"{"Per-user data limit",-24}{InteractionHelper.HumanReadableDataString1024(g.PerUserDataLimitInBytes)}");
            return 0;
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

        public static Task<int> SetDataLimit(
            string[] groups,
            ulong? global,
            ulong? perUser,
            string[] usernames,
            StorageDatabase store,
            CancellationToken cancellationToken = default) =>
            new GroupDatabase(store.Options).SetDataLimitAsync(groups, global, perUser, usernames, cancellationToken);

        public static Task<int> PullAsync(ReadOnlyMemory<string> groupNames, StorageDatabase store, CancellationToken cancellationToken = default) =>
            SyncGroupsAsync(groupNames, store, pull: true, cancellationToken);

        public static Task<int> DeployAsync(ReadOnlyMemory<string> groupNames, StorageDatabase store, CancellationToken cancellationToken = default) =>
            SyncGroupsAsync(groupNames, store, pull: false, cancellationToken);

        private static async Task<int> SyncGroupsAsync(ReadOnlyMemory<string> groupNames, StorageDatabase store, bool pull, CancellationToken cancellationToken)
        {
            var db = new GroupSyncDatabase(store.Options);
            var report = groupNames.IsEmpty
                ? await db.SyncAllAsync(pull, cancellationToken)
                : await db.SyncAsync(groupNames.ToArray(), pull, cancellationToken);
            if (report.Errors is { } errors)
            {
                foreach (var (group, message) in errors)
                    Console.Error.WriteLine($"{group}: {message}");
            }
            return report.FailedGroups.Count == 0 ? 0 : 1;
        }
    }
}
