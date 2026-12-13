using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.Protocols;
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
    public async Task<OwnedGroupSyncOutcome> SyncForUserAsync(int userId, IReadOnlyList<string>? requestedGroups, bool pull, CancellationToken cancellationToken = default)
    {
        var (resolution, groups) = await ResolveGroupsAsync(userId, requestedGroups, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groups.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));
        return new(OwnedResourceResult.Success, await SyncTargetsAsync(groups, pull, cancellationToken));
    }

    public async Task<OwnedGroupSyncOutcome> SyncForUserByIdsAsync(int userId, IReadOnlyList<int>? requestedGroupIds, bool pull, CancellationToken cancellationToken = default)
    {
        var (resolution, groups) = await ResolveGroupsByIdsAsync(userId, requestedGroupIds, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groups.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));
        return new(OwnedResourceResult.Success, await SyncTargetsAsync(groups, pull, cancellationToken));
    }

    public async Task<GroupSyncReport> SyncAllAsync(bool pull, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        GroupRecord[] groups = await db.Groups.AsNoTracking().OrderBy(x => x.Name).ToArrayAsync(cancellationToken);
        return await SyncTargetsAsync(groups, pull, cancellationToken);
    }

    public async Task<GroupSyncReport> SyncAsync(IReadOnlyList<string> groups, bool pull, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groups);
        if (groups.Count == 0)
            return new([], []);
        await using var db = new StorageContext(options);
        string[] names = [.. groups.Distinct(StringComparer.Ordinal)];
        GroupRecord[] found = await db.Groups.AsNoTracking()
            .Where(x => names.Contains(x.Name))
            .ToArrayAsync(cancellationToken);
        var report = await SyncTargetsAsync(found, pull, cancellationToken);
        var foundNames = found.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        string[] missing = [.. names.Where(name => !foundNames.Contains(name))];
        if (missing.Length == 0)
            return report;
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (report.Errors is { } existingErrors)
            foreach (var (name, message) in existingErrors)
                errors[name] = message;
        foreach (string name in missing)
            errors[name] = "Group not found";
        return new(report.Groups, [.. report.FailedGroups, .. missing], errors);
    }

    private static readonly HttpClient s_httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly HttpClient s_ssmAdminHttpClient = SSMv1EndpointPolicy.CreateAdminHttpClient();
    private static readonly HttpClient s_ssmOwnedHttpClient = SSMv1EndpointPolicy.CreateOwnedHttpClient();

    private async Task<GroupSyncReport> SyncTargetsAsync(IReadOnlyList<GroupRecord> groups, bool pull, CancellationToken cancellationToken)
    {
        if (groups.Count == 0)
            return new([], []);

        await using var db = new StorageContext(options);
        var settings = await db.Settings.AsNoTracking()
            .Where(x => x.Id == 1)
            .Select(x => new { x.ApiRequestConcurrency, x.SsmTrafficRetentionDays })
            .SingleAsync(cancellationToken);
        int concurrency = settings.ApiRequestConcurrency;
        if (concurrency <= 0)
            throw new InvalidOperationException("API request concurrency must be greater than zero.");

        GroupRecord[] targets = [.. groups.DistinctBy(x => x.Id)];
        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var httpClient = s_httpClient;
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Min(concurrency, targets.Length),
            },
            async (group, token) =>
            {
                try
                {
                    if (pull)
                        await PullGroupAsync(group, settings.SsmTrafficRetentionDays, httpClient, token);
                    else
                        await DeployGroupAsync(group, httpClient, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failures[group.Name] = ex.Message;
                }
            });

        string[] groupNames = [.. targets.Select(x => x.Name)];
        string[] failed = [.. groupNames.Where(failures.ContainsKey)];
        var errors = failed.ToDictionary(x => x, x => failures[x], StringComparer.Ordinal);
        return new(groupNames, failed, errors,
            [.. targets.Select(x => x.Id)],
            [.. targets.Where(x => failures.ContainsKey(x.Name)).Select(x => x.Id)]);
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
        var httpClient = s_httpClient;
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
            .Where(x => x.GroupId == group.Id && x.Id == "0")
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken);
        var apiKey = new OutlineApiKey(new Uri(group.OutlineApiUrl!), group.OutlineCertSha256);
        var info = new OutlineServerInfo
        {
            Name = group.OutlineName ?? "",
            ServerId = group.OutlineServerId ?? Guid.Empty,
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
        var httpClient = s_httpClient;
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
        await db.OutlineKeys.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineUsage.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        if (removeCredentials)
            await db.Memberships.Where(x => x.GroupId == group.Id).ExecuteUpdateAsync(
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
            targetGroups = [.. rows.Where(x => x.HasOutline).Select(x => x.Name)];
        }
        else
        {
            targetGroups = await db.Groups
                .Where(x => x.OutlineApiUrl != null && db.Memberships.Any(m => m.GroupId == x.Id && usernames.Contains(m.UserName)))
                .Select(x => x.Name)
                .ToArrayAsync(cancellationToken);
        }

        Dictionary<string, string> failures = [with(StringComparer.Ordinal)];
        var httpClient = s_httpClient;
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
                int groupId = group.Id;
                await groupDb.Memberships.Where(x => x.GroupId == groupId && (usernames.Count == 0 || usernames.Contains(x.UserName)))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Method, "").SetProperty(x => x.Password, ""), cancellationToken);
                await groupDb.OutlineKeys.Where(x => x.GroupId == groupId).ExecuteDeleteAsync(cancellationToken);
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

    private async Task PullGroupAsync(GroupRecord group, int retentionDays, HttpClient httpClient, CancellationToken cancellationToken)
    {
        Task<OutlinePullData>? outlineTask = group.OutlineApiUrl is null
            ? null
            : FetchOutlineAsync(group, httpClient, cancellationToken);
        Task<SsmPullData>? ssmTask = group.SsmBaseUri is null
            ? null
            : FetchSsmAsync(group, cancellationToken);
        if (outlineTask is null && ssmTask is null)
            return;

        var pending = new List<Task>(2);
        if (outlineTask is not null)
            pending.Add(outlineTask);
        if (ssmTask is not null)
            pending.Add(ssmTask);
        await Task.WhenAll(pending);

        var outline = outlineTask is null ? null : await outlineTask;
        var ssm = ssmTask is null ? null : await ssmTask;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var writeGroup = db.Groups.Attach(group).Entity;
        if (outline is not null)
            await ApplyOutlinePullAsync(db, writeGroup, outline, cancellationToken);
        if (ssm is not null)
            await ApplySsmPullAsync(db, writeGroup, ssm, retentionDays, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task DeployGroupAsync(GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        MembershipRecord[] memberships;
        await using (var readDb = new StorageContext(options))
        {
            memberships = await readDb.Memberships.AsNoTracking()
                .Where(x => x.GroupId == group.Id)
                .OrderBy(x => x.UserName)
                .ToArrayAsync(cancellationToken);
        }

        Task<OutlineDeployData>? outlineTask = group.OutlineApiUrl is null
            ? null
            : FetchOutlineDeployAsync(group, memberships, httpClient, cancellationToken);
        Task<SsmDeployData>? ssmTask = group.SsmBaseUri is null
            ? null
            : FetchSsmDeployAsync(group, memberships, cancellationToken);
        if (outlineTask is null && ssmTask is null)
            return;

        var pending = new List<Task>(2);
        if (outlineTask is not null)
            pending.Add(outlineTask);
        if (ssmTask is not null)
            pending.Add(ssmTask);
        await Task.WhenAll(pending);

        var outline = outlineTask is null ? null : await outlineTask;
        var ssm = ssmTask is null ? null : await ssmTask;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var writeGroup = db.Groups.Attach(group).Entity;
        if (outline is not null)
            await ApplyOutlineDeployAsync(db, writeGroup, outline, cancellationToken);
        if (ssm is not null)
            await ApplySsmDeployAsync(db, writeGroup, ssm, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<OutlineServerInfo> PullOutlineAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        var data = await FetchOutlineAsync(group, httpClient, cancellationToken);
        await ApplyOutlinePullAsync(db, group, data, cancellationToken);
        return data.Info;
    }

    private static async Task<OutlinePullData> FetchOutlineAsync(GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var info = await api.GetServerInfoAsync(cancellationToken)
            ?? throw new GroupApiRequestException(group.Name, "Failed to pull server information", null);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var usage = await api.GetDataUsageAsync(cancellationToken);
        return new(info, accessKeys, usage);
    }

    private static async Task ApplyOutlinePullAsync(StorageContext db, GroupRecord group, OutlinePullData data, CancellationToken cancellationToken)
    {
        var info = data.Info;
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
        group.HasOutlineDataUsage = data.Usage is not null;

        await db.OutlineKeys.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        await db.OutlineUsage.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserName, cancellationToken);
        for (int i = 0; i < data.AccessKeys.Count; i++)
        {
            var key = data.AccessKeys[i];
            db.OutlineKeys.Add(new OutlineKeyRecord
            {
                GroupId = group.Id,
                Position = i,
                Id = key.Id,
                Name = key.Name,
                Password = key.Password,
                Port = key.Port,
                Method = key.Method,
                DataLimit = key.DataLimit?.Bytes,
                AccessUrl = key.AccessUrl,
            });
            if (data.Usage is not null && int.TryParse(key.Id, out int keyId) && data.Usage.BytesTransferredByUserId.TryGetValue(keyId, out ulong bytes))
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = group.Id, KeyId = keyId, Bytes = bytes });

            if (memberships.TryGetValue(key.Name, out var membership))
            {
                membership.Method = key.Method;
                membership.Password = key.Password;
                if (key.DataLimit is OutlineDataLimit limit)
                    membership.DataLimitInBytes = limit.Bytes;
            }
        }
    }

    private static async Task DeployOutlineAsync(StorageContext db, GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).OrderBy(x => x.UserName).ToArrayAsync(cancellationToken);
        var data = await FetchOutlineDeployAsync(group, memberships, httpClient, cancellationToken);
        await ApplyOutlineDeployAsync(db, group, data, cancellationToken);
    }

    private static async Task<OutlineDeployData> FetchOutlineDeployAsync(
        GroupRecord group,
        MembershipRecord[] memberships,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var memberNames = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);

        foreach (var key in accessKeys.Where(x => x.Id != "0" && !memberNames.Contains(x.Name)))
            await EnsureSuccessAsync(await api.DeleteAccessKeyAsync(key.Id, cancellationToken), cancellationToken);

        var resultKeys = new List<OutlineKeyRecord>(memberships.Length);
        var credentials = new List<MembershipCredential>(memberships.Length);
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
            resultKeys.Add(new OutlineKeyRecord
            {
                GroupId = group.Id,
                Position = position++,
                Id = key.Id,
                Name = key.Name,
                Password = key.Password,
                Port = key.Port,
                Method = key.Method,
                DataLimit = key.DataLimit?.Bytes,
                AccessUrl = key.AccessUrl,
            });
            credentials.Add(new(membership.UserName, key.Method, key.Password));
        }
        if (group.PerUserDataLimitInBytes > 0)
            await EnsureSuccessAsync(await api.SetDataLimitAsync(group.PerUserDataLimitInBytes, cancellationToken), cancellationToken);
        else
            await EnsureSuccessAsync(await api.DeleteDataLimitAsync(cancellationToken), cancellationToken);
        return new(resultKeys, credentials);
    }

    private static async Task ApplyOutlineDeployAsync(StorageContext db, GroupRecord group, OutlineDeployData data, CancellationToken cancellationToken)
    {
        await db.OutlineKeys.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        db.OutlineKeys.AddRange(data.Keys);
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserName, cancellationToken);
        foreach (var credential in data.Credentials)
            if (memberships.TryGetValue(credential.UserName, out var membership))
            {
                membership.Method = credential.Method;
                membership.Password = credential.Password;
            }
        group.HasOutlineAccessKeys = true;
    }

    /// <summary>
    /// Exempt base URIs (set through the CLI or configured before the policy) keep plain HTTP,
    /// loopback, and private network access, whoever owns the group. Base URIs set through the
    /// owner API or the Telegram bot are re-validated on every sync, including scheduled ones,
    /// and go through the SSRF-hardened client that checks each resolved address.
    /// </summary>
    private static SSMv1ApiClient CreateSsmClient(GroupRecord group)
    {
        var baseUri = new Uri(group.SsmBaseUri!);
        if (group.SsmEndpointExempt)
            return new(s_ssmAdminHttpClient, baseUri);
        if (!SSMv1EndpointPolicy.IsAllowedOwnedBaseUri(baseUri))
            throw new SSMv1ApiException("SSMv1 base URI set by a group owner must be a public HTTPS endpoint.");
        return new(s_ssmOwnedHttpClient, baseUri);
    }

    private static async Task<SsmPullData> FetchSsmAsync(GroupRecord group, CancellationToken cancellationToken)
    {
        var api = CreateSsmClient(group);
        var info = await api.GetServerInfoAsync(cancellationToken);
        var users = (await api.ListUsersAsync(cancellationToken))?.Users ?? [];
        var stats = await api.GetAndClearStatsAsync(cancellationToken);
        return new(info, users, stats, DateTimeOffset.UtcNow);
    }

    private static async Task ApplySsmPullAsync(
        StorageContext db,
        GroupRecord group,
        SsmPullData data,
        int retentionDays,
        CancellationToken cancellationToken)
    {
        if (data.Info is { } info)
        {
            group.SsmServerName = info.Server;
            group.SsmApiVersion = info.ApiVersion;
        }

        var serverNames = data.Users.Select(x => x.Username)
            .Concat(data.Stats?.Users.Select(x => x.Username) ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var knownUsers = await db.Users.AsNoTracking()
            .Where(x => serverNames.Contains(x.Name))
            .ToDictionaryAsync(x => x.Name, x => x.Id, cancellationToken);
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserName, cancellationToken);
        foreach (var user in data.Users)
        {
            if (!knownUsers.ContainsKey(user.Username))
                continue;
            if (!memberships.TryGetValue(user.Username, out var membership))
            {
                membership = new MembershipRecord { UserName = user.Username, GroupId = group.Id, Method = group.SsmServerMethod ?? "" };
                db.Memberships.Add(membership);
                memberships.Add(user.Username, membership);
            }
            membership.Method = group.SsmServerMethod ?? membership.Method;
            membership.Password = user.UserPSK;
        }

        if (data.Stats is not { } stats)
            return;

        if (retentionDays > 0)
            await TrafficDatabase.DeleteSsmSamplesBeforeAsync(db, group.Id, data.CollectedAt.AddDays(-retentionDays), cancellationToken);

        var sample = new SsmTrafficSampleRecord
        {
            GroupId = group.Id,
            CollectedAt = data.CollectedAt,
            DownlinkPackets = stats.DownlinkPackets,
            DownlinkBytes = stats.DownlinkBytes,
            UplinkPackets = stats.UplinkPackets,
            UplinkBytes = stats.UplinkBytes,
            TcpSessions = stats.TcpSessions,
            UdpSessions = stats.UdpSessions,
            Users = [.. stats.Users.Select(userStats => new SsmUserTrafficSampleRecord
            {
                UserName = userStats.Username,
                UserId = knownUsers.TryGetValue(userStats.Username, out int userId) ? userId : null,
                DownlinkPackets = userStats.DownlinkPackets,
                DownlinkBytes = userStats.DownlinkBytes,
                UplinkPackets = userStats.UplinkPackets,
                UplinkBytes = userStats.UplinkBytes,
                TcpSessions = userStats.TcpSessions,
                UdpSessions = userStats.UdpSessions,
            })],
        };
        db.SsmTrafficSamples.Add(sample);
    }

    private static async Task<SsmDeployData> FetchSsmDeployAsync(
        GroupRecord group,
        MembershipRecord[] memberships,
        CancellationToken cancellationToken)
    {
        var api = CreateSsmClient(group);
        var serverUsers = (await api.ListUsersAsync(cancellationToken))?.Users ?? [];
        var memberNames = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);
        foreach (var serverUser in serverUsers.Where(x => !memberNames.Contains(x.Username)))
            await api.DeleteUserAsync(serverUser.Username, cancellationToken);

        var serverPasswordByName = serverUsers.ToDictionary(x => x.Username, x => x.UserPSK, StringComparer.Ordinal);
        var credentials = new List<MembershipCredential>(memberships.Length);
        foreach (var membership in memberships)
        {
            string method = string.IsNullOrEmpty(membership.Method) ? group.SsmServerMethod ?? "" : membership.Method;
            string password = string.IsNullOrEmpty(membership.Password) ? GeneratePassword(method) : membership.Password;
            if (serverPasswordByName.TryGetValue(membership.UserName, out string? serverPassword))
            {
                if (serverPassword != password)
                    await api.UpdateUserAsync(membership.UserName, password, cancellationToken);
            }
            else
            {
                await api.AddUserAsync(new SSMv1UserInfo { Username = membership.UserName, UserPSK = password }, cancellationToken);
            }
            credentials.Add(new(membership.UserName, method, password));
        }
        return new(credentials);
    }

    private static async Task ApplySsmDeployAsync(StorageContext db, GroupRecord group, SsmDeployData data, CancellationToken cancellationToken)
    {
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserName, cancellationToken);
        foreach (var credential in data.Credentials)
            if (memberships.TryGetValue(credential.UserName, out var membership))
            {
                membership.Method = credential.Method;
                membership.Password = credential.Password;
            }
    }

    private async Task<(OwnedResourceResult Resolution, IReadOnlyList<GroupRecord> Groups)> ResolveGroupsAsync(int userId, IReadOnlyList<string>? requestedGroups, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, []);
        GroupRecord[] owned = await db.Groups.AsNoTracking()
            .Where(x => x.OwnerUserId == userId)
            .OrderBy(x => x.Name)
            .ToArrayAsync(cancellationToken);
        if (requestedGroups is null || requestedGroups.Count == 0)
            return (OwnedResourceResult.Success, owned);
        string[] requested = [.. requestedGroups.Distinct(StringComparer.Ordinal)];
        GroupRecord[] existing = await db.Groups.AsNoTracking()
            .Where(x => requested.Contains(x.Name))
            .ToArrayAsync(cancellationToken);
        if (existing.Length != requested.Length)
            return (OwnedResourceResult.NotFound, []);
        var ownedIds = owned.Select(x => x.Id).ToHashSet();
        return existing.All(x => ownedIds.Contains(x.Id))
            ? (OwnedResourceResult.Success, requested.Select(name => existing.First(x => string.Equals(x.Name, name, StringComparison.Ordinal))).ToArray())
            : (OwnedResourceResult.Forbidden, []);
    }

    private async Task<(OwnedResourceResult Resolution, IReadOnlyList<GroupRecord> Groups)> ResolveGroupsByIdsAsync(int userId, IReadOnlyList<int>? requestedGroupIds, CancellationToken cancellationToken)
    {
        await using var db = new StorageContext(options);
        if (!await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId, cancellationToken))
            return (OwnedResourceResult.UserNotFound, []);
        if (requestedGroupIds is null || requestedGroupIds.Count == 0)
            return (OwnedResourceResult.Success, await db.Groups.AsNoTracking()
                .Where(x => x.OwnerUserId == userId)
                .OrderBy(x => x.Name)
                .ToArrayAsync(cancellationToken));

        int[] requested = [.. requestedGroupIds.Distinct()];
        GroupRecord[] existing = await db.Groups.AsNoTracking()
            .Where(x => requested.Contains(x.Id))
            .ToArrayAsync(cancellationToken);
        if (existing.Length != requested.Length)
            return (OwnedResourceResult.NotFound, []);
        return existing.All(x => x.OwnerUserId == userId)
            ? (OwnedResourceResult.Success, [.. existing.OrderBy(x => x.Name)])
            : (OwnedResourceResult.Forbidden, []);
    }

    private static OutlineApiClient CreateOutlineClient(HttpClient httpClient, GroupRecord group) =>
        new(httpClient, new OutlineApiKey(new Uri(group.OutlineApiUrl!), group.OutlineCertSha256));

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new GroupApiRequestException("", $"API request failed: {await response.Content.ReadAsStringAsync(cancellationToken)}", null);
    }

    private static string GeneratePassword(string method) => CredentialGenerator.GeneratePassword(method);

    private sealed record OutlinePullData(
        OutlineServerInfo Info,
        IReadOnlyList<OutlineAccessKey> AccessKeys,
        OutlineDataUsage? Usage);

    private sealed record OutlineDeployData(
        IReadOnlyList<OutlineKeyRecord> Keys,
        IReadOnlyList<MembershipCredential> Credentials);

    private sealed record SsmPullData(
        SSMv1ServerInfo? Info,
        IReadOnlyList<SSMv1UserInfo> Users,
        SSMv1Stats? Stats,
        DateTimeOffset CollectedAt);

    private sealed record SsmDeployData(IReadOnlyList<MembershipCredential> Credentials);

    private sealed record MembershipCredential(string UserName, string Method, string Password);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
