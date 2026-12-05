using System.Threading;
using System.Threading.Tasks;

namespace ShadowsocksUriGenerator.Data;

/// <summary>Describes the groups selected for a pull or deploy operation and any failures.</summary>
public sealed record GroupSyncReport(
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> FailedGroups);

/// <summary>Runs pull and deploy against an already-resolved, owner-scoped set of groups.</summary>
public static class GroupSyncService
{
    public static async Task<GroupSyncReport> RunAsync(
        Nodes nodes,
        Users users,
        Settings settings,
        IReadOnlyList<string> groups,
        bool pull,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(users);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(groups);

        if (groups.Count == 0)
            return new GroupSyncReport([], []);

        try
        {
            var names = groups.ToArray();
            if (pull)
                await nodes.PullGroupsAsync(names, users, settings, cancellationToken);
            else
                await nodes.DeployGroupsAsync(names, users, settings, cancellationToken);
            return new GroupSyncReport(groups, []);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AggregateException ex)
        {
            var failed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var inner in ex.Flatten().InnerExceptions)
                if (inner is GroupApiRequestException { GroupName: { } groupName })
                    failed.Add(groupName);
            return new GroupSyncReport(groups, failed.Count == 0 ? [.. groups] : [.. groups.Where(failed.Contains)]);
        }
        catch (GroupApiRequestException ex) when (ex.GroupName is { } groupName)
        {
            return new GroupSyncReport(groups, [.. groups.Where(name => string.Equals(name, groupName, StringComparison.Ordinal))]);
        }
        catch (Exception)
        {
            return new GroupSyncReport(groups, [.. groups]);
        }
    }
}
