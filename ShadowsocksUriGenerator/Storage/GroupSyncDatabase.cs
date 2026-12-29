using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.Protocols;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.SSMv1;
using System.Runtime.ExceptionServices;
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

/// <summary>Describes the outcome of associating an Outline server with a group.</summary>
public enum OutlineAssociationStatus
{
    /// <summary>The Outline server was associated with the group.</summary>
    Success,

    /// <summary>The target group does not exist.</summary>
    GroupNotFound,

    /// <summary>The provided Outline API key was malformed or invalid.</summary>
    InvalidApiKey,

    /// <summary>Communication with the Outline server failed.</summary>
    RequestFailed,
}

/// <summary>Represents the outcome of an Outline server association request.</summary>
public sealed record OutlineAssociationResult(OutlineAssociationStatus Status, string? Detail = null);

/// <summary>
/// Synchronizes selected groups with their Outline or SSMv1 servers.
/// Every operation reads only the rows it needs and writes in a short transaction.
/// </summary>
public sealed class GroupSyncDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Pulls from or deploys to the specified groups owned by a user, or all groups owned by that user when none are specified.</summary>
    public async Task<OwnedGroupSyncOutcome> SyncForUserAsync(int userId, IReadOnlyList<string>? requestedGroups, bool pull, CancellationToken cancellationToken = default)
    {
        var (resolution, groups) = await ResolveGroupsAsync(userId, requestedGroups, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groups.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));
        return new(OwnedResourceResult.Success, await SyncTargetsAsync(groups, pull, cancellationToken));
    }

    /// <summary>Pulls from or deploys to the specified group IDs owned by a user, or all groups owned by that user when none are specified.</summary>
    public async Task<OwnedGroupSyncOutcome> SyncForUserByIdsAsync(int userId, IReadOnlyList<int>? requestedGroupIds, bool pull, CancellationToken cancellationToken = default)
    {
        var (resolution, groups) = await ResolveGroupsByIdsAsync(userId, requestedGroupIds, cancellationToken);
        if (resolution != OwnedResourceResult.Success)
            return new(resolution, null);
        if (groups.Count == 0)
            return new(OwnedResourceResult.Success, new GroupSyncReport([], []));
        return new(OwnedResourceResult.Success, await SyncTargetsAsync(groups, pull, cancellationToken));
    }

    /// <summary>Pulls from or deploys to every group in the database.</summary>
    public async Task<GroupSyncReport> SyncAllAsync(bool pull, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        GroupRecord[] groups = await db.Groups.AsNoTracking().OrderBy(x => x.Name).ToArrayAsync(cancellationToken);
        return await SyncTargetsAsync(groups, pull, cancellationToken);
    }

    /// <summary>Pulls from or deploys to the specified groups by name.</summary>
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

    private static readonly HttpClient s_httpClient = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };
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

    /// <summary>Associates an Outline server with a group and pulls its initial state.</summary>
    public async Task<OutlineAssociationResult> AssociateOutlineServerAsync(
        string groupName,
        string apiKey,
        bool applyDefaultUser,
        string? defaultUser,
        bool applyDataLimit,
        CancellationToken cancellationToken = default)
    {
        GroupRecord? existingGroup;
        await using (var readDb = new StorageContext(options))
            existingGroup = await readDb.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (existingGroup is null)
            return new(OutlineAssociationStatus.GroupNotFound);

        OutlineApiKey? key;
        try
        {
            key = JsonSerializer.Deserialize(apiKey, OutlineJsonSerializerContext.Default.OutlineApiKey);
        }
        catch (JsonException)
        {
            return new(OutlineAssociationStatus.InvalidApiKey, "deserialization failed.");
        }
        if (key is null)
            return new(OutlineAssociationStatus.InvalidApiKey, "deserialization returned null.");
        if (key.ApiUrl is null || !key.ApiUrl.IsAbsoluteUri || (key.ApiUrl.Scheme != Uri.UriSchemeHttp && key.ApiUrl.Scheme != Uri.UriSchemeHttps))
            return new(OutlineAssociationStatus.InvalidApiKey, "missing or invalid apiUrl.");
        if (key.CertSha256 is { Length: > 0 } cert && cert.Length != 64)
            return new(OutlineAssociationStatus.InvalidApiKey, "malformed CertSha256: length is not 64.");

        var probeGroup = new GroupRecord
        {
            Id = existingGroup.Id,
            Name = existingGroup.Name,
            PerUserDataLimitInBytes = existingGroup.PerUserDataLimitInBytes,
            OutlineApiUrl = key.ApiUrl.OriginalString,
            OutlineCertSha256 = key.CertSha256,
        };
        var httpClient = s_httpClient;
        OutlinePullData data;
        try
        {
            using var api = CreateOutlineClient(httpClient, probeGroup);
            data = await FetchOutlineAsync(probeGroup, api, cancellationToken);
            bool mutated = false;
            if (applyDefaultUser && !string.IsNullOrEmpty(defaultUser))
            {
                var adminKey = data.AccessKeys.FirstOrDefault(x => x.Id == "0");
                if (adminKey is not null && !string.Equals(adminKey.Name, defaultUser, StringComparison.Ordinal))
                {
                    using var response = await api.SetAccessKeyNameAsync("0", defaultUser, cancellationToken);
                    await EnsureSuccessAsync(probeGroup.Name, response, cancellationToken);
                    mutated = true;
                }
            }
            if (applyDataLimit)
            {
                if (probeGroup.PerUserDataLimitInBytes > 0L)
                {
                    using var response = await api.SetDataLimitAsync(probeGroup.PerUserDataLimitInBytes, cancellationToken);
                    await EnsureSuccessAsync(probeGroup.Name, response, cancellationToken);
                    mutated = true;
                }
                else if (data.Info.AccessKeyDataLimit is not null)
                {
                    using var response = await api.DeleteDataLimitAsync(cancellationToken);
                    await EnsureSuccessAsync(probeGroup.Name, response, cancellationToken);
                    mutated = true;
                }
            }
            if (mutated)
                data = await FetchOutlineAsync(probeGroup, api, cancellationToken);
        }
        catch (Exception ex) when (ex is GroupApiRequestException or HttpRequestException or JsonException)
        {
            return new(OutlineAssociationStatus.RequestFailed, ex.Message);
        }

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var group = await db.Groups.SingleOrDefaultAsync(x => x.Id == existingGroup.Id, cancellationToken);
        if (group is null)
            return new(OutlineAssociationStatus.GroupNotFound);
        group.OutlineApiUrl = key.ApiUrl.OriginalString;
        group.OutlineCertSha256 = key.CertSha256;
        await ApplyOutlinePullAsync(db, group, data, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(OutlineAssociationStatus.Success);
    }

    /// <summary>Gets the cached Outline server configuration and metadata for a group.</summary>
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
            CreatedTimestampMs = group.OutlineCreatedTimestamp ?? default,
            Version = group.OutlineVersion ?? "",
            AccessKeyDataLimit = group.OutlineAccessKeyDataLimit is long limit ? new(limit) : null,
            PortForNewAccessKeys = group.OutlinePortForNewAccessKeys,
            HostnameForAccessKeys = group.OutlineHostnameForAccessKeys ?? "",
        };
        return new(JsonSerializer.Serialize(apiKey, OutlineJsonSerializerContext.Default.OutlineApiKey), info, defaultUser);
    }

    /// <summary>Updates settings on a group's associated Outline server and refreshes the cached state.</summary>
    public async Task<OutlineServerInfo?> SetOutlineServerAsync(
        string groupName,
        string? name,
        string? hostname,
        int? port,
        bool? metrics,
        string? defaultUser,
        CancellationToken cancellationToken = default)
    {
        GroupRecord? group;
        await using (var readDb = new StorageContext(options))
            group = await readDb.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
        if (group?.OutlineApiUrl is null)
            return null;
        var httpClient = s_httpClient;
        OutlinePullData data;
        using (var api = CreateOutlineClient(httpClient, group))
        {
            if (!string.IsNullOrEmpty(name))
            {
                using var response = await api.SetServerNameAsync(name, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            if (!string.IsNullOrEmpty(hostname))
            {
                using var response = await api.SetServerHostnameAsync(hostname, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            if (port is int value)
            {
                using var response = await api.SetAccessKeysPortAsync(value, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            if (metrics is bool enabled)
            {
                using var response = await api.SetServerMetricsAsync(enabled, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            if (!string.IsNullOrEmpty(defaultUser))
            {
                using var response = await api.SetAccessKeyNameAsync("0", defaultUser, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            data = await FetchOutlineAsync(group, api, cancellationToken);
        }

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var writeGroup = await db.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, cancellationToken);
        if (writeGroup is null || !string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
            return data.Info;
        await ApplyOutlinePullAsync(db, writeGroup, data, cancellationToken);
        await BumpRevisionAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return data.Info;
    }

    /// <summary>Disassociates the Outline server from a group and optionally clears member credentials.</summary>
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
        group.OutlineCreatedTimestamp = null;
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

    /// <summary>Rotates Outline access keys and passwords for the selected groups and users.</summary>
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
            int[] targetUserIds = await db.Users.AsNoTracking()
                .Where(x => usernames.Contains(x.Name))
                .Select(x => x.Id)
                .ToArrayAsync(cancellationToken);
            targetGroups = targetUserIds.Length == 0
                ? []
                : await db.Groups
                    .Where(x => x.OutlineApiUrl != null && db.Memberships.Any(m => m.GroupId == x.Id && targetUserIds.Contains(m.UserId)))
                    .Select(x => x.Name)
                    .ToArrayAsync(cancellationToken);
        }

        Dictionary<string, string> failures = [with(StringComparer.Ordinal)];
        var httpClient = s_httpClient;
        foreach (string groupName in targetGroups.Distinct(StringComparer.Ordinal))
        {
            try
            {
                GroupRecord? group;
                MemberSnapshot[] memberships;
                Dictionary<int, long> userPerGroupLimits;
                await using (var readDb = new StorageContext(options))
                {
                    group = await readDb.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
                    if (group?.OutlineApiUrl is null)
                        continue;
                    memberships = await LoadGroupMembershipsAsync(readDb, group.Id, cancellationToken);
                    userPerGroupLimits = await LoadUserPerGroupLimitsAsync(readDb, memberships, cancellationToken);
                }

                using var api = CreateOutlineClient(httpClient, group);
                var existingKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
                var targetSet = usernames.Count == 0
                    ? null
                    : usernames.ToHashSet(StringComparer.Ordinal);
                var keysToDelete = existingKeys
                    .Where(x => x.Id != "0" && (targetSet is null || targetSet.Contains(x.Name)))
                    .ToArray();
                foreach (var key in keysToDelete)
                {
                    using var deleteResponse = await api.DeleteAccessKeyAsync(key.Id, cancellationToken);
                    await EnsureSuccessAsync(group.Name, deleteResponse, cancellationToken);
                }

                var adminKeyName = existingKeys.FirstOrDefault(x => x.Id == "0")?.Name;
                var rotatedCredentials = new List<MembershipCredential>();
                foreach (var membership in memberships)
                {
                    if (targetSet is not null && !targetSet.Contains(membership.UserName))
                        continue;
                    if (string.Equals(adminKeyName, membership.UserName, StringComparison.Ordinal))
                        continue;
                    using var response = await api.CreateAccessKeyAsync(cancellationToken);
                    await EnsureSuccessAsync(group.Name, response, cancellationToken);
                    var created = await response.Content.ReadFromJsonAsync(OutlineJsonSerializerContext.Default.OutlineAccessKey, cancellationToken)
                        ?? throw new GroupApiRequestException(group.Name, "Deserialized access key is null", null);
                    using (var nameResponse = await api.SetAccessKeyNameAsync(created.Id, membership.UserName, cancellationToken))
                        await EnsureSuccessAsync(group.Name, nameResponse, cancellationToken);
                    long limit = membership.DataLimitInBytes > 0L
                        ? membership.DataLimitInBytes
                        : userPerGroupLimits.GetValueOrDefault(membership.UserId);
                    if (limit > 0L)
                    {
                        using var limitResponse = await api.SetAccessKeyDataLimitAsync(created.Id, limit, cancellationToken);
                        await EnsureSuccessAsync(group.Name, limitResponse, cancellationToken);
                    }
                    rotatedCredentials.Add(new(membership.UserId, created.Method, created.Password));
                }

                var refreshedKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
                var keyRecords = refreshedKeys.Select((key, index) => new OutlineKeyRecord
                {
                    GroupId = group.Id,
                    Position = index,
                    Id = key.Id,
                    Name = key.Name,
                    Password = key.Password,
                    Port = key.Port,
                    Method = key.Method,
                    DataLimit = key.DataLimit?.Bytes,
                    AccessUrl = key.AccessUrl,
                }).ToArray();

                await using var groupDb = new StorageContext(options);
                await using var transaction = await groupDb.Database.BeginTransactionAsync(cancellationToken);
                var writeGroup = await groupDb.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, cancellationToken);
                if (writeGroup is null || !string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
                    continue;
                await groupDb.OutlineKeys.Where(x => x.GroupId == writeGroup.Id).ExecuteDeleteAsync(cancellationToken);
                groupDb.OutlineKeys.AddRange(keyRecords);
                var currentMemberships = await groupDb.Memberships
                    .Where(x => x.GroupId == writeGroup.Id)
                    .ToDictionaryAsync(x => x.UserId, cancellationToken);
                foreach (var credential in rotatedCredentials)
                {
                    if (currentMemberships.TryGetValue(credential.UserId, out var membership))
                    {
                        membership.Method = credential.Method;
                        membership.Password = credential.Password;
                    }
                }
                writeGroup.HasOutlineAccessKeys = true;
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

        OutlinePullData? outline = null;
        SsmPullData? ssm = null;
        Exception? outlineError = null;
        Exception? ssmError = null;

        if (outlineTask is not null && ssmTask is not null)
        {
            await Task.WhenAll(
                CaptureAsync(outlineTask, value => outline = value, error => outlineError = error),
                CaptureAsync(ssmTask, value => ssm = value, error => ssmError = error));
        }
        else if (outlineTask is not null)
        {
            outline = await outlineTask;
        }
        else if (ssmTask is not null)
        {
            ssm = await ssmTask;
        }

        if (outline is not null || ssm is not null)
        {
            await using var db = new StorageContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var writeGroup = await db.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, cancellationToken);
            if (writeGroup is not null)
            {
                bool applied = false;
                if (outline is not null && string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
                {
                    await ApplyOutlinePullAsync(db, writeGroup, outline, cancellationToken);
                    applied = true;
                }
                if (ssm is not null && string.Equals(writeGroup.SsmBaseUri, group.SsmBaseUri, StringComparison.Ordinal))
                {
                    await ApplySsmPullAsync(db, writeGroup, ssm, retentionDays, cancellationToken);
                    applied = true;
                }
                if (applied)
                {
                    await BumpRevisionAsync(db, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
            }
        }

        if (outlineError is not null && ssmError is not null)
            throw new AggregateException(outlineError, ssmError);
        if (outlineError is not null)
            ExceptionDispatchInfo.Capture(outlineError).Throw();
        if (ssmError is not null)
            ExceptionDispatchInfo.Capture(ssmError).Throw();
    }

    private async Task DeployGroupAsync(GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        MemberSnapshot[] memberships;
        Dictionary<int, long> userPerGroupLimits;
        await using (var readDb = new StorageContext(options))
        {
            memberships = await LoadGroupMembershipsAsync(readDb, group.Id, cancellationToken);
            userPerGroupLimits = await LoadUserPerGroupLimitsAsync(readDb, memberships, cancellationToken);
        }

        Task<OutlineDeployData>? outlineTask = group.OutlineApiUrl is null
            ? null
            : FetchOutlineDeployAsync(group, memberships, userPerGroupLimits, httpClient, cancellationToken);
        Task<SsmDeployData>? ssmTask = group.SsmBaseUri is null
            ? null
            : FetchSsmDeployAsync(group, memberships, cancellationToken);
        if (outlineTask is null && ssmTask is null)
            return;

        OutlineDeployData? outline = null;
        SsmDeployData? ssm = null;
        Exception? outlineError = null;
        Exception? ssmError = null;

        if (outlineTask is not null && ssmTask is not null)
        {
            await Task.WhenAll(
                CaptureAsync(outlineTask, value => outline = value, error => outlineError = error),
                CaptureAsync(ssmTask, value => ssm = value, error => ssmError = error));
        }
        else if (outlineTask is not null)
        {
            outline = await outlineTask;
        }
        else if (ssmTask is not null)
        {
            ssm = await ssmTask;
        }

        if (outline is not null || ssm is not null)
        {
            await using var db = new StorageContext(options);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var writeGroup = await db.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, cancellationToken);
            if (writeGroup is not null)
            {
                bool applied = false;
                if (outline is not null && string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
                {
                    await ApplyOutlineDeployAsync(db, writeGroup, outline, cancellationToken);
                    applied = true;
                }
                if (ssm is not null && string.Equals(writeGroup.SsmBaseUri, group.SsmBaseUri, StringComparison.Ordinal))
                {
                    await ApplySsmDeployAsync(db, writeGroup, ssm, cancellationToken);
                    applied = true;
                }
                if (applied)
                {
                    await BumpRevisionAsync(db, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
            }
        }

        if (outlineError is not null && ssmError is not null)
            throw new AggregateException(outlineError, ssmError);
        if (outlineError is not null)
            ExceptionDispatchInfo.Capture(outlineError).Throw();
        if (ssmError is not null)
            ExceptionDispatchInfo.Capture(ssmError).Throw();
    }

    private static async Task CaptureAsync<T>(Task<T> task, Action<T> onSuccess, Action<Exception> onError)
    {
        try
        {
            onSuccess(await task);
        }
        catch (Exception ex)
        {
            onError(ex);
        }
    }

    private static async Task<MemberSnapshot[]> LoadGroupMembershipsAsync(
        StorageContext db,
        int groupId,
        CancellationToken cancellationToken) =>
        await (from membership in db.Memberships.AsNoTracking()
               join user in db.Users.AsNoTracking() on membership.UserId equals user.Id
               where membership.GroupId == groupId
               orderby user.Name
               select new MemberSnapshot(membership.UserId, user.Name, membership.Method, membership.Password, membership.DataLimitInBytes))
            .ToArrayAsync(cancellationToken);

    private static async Task<Dictionary<int, long>> LoadUserPerGroupLimitsAsync(
        StorageContext db,
        MemberSnapshot[] memberships,
        CancellationToken cancellationToken)
    {
        if (memberships.Length == 0)
            return [];
        int[] ids = [.. memberships.Select(x => x.UserId).Distinct()];
        return await db.Users.AsNoTracking()
            .Where(x => ids.Contains(x.Id) && x.PerGroupDataLimitInBytes != 0L)
            .ToDictionaryAsync(x => x.Id, x => x.PerGroupDataLimitInBytes, cancellationToken);
    }

    private static async Task<OutlinePullData> FetchOutlineAsync(GroupRecord group, HttpClient httpClient, CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        return await FetchOutlineAsync(group, api, cancellationToken);
    }

    private static async Task<OutlinePullData> FetchOutlineAsync(GroupRecord group, OutlineApiClient api, CancellationToken cancellationToken)
    {
        var info = await api.GetServerInfoAsync(cancellationToken)
            ?? throw new GroupApiRequestException(group.Name, "Failed to pull server information", null);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var usage = await api.GetDataUsageAsync(cancellationToken);
        if (usage is not null && usage.BytesTransferredByUserId.Values.Any(x => x < 0L))
            throw new GroupApiRequestException(group.Name, "Outline server reported negative data usage.", null);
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
        if (data.Usage is not null)
        {
            foreach (var (keyId, bytes) in data.Usage.BytesTransferredByUserId)
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = group.Id, KeyId = keyId, Bytes = bytes });
        }

        var keyNames = data.AccessKeys
            .Select(x => x.Name)
            .Where(x => !string.IsNullOrEmpty(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var knownUsers = keyNames.Length == 0
            ? new Dictionary<string, (int Id, long PerGroupDataLimitInBytes)>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(x => keyNames.Contains(x.Name))
                .ToDictionaryAsync(x => x.Name, x => (x.Id, x.PerGroupDataLimitInBytes), StringComparer.Ordinal, cancellationToken);
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserId, cancellationToken);
        var usedRemoteNames = memberships.Values.Select(x => x.RemoteUserName).ToHashSet(StringComparer.Ordinal);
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

            if (knownUsers.TryGetValue(key.Name, out var userInfo))
            {
                if (!memberships.TryGetValue(userInfo.Id, out var membership))
                {
                    membership = MembershipRemoteNames.Create(userInfo.Id, group.Id, key.Name, usedRemoteNames);
                    db.Memberships.Add(membership);
                    memberships.Add(userInfo.Id, membership);
                }
                membership.Method = key.Method;
                membership.Password = key.Password;
                if (key.DataLimit is OutlineDataLimit limit)
                {
                    // Avoid freezing a user's default per-group limit into an explicit membership override.
                    if (membership.DataLimitInBytes != 0L || limit.Bytes != userInfo.PerGroupDataLimitInBytes)
                        membership.DataLimitInBytes = limit.Bytes;
                }
            }
        }
    }

    private static async Task<OutlineDeployData> FetchOutlineDeployAsync(
        GroupRecord group,
        MemberSnapshot[] memberships,
        IReadOnlyDictionary<int, long> userPerGroupLimits,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        var memberNames = memberships.Select(x => x.UserName).ToHashSet(StringComparer.Ordinal);

        foreach (var key in accessKeys.Where(x => x.Id != "0" && !memberNames.Contains(x.Name)))
        {
            using var deleteResponse = await api.DeleteAccessKeyAsync(key.Id, cancellationToken);
            await EnsureSuccessAsync(group.Name, deleteResponse, cancellationToken);
        }

        var resultKeys = new List<OutlineKeyRecord>(memberships.Length + 1);
        var credentials = new List<MembershipCredential>(memberships.Length);
        int position = 0;
        var adminKey = accessKeys.FirstOrDefault(x => x.Id == "0");
        bool adminKeyIncluded = false;
        foreach (var membership in memberships)
        {
            var key = accessKeys.FirstOrDefault(x => string.Equals(x.Name, membership.UserName, StringComparison.Ordinal));
            if (key is null)
            {
                using var response = await api.CreateAccessKeyAsync(cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
                key = await response.Content.ReadFromJsonAsync(OutlineJsonSerializerContext.Default.OutlineAccessKey, cancellationToken)
                    ?? throw new GroupApiRequestException(group.Name, "Deserialized access key is null", null);
                using (var nameResponse = await api.SetAccessKeyNameAsync(key.Id, membership.UserName, cancellationToken))
                    await EnsureSuccessAsync(group.Name, nameResponse, cancellationToken);
                key.Name = membership.UserName;
            }
            else if (key.Id == "0")
            {
                adminKeyIncluded = true;
            }
            long limit = membership.DataLimitInBytes > 0L
                ? membership.DataLimitInBytes
                : userPerGroupLimits.GetValueOrDefault(membership.UserId);
            if (limit > 0L)
            {
                using var limitResponse = await api.SetAccessKeyDataLimitAsync(key.Id, limit, cancellationToken);
                await EnsureSuccessAsync(group.Name, limitResponse, cancellationToken);
                key.DataLimit = new(limit);
            }
            else if (key.DataLimit is not null)
            {
                using var deleteLimitResponse = await api.DeleteAccessKeyDataLimitAsync(key.Id, cancellationToken);
                await EnsureSuccessAsync(group.Name, deleteLimitResponse, cancellationToken);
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
            credentials.Add(new(membership.UserId, key.Method, key.Password));
        }
        if (adminKey is not null && !adminKeyIncluded)
        {
            resultKeys.Insert(0, new OutlineKeyRecord
            {
                GroupId = group.Id,
                Position = 0,
                Id = adminKey.Id,
                Name = adminKey.Name,
                Password = adminKey.Password,
                Port = adminKey.Port,
                Method = adminKey.Method,
                DataLimit = adminKey.DataLimit?.Bytes,
                AccessUrl = adminKey.AccessUrl,
            });
            for (int i = 0; i < resultKeys.Count; i++)
                resultKeys[i].Position = i;
        }
        if (group.PerUserDataLimitInBytes > 0L)
        {
            using var setLimitResponse = await api.SetDataLimitAsync(group.PerUserDataLimitInBytes, cancellationToken);
            await EnsureSuccessAsync(group.Name, setLimitResponse, cancellationToken);
        }
        else
        {
            using var deleteLimitResponse = await api.DeleteDataLimitAsync(cancellationToken);
            await EnsureSuccessAsync(group.Name, deleteLimitResponse, cancellationToken);
        }
        return new(resultKeys, credentials);
    }

    private static async Task ApplyOutlineDeployAsync(StorageContext db, GroupRecord group, OutlineDeployData data, CancellationToken cancellationToken)
    {
        await db.OutlineKeys.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(cancellationToken);
        db.OutlineKeys.AddRange(data.Keys);
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserId, cancellationToken);
        foreach (var credential in data.Credentials)
            if (memberships.TryGetValue(credential.UserId, out var membership))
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
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserId, cancellationToken);
        var usedRemoteNames = memberships.Values.Select(x => x.RemoteUserName).ToHashSet(StringComparer.Ordinal);
        foreach (var user in data.Users)
        {
            if (!knownUsers.TryGetValue(user.Username, out int userId))
                continue;
            if (!memberships.TryGetValue(userId, out var membership))
            {
                membership = MembershipRemoteNames.Create(userId, group.Id, user.Username, usedRemoteNames);
                db.Memberships.Add(membership);
                memberships.Add(userId, membership);
            }
            membership.Method = !string.IsNullOrEmpty(group.SsmServerMethod)
                ? group.SsmServerMethod
                : !string.IsNullOrEmpty(membership.Method)
                    ? membership.Method
                    : ShadowsocksMethods.DefaultSsmv1ServerMethod;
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
            Users = [.. stats.Users.Select(userStats =>
            {
                int? knownUserId = knownUsers.TryGetValue(userStats.Username, out int userId) ? userId : null;
                return new SsmUserTrafficSampleRecord
                {
                    UserId = knownUserId,
                    UserName = knownUserId is null ? userStats.Username : null,
                    DownlinkPackets = userStats.DownlinkPackets,
                    DownlinkBytes = userStats.DownlinkBytes,
                    UplinkPackets = userStats.UplinkPackets,
                    UplinkBytes = userStats.UplinkBytes,
                    TcpSessions = userStats.TcpSessions,
                    UdpSessions = userStats.UdpSessions,
                };
            })],
        };
        db.SsmTrafficSamples.Add(sample);
    }

    private static async Task<SsmDeployData> FetchSsmDeployAsync(
        GroupRecord group,
        MemberSnapshot[] memberships,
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
            string method = !string.IsNullOrEmpty(membership.Method)
                ? membership.Method
                : !string.IsNullOrEmpty(group.SsmServerMethod)
                    ? group.SsmServerMethod
                    : ShadowsocksMethods.DefaultSsmv1ServerMethod;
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
            credentials.Add(new(membership.UserId, method, password));
        }
        return new(credentials);
    }

    private static async Task ApplySsmDeployAsync(StorageContext db, GroupRecord group, SsmDeployData data, CancellationToken cancellationToken)
    {
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserId, cancellationToken);
        foreach (var credential in data.Credentials)
            if (memberships.TryGetValue(credential.UserId, out var membership))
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

    private static async Task EnsureSuccessAsync(string groupName, HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
            throw new GroupApiRequestException(groupName, $"API request failed: {await response.Content.ReadAsStringAsync(cancellationToken)}", null);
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

    private sealed record MemberSnapshot(int UserId, string UserName, string Method, string Password, long DataLimitInBytes);

    private sealed record MembershipCredential(int UserId, string Method, string Password);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
