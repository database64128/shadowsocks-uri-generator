using ShadowsocksUriGenerator.Protocols;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using System.Text.Json;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Outline server connection details for a group.</summary>
public sealed record GroupOutlineDetails(string ApiKey, OutlineServerInfo Info, string? DefaultUser);

/// <summary>Reports groups and users that could not be rotated.</summary>
public sealed record PasswordRotationReport(
    IReadOnlyList<string> MissingUsers,
    IReadOnlyList<string> MissingGroups,
    IReadOnlyList<string> NonOutlineGroups,
    IReadOnlyDictionary<string, string> Failures);

/// <summary>
/// Synchronizes selected groups with their Outline or SSMv1 servers.
/// Every operation reads only the rows it needs and writes in a short transaction.
/// </summary>
public sealed class GroupSyncDatabase(DbContextOptions<StorageContext> options)
{
    public async Task<IReadOnlyList<string>> ListGroupNamesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Groups.AsNoTracking().Select(x => x.Name).ToListAsync(cancellationToken);
    }

    public async Task<OwnedGroupSyncOutcome> SyncForUserAsync(int userId, IReadOnlyList<string>? requestedGroups, bool pull, CancellationToken cancellationToken = default)
    {
        var (resolution, groupNames) = await ResolveGroupNamesAsync(userId, requestedGroups, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groupNames.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));
        return new(OwnedResourceResult.Success, await SyncAsync(groupNames, pull, cancellationToken));
    }

    public async Task<GroupSyncReport> SyncAllAsync(bool pull, CancellationToken cancellationToken = default)
    {
        var groups = await ListGroupNamesAsync(cancellationToken);
        return await SyncAsync(groups, pull, cancellationToken);
    }

    public async Task<GroupSyncReport> SyncAsync(IReadOnlyList<string> groups, bool pull, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count == 0)
            return new([], []);

        await using var db = new StorageContext(options);
        var concurrency = await db.Settings.AsNoTracking().Where(x => x.Id == 1).Select(x => x.ApiRequestConcurrency).SingleAsync(cancellationToken);
        if (concurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(groups), "API request concurrency must be greater than zero.");

        using var httpClient = new HttpClient();
        var failed = new List<string>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string groupName in groups.Distinct(StringComparer.Ordinal))
        {
            try
            {
                if (pull)
                    await PullGroupAsync(groupName, httpClient, cancellationToken);
                else
                    await DeployGroupAsync(groupName, httpClient, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed.Add(groupName);
                errors[groupName] = ex.Message;
            }
        }
        return new(groups, failed, errors);
    }

    public async Task<string?> AssociateOutlineServerAsync(
        string groupName,
        string apiKey,
        bool applyDefaultUser,
        string? defaultUser,
        bool applyDataLimit,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return $"Error: Group {groupName} doesn't exist.";

        OutlineApiKey? key;
        try
        {
            key = JsonSerializer.Deserialize(apiKey, OutlineJsonSerializerContext.Default.OutlineApiKey);
        }
        catch (JsonException)
        {
            return "Error: Invalid API key: deserialization failed.";
        }
        if (key is null)
            return "Error: Invalid API key: deserialization returned null.";
        if (key.CertSha256 is { Length: > 0 } cert && cert.Length != 64)
            return "Error: Malformed CertSha256: length is not 64.";

        group.OutlineApiUrl = key.ApiUrl.OriginalString;
        group.OutlineCertSha256 = key.CertSha256;
        using var httpClient = new HttpClient();
        try
        {
            await PullOutlineAsync(db, group, httpClient, cancellationToken);
            if (applyDefaultUser && !string.IsNullOrEmpty(defaultUser))
            {
                using var api = CreateOutlineClient(httpClient, group);
                await EnsureSuccessAsync(await api.SetAccessKeyNameAsync("0", defaultUser, cancellationToken), cancellationToken);
            }
            if (applyDataLimit)
            {
                using var api = CreateOutlineClient(httpClient, group);
                await EnsureSuccessAsync(await api.SetDataLimitAsync(group.PerUserDataLimitInBytes, cancellationToken), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is GroupApiRequestException or HttpRequestException or JsonException)
        {
            return $"Error: {ex.Message}";
        }
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public async Task<GroupOutlineDetails?> GetOutlineServerAsync(string groupName, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.OutlineApiUrl != null && x.Name == groupName, cancellationToken);
        if (group is null)
            return null;
        var defaultUser = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupName == groupName && x.Id == "0")
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken);
        var apiKey = new OutlineApiKey(new Uri(group.OutlineApiUrl!), group.OutlineCertSha256);
        var info = new OutlineServerInfo
        {
            Name = group.OutlineName ?? "",
            ServerId = group.OutlineServerId ?? "",
            MetricsEnabled = group.OutlineMetricsEnabled,
            CreatedTimestampMs = group.OutlineCreatedTimestamp,
            Version = group.OutlineVersion ?? "",
            AccessKeyDataLimit = group.OutlineAccessKeyDataLimit is ulong limit ? new(limit) : null,
            PortForNewAccessKeys = group.OutlinePortForNewAccessKeys,
            HostnameForAccessKeys = group.OutlineHostnameForAccessKeys ?? "",
        };
        return new(JsonSerializer.Serialize(apiKey, OutlineJsonSerializerContext.Default.OutlineApiKey), info, defaultUser);
    }

    public async Task<OutlineServerInfo?> SetOutlineServerAsync(
        string groupName,
        string? name,
        string? hostname,
        int? port,
        bool? metrics,
        string? defaultUser,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group?.OutlineApiUrl is null)
            return null;
        using var httpClient = new HttpClient();
        using var api = CreateOutlineClient(httpClient, group);
        if (!string.IsNullOrEmpty(name))
            await EnsureSuccessAsync(await api.SetServerNameAsync(name, cancellationToken), cancellationToken);
        if (!string.IsNullOrEmpty(hostname))
            await EnsureSuccessAsync(await api.SetServerHostnameAsync(hostname, cancellationToken), cancellationToken);
        if (port is int value)
            await EnsureSuccessAsync(await api.SetAccessKeysPortAsync(value, cancellationToken), cancellationToken);
        if (metrics is bool enabled)
            await EnsureSuccessAsync(await api.SetServerMetricsAsync(enabled, cancellationToken), cancellationToken);
        if (!string.IsNullOrEmpty(defaultUser))
            await EnsureSuccessAsync(await api.SetAccessKeyNameAsync("0", defaultUser, cancellationToken), cancellationToken);
        var info = await PullOutlineAsync(db, group, httpClient, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return info;
    }

    public async Task<bool> RemoveOutlineServerAsync(string groupName, bool removeCredentials, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group is null)
            return false;
        group.OutlineApiUrl = null;
        group.OutlineCertSha256 = null;
        group.HasOutlineServerInfo = false;
        group.OutlineName = null;
        group.OutlineServerId = null;
        group.OutlineMetricsEnabled = false;
        group.OutlineCreatedTimestamp = default;
        group.OutlineVersion = null;
        group.OutlineAccessKeyDataLimit = null;
        group.OutlinePortForNewAccessKeys = 0;
        group.OutlineHostnameForAccessKeys = null;
        group.HasOutlineAccessKeys = false;
        group.HasOutlineDataUsage = false;
        var memberships = await db.Memberships.Where(x => x.GroupName == groupName).ToArrayAsync(cancellationToken);
        foreach (var membership in memberships)
        {
            if (membership.BytesUsed > 0)
            {
                ulong used = membership.BytesUsed;
                await db.Users.Where(x => x.Name == membership.UserName)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.BytesUsed, x => x.BytesUsed >= used ? x.BytesUsed - used : 0UL), cancellationToken);
            }
            membership.BytesUsed = 0;
            membership.BytesRemaining = membership.DataLimitInBytes > 0 ? membership.DataLimitInBytes : group.PerUserDataLimitInBytes;
        }
        group.BytesUsed = 0;
        await db.OutlineKeys.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineUsage.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
        if (removeCredentials)
            await db.Memberships.Where(x => x.GroupName == groupName).ExecuteUpdateAsync(
                setters => setters.SetProperty(x => x.Method, "").SetProperty(x => x.Password, ""), cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<PasswordRotationReport> RotatePasswordsAsync(
        bool allGroups,
        IReadOnlyList<string> groups,
        IReadOnlyList<string> usernames,
        CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        List<string> missingUsers = [];
        if (usernames.Count > 0)
        {
            var existingUsers = await db.Users.AsNoTracking()
                .Where(x => usernames.Contains(x.Name))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken);
            var existingSet = existingUsers.ToHashSet(StringComparer.Ordinal);
            missingUsers.AddRange(usernames.Where(x => !existingSet.Contains(x)));
        }

        List<string> missingGroups = [];
        List<string> nonOutlineGroups = [];
        string[] targetGroups;
        if (allGroups)
        {
            targetGroups = await db.Groups.Where(x => x.OutlineApiUrl != null).Select(x => x.Name).ToArrayAsync(cancellationToken);
        }
        else if (groups.Count > 0)
        {
            var rows = await db.Groups.AsNoTracking()
                .Where(x => groups.Contains(x.Name))
                .Select(x => new { x.Name, HasOutline = x.OutlineApiUrl != null })
                .ToArrayAsync(cancellationToken);
            var found = rows.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            missingGroups.AddRange(groups.Where(x => !found.Contains(x)));
            nonOutlineGroups.AddRange(rows.Where(x => !x.HasOutline).Select(x => x.Name));
            targetGroups = rows.Where(x => x.HasOutline).Select(x => x.Name).ToArray();
        }
        else
        {
            targetGroups = await db.Groups
                .Where(x => x.OutlineApiUrl != null && db.Memberships.Any(m => m.GroupName == x.Name && usernames.Contains(m.UserName)))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken);
        }

        Dictionary<string, string> failures = new(StringComparer.Ordinal);
        using var httpClient = new HttpClient();
        foreach (string groupName in targetGroups.Distinct(StringComparer.Ordinal))
        {
            try
            {
                await using var groupDb = new StorageContext(options);
                await using var transaction = await groupDb.Database.BeginTransactionAsync(cancellationToken);
                var group = await groupDb.Groups.SingleAsync(x => x.Name == groupName, cancellationToken);
                using var api = CreateOutlineClient(httpClient, group);
                var response = await api.GetAccessKeysAsync(cancellationToken);
                var keys = (response?.AccessKeys ?? [])
                    .Where(x => x.Id != "0" && (usernames.Count == 0 || usernames.Contains(x.Name)))
                    .ToArray();
                foreach (var key in keys)
                    await EnsureSuccessAsync(await api.DeleteAccessKeyAsync(key.Id, cancellationToken), cancellationToken);
                await groupDb.Memberships.Where(x => x.GroupName == groupName && (usernames.Count == 0 || usernames.Contains(x.UserName)))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Method, "").SetProperty(x => x.Password, ""), cancellationToken);
                await groupDb.OutlineKeys.Where(x => x.GroupName == groupName).ExecuteDeleteAsync(cancellationToken);
                await DeployOutlineAsync(groupDb, group, httpClient, cancellationToken);
                await BumpRevisionAsync(groupDb, cancellationToken);
                await groupDb.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                failures[groupName] = ex.Message;
            }
        }

        return new(missingUsers, missingGroups, nonOutlineGroups, failures);
    }

    private async Task PullGroupAsync(string groupName, HttpClient httpClient, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken)
            ?? throw new GroupApiRequestException(groupName, "Group not found", null);
        bool changed = false;
        if (group.OutlineApiUrl is not null)
        {
            await PullOutlineAsync(db, group, httpClient, cancellationToken);
            changed = true;
        }
        if (group.SsmBaseUri is not null)
        {
            await PullSsmAsync(db, group, httpClient, cancellationToken);
            changed = true;
        }
        if (!changed)
            return;
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task DeployGroupAsync(string groupName, HttpClient httpClient, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken)
            ?? throw new GroupApiRequestException(groupName, "Group not found", null);
        bool changed = false;
        if (group.OutlineApiUrl is not null)
        {
            await DeployOutlineAsync(db, group, httpClient, cancellationToken);
            changed = true;
        }
        if (group.SsmBaseUri is not null)
        {
            await DeploySsmAsync(db, group, httpClient, cancellationToken);
            changed = true;
        }
        if (!changed)
            return;
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<OutlineServerInfo> PullOutlineAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var info = await api.GetServerInfoAsync(cancellationToken)
            ?? throw new GroupApiRequestException(group.Name, "Failed to pull server information", null);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var usage = await api.GetDataUsageAsync(cancellationToken);

        group.HasOutlineServerInfo = true;
        group.OutlineName = info.Name;
        group.OutlineServerId = info.ServerId;
        group.OutlineMetricsEnabled = info.MetricsEnabled;
        group.OutlineCreatedTimestamp = info.CreatedTimestampMs;
        group.OutlineVersion = info.Version;
        group.OutlineAccessKeyDataLimit = info.AccessKeyDataLimit?.Bytes;
        group.OutlinePortForNewAccessKeys = info.PortForNewAccessKeys;
        group.OutlineHostnameForAccessKeys = info.HostnameForAccessKeys;
        group.HasOutlineAccessKeys = true;
        group.HasOutlineDataUsage = usage is not null;

        await db.OutlineKeys.Where(x => x.GroupName == group.Name).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineUsage.Where(x => x.GroupName == group.Name).ExecuteDeleteAsync(cancellationToken);
        var memberships = await db.Memberships.Where(x => x.GroupName == group.Name).ToDictionaryAsync(x => x.UserName, cancellationToken);
        var userIds = await db.Users.AsNoTracking()
            .Where(x => accessKeys.Select(k => k.Name).Contains(x.Name))
            .ToDictionaryAsync(x => x.Name, x => x.Id, cancellationToken);

        for (int i = 0; i < accessKeys.Count; i++)
        {
            var key = accessKeys[i];
            db.OutlineKeys.Add(new OutlineKeyRecord
            {
                GroupName = group.Name,
                Position = i,
                Id = key.Id,
                Name = key.Name,
                Password = key.Password,
                Port = key.Port,
                Method = key.Method,
                DataLimit = key.DataLimit?.Bytes,
                AccessUrl = key.AccessUrl,
            });
            if (usage is not null && int.TryParse(key.Id, out int keyId) && usage.BytesTransferredByUserId.TryGetValue(keyId, out ulong bytes))
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupName = group.Name, KeyId = keyId, Bytes = bytes });

            if (!memberships.TryGetValue(key.Name, out var membership))
                continue;
            membership.Method = key.Method;
            membership.Password = key.Password;
            if (key.DataLimit is OutlineDataLimit limit)
                membership.DataLimitInBytes = limit.Bytes;
            if (usage is not null && int.TryParse(key.Id, out keyId) && usage.BytesTransferredByUserId.TryGetValue(keyId, out ulong used))
            {
                await ApplyUsageAsync(db, group, membership, userIds.GetValueOrDefault(key.Name), used);
            }
        }
        return info;
    }

    private static async Task DeployOutlineAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var memberships = await db.Memberships.Where(x => x.GroupName == group.Name).ToArrayAsync(cancellationToken);
        var memberNames = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);

        foreach (var key in accessKeys.Where(x => x.Id != "0" && !memberNames.Contains(x.Name)))
            await EnsureSuccessAsync(await api.DeleteAccessKeyAsync(key.Id, cancellationToken), cancellationToken);

        await db.OutlineKeys.Where(x => x.GroupName == group.Name).ExecuteDeleteAsync(cancellationToken);
        int position = 0;
        foreach (var membership in memberships)
        {
            string method = membership.Method;
            string password = membership.Password;
            if (string.IsNullOrEmpty(method))
                method = group.SsmServerMethod ?? "";
            if (string.IsNullOrEmpty(password))
                password = GeneratePassword(method);
            var key = accessKeys.FirstOrDefault(x => x.Id != "0" && x.Name == membership.UserName);
            if (key is null)
            {
                using var response = await api.CreateAccessKeyAsync(cancellationToken);
                await EnsureSuccessAsync(response, cancellationToken);
                key = await response.Content.ReadFromJsonAsync(OutlineJsonSerializerContext.Default.OutlineAccessKey, cancellationToken)
                    ?? throw new GroupApiRequestException(group.Name, "Deserialized access key is null", null);
                await EnsureSuccessAsync(await api.SetAccessKeyNameAsync(key.Id, membership.UserName, cancellationToken), cancellationToken);
                key.Name = membership.UserName;
            }
            ulong limit = membership.DataLimitInBytes > 0 ? membership.DataLimitInBytes : group.PerUserDataLimitInBytes;
            if (limit > 0)
            {
                await EnsureSuccessAsync(await api.SetAccessKeyDataLimitAsync(key.Id, limit, cancellationToken), cancellationToken);
                key.DataLimit = new(limit);
            }
            else if (key.DataLimit is not null)
            {
                await EnsureSuccessAsync(await api.DeleteAccessKeyDataLimitAsync(key.Id, cancellationToken), cancellationToken);
                key.DataLimit = null;
            }
            membership.Method = key.Method;
            membership.Password = key.Password;
            db.OutlineKeys.Add(new OutlineKeyRecord
            {
                GroupName = group.Name,
                Position = position++,
                Id = key.Id,
                Name = key.Name,
                Password = key.Password,
                Port = key.Port,
                Method = key.Method,
                DataLimit = key.DataLimit?.Bytes,
                AccessUrl = key.AccessUrl,
            });
        }
        group.HasOutlineAccessKeys = true;
        if (group.PerUserDataLimitInBytes > 0)
            await EnsureSuccessAsync(await api.SetDataLimitAsync(group.PerUserDataLimitInBytes, cancellationToken), cancellationToken);
        else
            await EnsureSuccessAsync(await api.DeleteDataLimitAsync(cancellationToken), cancellationToken);
    }

    private static async Task PullSsmAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        var api = new SSMv1ApiClient(httpClient, new Uri(group.SsmBaseUri!));
        var info = await api.GetServerInfoAsync(cancellationToken);
        if (info is not null)
        {
            group.SsmServerName = info.Server;
            group.SsmApiVersion = info.ApiVersion;
        }
        var users = (await api.ListUsersAsync(cancellationToken))?.Users ?? [];
        var serverNames = users.Select(x => x.Username).ToArray();
        var knownUsers = await db.Users.AsNoTracking().Where(x => serverNames.Contains(x.Name)).ToDictionaryAsync(x => x.Name, x => x.Id, cancellationToken);
        var memberships = await db.Memberships.Where(x => x.GroupName == group.Name).ToDictionaryAsync(x => x.UserName, cancellationToken);
        foreach (var user in users)
        {
            if (!knownUsers.ContainsKey(user.Username))
                continue;
            if (!memberships.TryGetValue(user.Username, out var membership))
            {
                membership = new MembershipRecord { UserName = user.Username, GroupName = group.Name, Method = group.SsmServerMethod ?? "" };
                db.Memberships.Add(membership);
                memberships.Add(user.Username, membership);
            }
            membership.Method = group.SsmServerMethod ?? membership.Method;
            membership.Password = user.UserPSK;
        }

        var stats = await api.GetAndClearStatsAsync(cancellationToken);
        if (stats is null)
            return;

        await db.SsmStats.Where(x => x.GroupName == group.Name).ExecuteDeleteAsync(cancellationToken);
        await db.SsmUserStats.Where(x => x.GroupName == group.Name).ExecuteDeleteAsync(cancellationToken);
        db.SsmStats.Add(ToSsmStatsRecord(group.Name, stats));
        foreach (var userStats in stats.Users)
        {
            db.SsmUserStats.Add(ToSsmUserStatsRecord(group.Name, userStats));
            if (!memberships.TryGetValue(userStats.Username, out var membership))
                continue;
            ulong used = userStats.DownlinkBytes + userStats.UplinkBytes;
            await ApplyUsageAsync(db, group, membership, knownUsers.GetValueOrDefault(userStats.Username), used);
        }
    }

    private static async Task DeploySsmAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        var api = new SSMv1ApiClient(httpClient, new Uri(group.SsmBaseUri!));
        var serverUsers = (await api.ListUsersAsync(cancellationToken))?.Users ?? [];
        var memberships = await db.Memberships.Where(x => x.GroupName == group.Name).ToArrayAsync(cancellationToken);
        var memberNames = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);
        foreach (var serverUser in serverUsers.Where(x => !memberNames.Contains(x.Username)))
            await api.DeleteUserAsync(serverUser.Username, cancellationToken);
        var serverPasswordByName = serverUsers.ToDictionary(x => x.Username, x => x.UserPSK, StringComparer.Ordinal);
        foreach (var membership in memberships)
        {
            if (string.IsNullOrEmpty(membership.Method))
                membership.Method = group.SsmServerMethod ?? "";
            if (string.IsNullOrEmpty(membership.Password))
                membership.Password = GeneratePassword(membership.Method);
            if (serverPasswordByName.TryGetValue(membership.UserName, out string? serverPassword))
            {
                if (serverPassword != membership.Password)
                    await api.UpdateUserAsync(membership.UserName, membership.Password, cancellationToken);
            }
            else
            {
                await api.AddUserAsync(new SSMv1UserInfo { Username = membership.UserName, UserPSK = membership.Password }, cancellationToken);
            }
        }
    }

    private static async Task ApplyUsageAsync(StorageContext db, GroupRecord group, MembershipRecord membership, int? userId, ulong bytesUsed)
    {
        ulong previous = membership.BytesUsed;
        membership.BytesUsed = bytesUsed;
        ulong limit = membership.DataLimitInBytes > 0 ? membership.DataLimitInBytes : group.PerUserDataLimitInBytes;
        membership.BytesRemaining = limit > bytesUsed ? limit - bytesUsed : 0UL;
        if (bytesUsed >= previous)
        {
            ulong delta = bytesUsed - previous;
            group.BytesUsed += delta;
            if (userId is int id)
                await db.Users.Where(x => x.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.BytesUsed, x => x.BytesUsed + delta));
        }
        else
        {
            ulong delta = previous - bytesUsed;
            group.BytesUsed = group.BytesUsed >= delta ? group.BytesUsed - delta : 0UL;
            if (userId is int id)
                await db.Users.Where(x => x.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.BytesUsed, x => x.BytesUsed >= delta ? x.BytesUsed - delta : 0UL));
        }
    }

    private async Task<(OwnedResourceResult Resolution, IReadOnlyList<string> GroupNames)> ResolveGroupNamesAsync(int userId, IReadOnlyList<string>? requestedGroups, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, []);
        var owned = await db.Groups.AsNoTracking().Where(x => x.OwnerUserId == userId).Select(x => x.Name).ToArrayAsync(cancellationToken);
        if (requestedGroups is null || requestedGroups.Count == 0)
            return (OwnedResourceResult.Success, owned);
        var requested = requestedGroups.Distinct(StringComparer.Ordinal).ToArray();
        var existing = await db.Groups.AsNoTracking().Where(x => requested.Contains(x.Name)).Select(x => x.Name).ToArrayAsync(cancellationToken);
        if (existing.Length != requested.Length)
            return (OwnedResourceResult.NotFound, []);
        var ownedSet = owned.ToHashSet(StringComparer.Ordinal);
        return requested.All(ownedSet.Contains)
            ? (OwnedResourceResult.Success, requested)
            : (OwnedResourceResult.Forbidden, []);
    }

    private static OutlineApiClient CreateOutlineClient(HttpClient httpClient, GroupRecord group) =>
        new(httpClient, new OutlineApiKey(new Uri(group.OutlineApiUrl!), group.OutlineCertSha256));

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new GroupApiRequestException("", $"API request failed: {await response.Content.ReadAsStringAsync(cancellationToken)}", null);
    }

    private static SsmStatsRecord ToSsmStatsRecord(string groupName, SSMv1Stats stats) => new()
    {
        GroupName = groupName,
        Position = -1,
        Date = DateOnly.FromDateTime(DateTime.UtcNow),
        DownlinkPackets = stats.DownlinkPackets,
        DownlinkBytes = stats.DownlinkBytes,
        UplinkPackets = stats.UplinkPackets,
        UplinkBytes = stats.UplinkBytes,
        TcpSessions = stats.TcpSessions,
        UdpSessions = stats.UdpSessions,
    };

    private static SsmUserStatsRecord ToSsmUserStatsRecord(string groupName, SSMv1UserStats stats) => new()
    {
        GroupName = groupName,
        Position = -1,
        UserName = stats.Username,
        DownlinkPackets = stats.DownlinkPackets,
        DownlinkBytes = stats.DownlinkBytes,
        UplinkPackets = stats.UplinkPackets,
        UplinkBytes = stats.UplinkBytes,
        TcpSessions = stats.TcpSessions,
        UdpSessions = stats.UdpSessions,
    };

    private static string GeneratePassword(string method) => CredentialGenerator.GeneratePassword(method);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
