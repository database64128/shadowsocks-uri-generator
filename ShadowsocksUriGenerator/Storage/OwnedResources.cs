namespace ShadowsocksUriGenerator.Storage;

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
    Guid? Uuid = null,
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

/// <summary>Describes the groups selected for a pull or deploy operation and any failures.</summary>
public sealed record GroupSyncReport(
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> FailedGroups,
    IReadOnlyDictionary<string, string>? Errors = null,
    IReadOnlyList<int>? GroupIds = null,
    IReadOnlyList<int>? FailedGroupIds = null);
