using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.Protocols;
using ShadowsocksUriGenerator.Protocols.Shadowsocks;
using ShadowsocksUriGenerator.SSMv1;
using System.Net;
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
    private static readonly TimeSpan s_rollbackTimeout = TimeSpan.FromSeconds(10);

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
        (string RemoteName, int? PendingUserId)? resolvedDefaultUser = null;
        await using (var readDb = new StorageContext(options))
        {
            existingGroup = await readDb.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
            if (existingGroup is not null && applyDefaultUser && !string.IsNullOrEmpty(defaultUser))
                resolvedDefaultUser = await ResolveOutlineDefaultUserAsync(readDb, existingGroup.Id, defaultUser, cancellationToken);
        }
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
            if (resolvedDefaultUser is { } targetDefaultUser)
            {
                var adminKey = data.AccessKeys.FirstOrDefault(x => x.Id == "0");
                if (adminKey is not null && !string.Equals(adminKey.Name, targetDefaultUser.RemoteName, StringComparison.Ordinal))
                {
                    using var response = await api.SetAccessKeyNameAsync("0", targetDefaultUser.RemoteName, cancellationToken);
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
        await ApplyOutlinePullAsync(
            db,
            group,
            data,
            resolvedDefaultUser is { PendingUserId: int pendingId, RemoteName: var remoteName } ? (pendingId, remoteName) : null,
            cancellationToken);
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
        var keyZeroName = await db.OutlineKeys.AsNoTracking()
            .Where(x => x.GroupId == group.Id && x.Id == "0")
            .Select(x => x.Name)
            .SingleOrDefaultAsync(cancellationToken);
        var defaultUserName = await db.Memberships.AsNoTracking()
            .Where(x => x.GroupId == group.Id && x.RemoteUserName == keyZeroName)
            .Join(db.Users, membership => membership.UserId, user => user.Id, (_, user) => user.Name)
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
        return new(JsonSerializer.Serialize(apiKey, OutlineJsonSerializerContext.Default.OutlineApiKey), info, defaultUserName ?? keyZeroName);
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
        (string RemoteName, int? PendingUserId)? resolvedDefaultUser = null;
        await using (var readDb = new StorageContext(options))
        {
            group = await readDb.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == groupName, cancellationToken);
            if (group?.OutlineApiUrl is not null && !string.IsNullOrEmpty(defaultUser))
                resolvedDefaultUser = await ResolveOutlineDefaultUserAsync(readDb, group.Id, defaultUser, cancellationToken);
        }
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
            if (resolvedDefaultUser is { } targetDefaultUser)
            {
                using var response = await api.SetAccessKeyNameAsync("0", targetDefaultUser.RemoteName, cancellationToken);
                await EnsureSuccessAsync(group.Name, response, cancellationToken);
            }
            data = await FetchOutlineAsync(group, api, cancellationToken);
        }

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var writeGroup = await db.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, cancellationToken);
        if (writeGroup is null || !string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
            return data.Info;
        await ApplyOutlinePullAsync(
            db,
            writeGroup,
            data,
            resolvedDefaultUser is { PendingUserId: int pendingId, RemoteName: var remoteName } ? (pendingId, remoteName) : null,
            cancellationToken);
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

                var progress = new OutlineKeyProgress();
                Exception? rotationError = null;
                await CaptureVoidAsync(
                    RotateOutlineKeysAsync(group, memberships, userPerGroupLimits, usernames, progress, httpClient, cancellationToken),
                    error => rotationError = error);
                await SaveRemoteChangesAsync(group, progress, []);
                if (rotationError is not null)
                    ExceptionDispatchInfo.Capture(rotationError).Throw();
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
                    await ApplyOutlinePullAsync(db, writeGroup, outline, null, cancellationToken);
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

        var outlineProgress = new OutlineKeyProgress();
        List<MembershipCredential> ssmCredentials = [];
        Task? outlineTask = group.OutlineApiUrl is null
            ? null
            : FetchOutlineDeployAsync(group, memberships, userPerGroupLimits, outlineProgress, httpClient, cancellationToken);
        Task? ssmTask = group.SsmBaseUri is null
            ? null
            : FetchSsmDeployAsync(group, memberships, ssmCredentials, cancellationToken);
        if (outlineTask is null && ssmTask is null)
            return;

        Exception? outlineError = null;
        Exception? ssmError = null;

        if (outlineTask is not null && ssmTask is not null)
        {
            await Task.WhenAll(
                CaptureVoidAsync(outlineTask, error => outlineError = error),
                CaptureVoidAsync(ssmTask, error => ssmError = error));
        }
        else if (outlineTask is not null)
        {
            await CaptureVoidAsync(outlineTask, error => outlineError = error);
        }
        else if (ssmTask is not null)
        {
            await CaptureVoidAsync(ssmTask, error => ssmError = error);
        }

        await SaveRemoteChangesAsync(group, outlineProgress, ssmCredentials);

        if (outlineError is not null && ssmError is not null)
            throw new AggregateException(outlineError, ssmError);
        if (outlineError is not null)
            ExceptionDispatchInfo.Capture(outlineError).Throw();
        if (ssmError is not null)
            ExceptionDispatchInfo.Capture(ssmError).Throw();
    }

    /// <summary>
    /// Stores the remote changes that already took effect, including after a failed or canceled operation. The
    /// caller's cancellation is ignored on purpose: a password that exists only on the server would be lost.
    /// </summary>
    private async Task SaveRemoteChangesAsync(GroupRecord group, OutlineKeyProgress outline, IReadOnlyList<MembershipCredential> ssmCredentials)
    {
        if (outline.Keys is null && ssmCredentials.Count == 0)
            return;

        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var writeGroup = await db.Groups.SingleOrDefaultAsync(x => x.Id == group.Id, CancellationToken.None);
        if (writeGroup is null)
            return;
        var memberships = await db.Memberships.Where(x => x.GroupId == group.Id).ToDictionaryAsync(x => x.UserId, CancellationToken.None);
        bool applied = false;
        if (outline.Keys is { } keys && string.Equals(writeGroup.OutlineApiUrl, group.OutlineApiUrl, StringComparison.Ordinal))
        {
            await db.OutlineKeys.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync(CancellationToken.None);
            db.OutlineKeys.AddRange(ToOutlineKeyRecords(group.Id, keys));
            writeGroup.HasOutlineAccessKeys = true;
            ApplyCredentials(memberships, outline.Credentials);
            applied = true;
        }
        if (ssmCredentials.Count > 0 && string.Equals(writeGroup.SsmBaseUri, group.SsmBaseUri, StringComparison.Ordinal))
        {
            ApplyCredentials(memberships, ssmCredentials);
            applied = true;
        }
        if (!applied)
            return;
        await BumpRevisionAsync(db, CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);
    }

    private static void ApplyCredentials(Dictionary<int, MembershipRecord> memberships, IReadOnlyList<MembershipCredential> credentials)
    {
        foreach (var credential in credentials)
            if (memberships.TryGetValue(credential.UserId, out var membership))
            {
                membership.Method = credential.Method;
                membership.Password = credential.Password;
            }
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

    private static async Task CaptureVoidAsync(Task task, Action<Exception> onError)
    {
        try
        {
            await task;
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
               select new MemberSnapshot(
                   membership.UserId,
                   user.Name,
                   membership.RemoteUserName,
                   membership.Method,
                   membership.Password,
                   membership.DataLimitInBytes))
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

    private static async Task<(string RemoteName, int? PendingUserId)> ResolveOutlineDefaultUserAsync(
        StorageContext db,
        int groupId,
        string defaultUser,
        CancellationToken cancellationToken)
    {
        var user = await db.Users.AsNoTracking()
            .Where(x => x.Name == defaultUser)
            .Select(x => new { x.Id, x.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (user is null)
            return (defaultUser, null);

        var existingRemoteName = await db.Memberships.AsNoTracking()
            .Where(x => x.GroupId == groupId && x.UserId == user.Id)
            .Select(x => x.RemoteUserName)
            .SingleOrDefaultAsync(cancellationToken);
        if (existingRemoteName is not null)
            return (existingRemoteName, null);

        var usedRemoteNames = await MembershipRemoteNames.LoadGroupAsync(db, groupId, claimedKeyId: "0", cancellationToken);
        return (MembershipRemoteNames.Allocate(user.Name, user.Id, usedRemoteNames), user.Id);
    }

    private static async Task ApplyOutlinePullAsync(
        StorageContext db,
        GroupRecord group,
        OutlinePullData data,
        (int UserId, string RemoteName)? defaultUserEnrollment,
        CancellationToken cancellationToken)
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
        db.OutlineKeys.AddRange(ToOutlineKeyRecords(group.Id, data.AccessKeys));
        if (data.Usage is not null)
        {
            foreach (var (keyId, bytes) in data.Usage.BytesTransferredByUserId)
                db.OutlineUsage.Add(new OutlineUsageRecord { GroupId = group.Id, KeyId = keyId, Bytes = bytes });
        }

        var membershipsByUserId = await db.Memberships
            .Where(x => x.GroupId == group.Id)
            .ToDictionaryAsync(x => x.UserId, cancellationToken);
        var membershipsByRemoteName = membershipsByUserId.Values
            .ToDictionary(x => x.RemoteUserName, StringComparer.Ordinal);
        var usedRemoteNames = membershipsByRemoteName.Keys.ToHashSet(StringComparer.Ordinal);

        // Enroll the default user only when the server confirms that key "0" now carries the allocated name.
        if (defaultUserEnrollment is { } pending
            && data.AccessKeys.Any(x => x.Id == "0" && string.Equals(x.Name, pending.RemoteName, StringComparison.Ordinal))
            && !membershipsByUserId.ContainsKey(pending.UserId)
            && !membershipsByRemoteName.ContainsKey(pending.RemoteName)
            && await db.Users.AsNoTracking().AnyAsync(x => x.Id == pending.UserId, cancellationToken))
        {
            var enrolled = MembershipRemoteNames.Create(pending.UserId, group.Id, pending.RemoteName, usedRemoteNames);
            db.Memberships.Add(enrolled);
            membershipsByUserId.Add(pending.UserId, enrolled);
            membershipsByRemoteName.Add(enrolled.RemoteUserName, enrolled);
        }

        var unmatchedKeyNames = data.AccessKeys
            .Select(x => x.Name)
            .Where(x => !string.IsNullOrEmpty(x) && !membershipsByRemoteName.ContainsKey(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var candidateUsersByName = unmatchedKeyNames.Length == 0
            ? new Dictionary<string, (int Id, long PerGroupDataLimitInBytes)>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(x => unmatchedKeyNames.Contains(x.Name))
                .ToDictionaryAsync(x => x.Name, x => (x.Id, x.PerGroupDataLimitInBytes), StringComparer.Ordinal, cancellationToken);

        int[] existingMemberUserIds = [.. membershipsByUserId.Keys];
        var memberPerGroupLimits = existingMemberUserIds.Length == 0
            ? new Dictionary<int, long>()
            : await db.Users.AsNoTracking()
                .Where(x => existingMemberUserIds.Contains(x.Id) && x.PerGroupDataLimitInBytes != 0L)
                .ToDictionaryAsync(x => x.Id, x => x.PerGroupDataLimitInBytes, cancellationToken);

        foreach (var key in data.AccessKeys)
        {
            if (string.IsNullOrEmpty(key.Name))
                continue;

            MembershipRecord? targetMembership = null;
            long userPerGroupLimit = 0L;
            if (membershipsByRemoteName.TryGetValue(key.Name, out var existingMembership))
            {
                targetMembership = existingMembership;
                userPerGroupLimit = memberPerGroupLimits.GetValueOrDefault(existingMembership.UserId);
            }
            else if (candidateUsersByName.TryGetValue(key.Name, out var userInfo)
                && !membershipsByUserId.ContainsKey(userInfo.Id))
            {
                targetMembership = MembershipRemoteNames.Create(userInfo.Id, group.Id, key.Name, usedRemoteNames);
                db.Memberships.Add(targetMembership);
                membershipsByUserId.Add(userInfo.Id, targetMembership);
                membershipsByRemoteName.Add(targetMembership.RemoteUserName, targetMembership);
                if (userInfo.PerGroupDataLimitInBytes != 0L)
                    memberPerGroupLimits[userInfo.Id] = userInfo.PerGroupDataLimitInBytes;
                userPerGroupLimit = userInfo.PerGroupDataLimitInBytes;
            }

            if (targetMembership is not null)
            {
                targetMembership.Method = key.Method;
                targetMembership.Password = key.Password;
                if (key.DataLimit is OutlineDataLimit limit)
                {
                    // Avoid freezing a user's default per-group limit into an explicit membership override.
                    if (targetMembership.DataLimitInBytes != 0L || limit.Bytes != userPerGroupLimit)
                        targetMembership.DataLimitInBytes = limit.Bytes;
                }
            }
        }
    }

    private static async Task FetchOutlineDeployAsync(
        GroupRecord group,
        MemberSnapshot[] memberships,
        IReadOnlyDictionary<int, long> userPerGroupLimits,
        OutlineKeyProgress progress,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var accessKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        progress.Keys = [.. accessKeys];

        var accessKeysByName = accessKeys.ToLookup(x => x.Name, StringComparer.Ordinal);
        var memberKeys = new Dictionary<int, OutlineAccessKey>(memberships.Length);
        foreach (var membership in memberships)
            if (SelectMemberKey(accessKeysByName[membership.RemoteUserName], membership.Password) is { } memberKey)
                memberKeys.Add(membership.UserId, memberKey);

        var retainedKeyIds = memberKeys.Values.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in accessKeys.Where(x => x.Id != "0" && !retainedKeyIds.Contains(x.Id)))
            await DeleteAccessKeyAsync(api, group, key.Id, progress.Keys, cancellationToken);

        foreach (var membership in memberships)
        {
            long limit = GetKeyDataLimit(membership, userPerGroupLimits);
            if (memberKeys.TryGetValue(membership.UserId, out var key))
                await ApplyKeyDataLimitAsync(api, group, key, limit, cancellationToken);
            else
                key = await CreateMemberKeyAsync(api, group, membership.RemoteUserName, limit, progress.Keys, cancellationToken);
            progress.Credentials.Add(new(membership.UserId, key.Method, key.Password));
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
    }

    private static async Task RotateOutlineKeysAsync(
        GroupRecord group,
        MemberSnapshot[] memberships,
        IReadOnlyDictionary<int, long> userPerGroupLimits,
        IReadOnlyList<string> usernames,
        OutlineKeyProgress progress,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        using var api = CreateOutlineClient(httpClient, group);
        var existingKeys = (await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys ?? [];
        progress.Keys = [.. existingKeys];
        if (usernames.Count == 0)
        {
            var remoteNames = memberships.Select(x => x.RemoteUserName).ToHashSet(StringComparer.Ordinal);
            foreach (var orphanKey in existingKeys.Where(x => x.Id != "0" && !remoteNames.Contains(x.Name)))
                await DeleteAccessKeyAsync(api, group, orphanKey.Id, progress.Keys, cancellationToken);
        }

        var targetSet = usernames.ToHashSet(StringComparer.Ordinal);
        var adminKeyName = existingKeys.FirstOrDefault(x => x.Id == "0")?.Name;
        foreach (var membership in memberships)
        {
            if (usernames.Count > 0 && !targetSet.Contains(membership.UserName))
                continue;
            if (string.Equals(adminKeyName, membership.RemoteUserName, StringComparison.Ordinal))
                continue;

            long limit = GetKeyDataLimit(membership, userPerGroupLimits);
            var created = await CreateMemberKeyAsync(api, group, membership.RemoteUserName, limit, progress.Keys, cancellationToken);
            progress.Credentials.Add(new(membership.UserId, created.Method, created.Password));
            foreach (var previousKey in existingKeys.Where(x => string.Equals(x.Name, membership.RemoteUserName, StringComparison.Ordinal)))
                await DeleteAccessKeyAsync(api, group, previousKey.Id, progress.Keys, cancellationToken);
        }

        if ((await api.GetAccessKeysAsync(cancellationToken))?.AccessKeys is { } refreshedKeys)
            progress.Keys = [.. refreshedKeys];
    }

    /// <summary>
    /// Picks the key a member keeps when several carry the same name. The key whose password the member already uses
    /// wins, so a leftover duplicate never replaces a freshly rotated key. Otherwise key "0" is preferred, because a
    /// deploy cannot delete it.
    /// </summary>
    private static OutlineAccessKey? SelectMemberKey(IEnumerable<OutlineAccessKey> candidates, string password) =>
        candidates.OrderByDescending(x => string.Equals(x.Password, password, StringComparison.Ordinal))
            .ThenByDescending(x => x.Id == "0")
            .FirstOrDefault();

    private static long GetKeyDataLimit(MemberSnapshot membership, IReadOnlyDictionary<int, long> userPerGroupLimits) =>
        membership.DataLimitInBytes > 0L
            ? membership.DataLimitInBytes
            : userPerGroupLimits.GetValueOrDefault(membership.UserId);

    /// <summary>
    /// Creates, names, and limits an access key, and adds it to <paramref name="serverKeys"/> only when every step
    /// succeeded. Otherwise the key is deleted again, and stays listed only if the server did not confirm that.
    /// </summary>
    private static async Task<OutlineAccessKey> CreateMemberKeyAsync(
        OutlineApiClient api,
        GroupRecord group,
        string name,
        long dataLimitInBytes,
        List<OutlineAccessKey> serverKeys,
        CancellationToken cancellationToken)
    {
        using var response = await api.CreateAccessKeyAsync(cancellationToken);
        await EnsureSuccessAsync(group.Name, response, cancellationToken);
        var key = await response.Content.ReadFromJsonAsync(OutlineJsonSerializerContext.Default.OutlineAccessKey, cancellationToken)
            ?? throw new GroupApiRequestException(group.Name, "Deserialized access key is null", null);
        try
        {
            using (var nameResponse = await api.SetAccessKeyNameAsync(key.Id, name, cancellationToken))
                await EnsureSuccessAsync(group.Name, nameResponse, cancellationToken);
            key.Name = name;
            await ApplyKeyDataLimitAsync(api, group, key, dataLimitInBytes, cancellationToken);
        }
        catch
        {
            if (!await TryRollBackAccessKeyAsync(api, key.Id))
                serverKeys.Add(key);
            throw;
        }
        serverKeys.Add(key);
        return key;
    }

    private static async Task ApplyKeyDataLimitAsync(
        OutlineApiClient api,
        GroupRecord group,
        OutlineAccessKey key,
        long dataLimitInBytes,
        CancellationToken cancellationToken)
    {
        if (dataLimitInBytes > 0L)
        {
            using var response = await api.SetAccessKeyDataLimitAsync(key.Id, dataLimitInBytes, cancellationToken);
            await EnsureSuccessAsync(group.Name, response, cancellationToken);
            key.DataLimit = new(dataLimitInBytes);
        }
        else if (key.DataLimit is not null)
        {
            using var response = await api.DeleteAccessKeyDataLimitAsync(key.Id, cancellationToken);
            await EnsureSuccessAsync(group.Name, response, cancellationToken);
            key.DataLimit = null;
        }
    }

    private static async Task DeleteAccessKeyAsync(
        OutlineApiClient api,
        GroupRecord group,
        string keyId,
        List<OutlineAccessKey> serverKeys,
        CancellationToken cancellationToken)
    {
        using var response = await api.DeleteAccessKeyAsync(keyId, cancellationToken);
        await EnsureSuccessAsync(group.Name, response, cancellationToken);
        serverKeys.RemoveAll(x => x.Id == keyId);
    }

    /// <summary>Deletes a half-configured key even when the caller canceled, and returns whether the server confirmed it.</summary>
    private static async Task<bool> TryRollBackAccessKeyAsync(OutlineApiClient api, string keyId)
    {
        using var timeout = new CancellationTokenSource(s_rollbackTimeout);
        try
        {
            using var response = await api.DeleteAccessKeyAsync(keyId, timeout.Token);
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return false;
        }
    }

    private static OutlineKeyRecord[] ToOutlineKeyRecords(int groupId, IReadOnlyList<OutlineAccessKey> keys) =>
        [.. keys.Select((key, index) => new OutlineKeyRecord
        {
            GroupId = groupId,
            Position = index,
            Id = key.Id,
            Name = key.Name,
            Password = key.Password,
            Port = key.Port,
            Method = key.Method,
            DataLimit = key.DataLimit?.Bytes,
            AccessUrl = key.AccessUrl,
        })];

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

        var membershipsByUserId = await db.Memberships
            .Where(x => x.GroupId == group.Id)
            .ToDictionaryAsync(x => x.UserId, cancellationToken);
        var membershipsByRemoteName = membershipsByUserId.Values
            .ToDictionary(x => x.RemoteUserName, StringComparer.Ordinal);
        var usedRemoteNames = membershipsByRemoteName.Keys.ToHashSet(StringComparer.Ordinal);

        var unmatchedServerNames = data.Users.Select(x => x.Username)
            .Where(x => !string.IsNullOrEmpty(x) && !membershipsByRemoteName.ContainsKey(x))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var candidateUsersByName = unmatchedServerNames.Length == 0
            ? new Dictionary<string, int>(StringComparer.Ordinal)
            : await db.Users.AsNoTracking()
                .Where(x => unmatchedServerNames.Contains(x.Name))
                .ToDictionaryAsync(x => x.Name, x => x.Id, StringComparer.Ordinal, cancellationToken);

        foreach (var remoteUser in data.Users)
        {
            if (string.IsNullOrEmpty(remoteUser.Username))
                continue;
            if (!membershipsByRemoteName.TryGetValue(remoteUser.Username, out var membership))
            {
                if (!candidateUsersByName.TryGetValue(remoteUser.Username, out int userId)
                    || membershipsByUserId.ContainsKey(userId))
                    continue;
                membership = MembershipRemoteNames.Create(userId, group.Id, remoteUser.Username, usedRemoteNames);
                db.Memberships.Add(membership);
                membershipsByUserId.Add(userId, membership);
                membershipsByRemoteName.Add(membership.RemoteUserName, membership);
            }
            membership.Method = !string.IsNullOrEmpty(group.SsmServerMethod)
                ? group.SsmServerMethod
                : !string.IsNullOrEmpty(membership.Method)
                    ? membership.Method
                    : ShadowsocksMethods.DefaultSsmv1ServerMethod;
            membership.Password = remoteUser.UserPSK;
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
                // A name that only appears in the stats may belong to a removed member, so it stays unlinked
                // even when an unrelated local user has the same name.
                int? memberUserId = membershipsByRemoteName.GetValueOrDefault(userStats.Username)?.UserId;
                return new SsmUserTrafficSampleRecord
                {
                    UserId = memberUserId,
                    UserName = memberUserId is null ? userStats.Username : null,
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

    private static async Task FetchSsmDeployAsync(
        GroupRecord group,
        MemberSnapshot[] memberships,
        List<MembershipCredential> credentials,
        CancellationToken cancellationToken)
    {
        var api = CreateSsmClient(group);
        var serverUsers = (await api.ListUsersAsync(cancellationToken))?.Users ?? [];
        var remoteNames = memberships.Select(x => x.RemoteUserName).ToHashSet(StringComparer.Ordinal);
        foreach (var serverUser in serverUsers.Where(x => !remoteNames.Contains(x.Username)))
            await api.DeleteUserAsync(serverUser.Username, cancellationToken);

        var serverPasswordByName = serverUsers.ToDictionary(x => x.Username, x => x.UserPSK, StringComparer.Ordinal);
        foreach (var membership in memberships)
        {
            string method = !string.IsNullOrEmpty(membership.Method)
                ? membership.Method
                : !string.IsNullOrEmpty(group.SsmServerMethod)
                    ? group.SsmServerMethod
                    : ShadowsocksMethods.DefaultSsmv1ServerMethod;
            string password = string.IsNullOrEmpty(membership.Password) ? GeneratePassword(method) : membership.Password;
            if (serverPasswordByName.TryGetValue(membership.RemoteUserName, out string? serverPassword))
            {
                if (serverPassword != password)
                    await api.UpdateUserAsync(membership.RemoteUserName, password, cancellationToken);
            }
            else
            {
                await api.AddUserAsync(new SSMv1UserInfo { Username = membership.RemoteUserName, UserPSK = password }, cancellationToken);
            }
            credentials.Add(new(membership.UserId, method, password));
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

    /// <summary>Tracks what an Outline deploy or rotation has confirmed on the server so far.</summary>
    private sealed class OutlineKeyProgress
    {
        /// <summary>Gets or sets the keys on the server, or <see langword="null"/> until they have been listed.</summary>
        public List<OutlineAccessKey>? Keys { get; set; }

        /// <summary>Gets the credentials of members whose key is completely set up.</summary>
        public List<MembershipCredential> Credentials { get; } = [];
    }

    private sealed record SsmPullData(
        SSMv1ServerInfo? Info,
        IReadOnlyList<SSMv1UserInfo> Users,
        SSMv1Stats? Stats,
        DateTimeOffset CollectedAt);

    private sealed record MemberSnapshot(int UserId, string UserName, string RemoteUserName, string Method, string Password, long DataLimitInBytes);

    private sealed record MembershipCredential(int UserId, string Method, string Password);

    private static Task<int> BumpRevisionAsync(StorageContext db, CancellationToken cancellationToken) =>
        db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
}
