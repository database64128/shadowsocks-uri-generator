namespace ShadowsocksUriGenerator.Data;

public enum OwnedResourceResult
{
    Success,
    InvalidInput,
    UserNotFound,
    NotFound,
    Forbidden,
    Conflict,
}

public sealed record OwnedNodeDetails(
    string Host,
    int Port,
    string? Plugin,
    string? PluginVersion,
    string? PluginOptions,
    string? PluginArguments,
    bool Deactivated,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> IdentityPsks,
    string? Uuid = null,
    int? OwnerId = null);

/// <summary>Describes a partial node update. Null keeps the current value; an empty string or list clears it.</summary>
public sealed record OwnedNodePatch(
    string? Host = null,
    int? Port = null,
    string? Plugin = null,
    string? PluginVersion = null,
    string? PluginOptions = null,
    string? PluginArguments = null,
    bool? Deactivated = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? IdentityPsks = null);

public sealed record Ssmv1ServerDetails(string BaseUri, string ServerMethod, string? Server, string? ApiVersion);

/// <summary>A group member visible to the group owner.</summary>
public sealed record OwnedGroupMember(
    string UserName,
    bool HasCredential,
    string? Method,
    string? Password,
    ulong DataLimitInBytes,
    ulong BytesUsed,
    ulong BytesRemaining);

/// <summary>Group membership details for an owner.</summary>
public sealed record OwnedGroupMembers(bool IsPublic, IReadOnlyList<OwnedGroupMember> Members);

/// <summary>Result of resolving and running an owner-scoped pull or deploy operation.</summary>
public sealed record OwnedGroupSyncOutcome(OwnedResourceResult Resolution, GroupSyncReport? Report);

/// <summary>Resolves the owner-scoped target set for a snapshot-based pull or deploy operation.</summary>
public static class OwnedGroupResolver
{
    public static OwnedResourceResult Resolve(
        Users users,
        Nodes nodes,
        int userId,
        IReadOnlyList<string>? requestedGroups,
        out IReadOnlyList<string> groupNames)
    {
        groupNames = [];
        if (!users.TryGetUserById(userId, out _))
            return OwnedResourceResult.UserNotFound;

        if (requestedGroups is null || requestedGroups.Count == 0)
        {
            groupNames = [.. nodes.Groups.Where(entry => entry.Value.OwnerId == userId).Select(entry => entry.Key)];
            return OwnedResourceResult.Success;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<string>(requestedGroups.Count);
        foreach (string groupName in requestedGroups)
        {
            if (!nodes.Groups.TryGetValue(groupName, out var group))
                return OwnedResourceResult.NotFound;
            if (group.OwnerId != userId)
                return OwnedResourceResult.Forbidden;
            if (seen.Add(groupName))
                resolved.Add(groupName);
        }
        groupNames = resolved;
        return OwnedResourceResult.Success;
    }
}
