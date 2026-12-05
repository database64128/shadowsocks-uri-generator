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

/// <summary>
/// Applies ownership rules to a coherent users-and-nodes snapshot. Callers must authenticate
/// the supplied user ID and persist successful changes atomically with concurrency protection.
/// </summary>
public sealed class OwnedResourceManager(Users users, Nodes nodes)
{
    public OwnedResourceResult CreateGroup(int userId, string groupName, bool isPublic = false)
    {
        if (!IsValidName(groupName))
            return OwnedResourceResult.InvalidInput;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (GroupNameExists(groupName))
            return OwnedResourceResult.Conflict;
        if (nodes.AddGroup(groupName, userId) != 0)
            return OwnedResourceResult.Conflict;
        nodes.Groups[groupName].IsPublic = isPublic;
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult CreateGroup(string deliverySecret, string groupName) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? CreateGroup(id, groupName) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult RenameGroup(int userId, string groupName, string newName)
    {
        if (string.IsNullOrEmpty(groupName) || !IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (GroupNameExists(newName))
            return OwnedResourceResult.Conflict;
        if (group!.NodeDict.Values.Any(node => !SameUser(node.OwnerId, userId)))
            return OwnedResourceResult.Conflict;
        nodes.RenameGroup(groupName, newName);
        users.UpdateCredentialGroupsForAllUsers(groupName, newName);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult DeleteGroup(int userId, string groupName)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.NodeDict.Values.Any(node => !SameUser(node.OwnerId, userId)))
            return OwnedResourceResult.Conflict;
        users.RemoveAllUsersFromGroups([groupName]);
        nodes.RemoveGroup(groupName);
        group.Dispose();
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult DeleteGroup(string secret, string group) =>
        TryResolveDeliverySecret(secret, out int id) ? DeleteGroup(id, group) : OwnedResourceResult.UserNotFound;

    /// <summary>Resolves the owner-scoped target set for a pull or deploy operation.</summary>
    public OwnedResourceResult ResolveOwnedGroupNames(int userId, IReadOnlyList<string>? requestedGroups, out IReadOnlyList<string> groupNames)
    {
        groupNames = [];
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;

        if (requestedGroups is null || requestedGroups.Count == 0)
        {
            groupNames = [.. nodes.Groups.Where(entry => entry.Value.OwnerId == userId).Select(entry => entry.Key)];
            return OwnedResourceResult.Success;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var resolved = new List<string>(requestedGroups.Count);
        foreach (var groupName in requestedGroups)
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

    /// <summary>Lists members of an owned group. Public groups always list every user.</summary>
    public OwnedResourceResult GetGroupMembers(int userId, string groupName, out OwnedGroupMembers? details)
    {
        details = null;
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;

        var members = (group!.IsPublic
                ? users.UserDict.Keys
                : users.UserDict.Where(entry => entry.Value.Memberships.ContainsKey(groupName)).Select(entry => entry.Key))
            .OrderBy(name => name, StringComparer.Ordinal)
            .Select(name => GetOwnedGroupMember(name, users.UserDict[name], groupName))
            .ToArray();
        details = new OwnedGroupMembers(group.IsPublic, members);
        return OwnedResourceResult.Success;
    }

    private static OwnedGroupMember GetOwnedGroupMember(string userName, User user, string groupName)
    {
        if (!user.Memberships.TryGetValue(groupName, out var membership))
            return new(userName, false, null, null, 0UL, 0UL, 0UL);

        bool hasCredential = membership.HasCredential;
        return new(userName,
            hasCredential,
            hasCredential ? membership.Method : null,
            hasCredential ? membership.Password : null,
            membership.DataLimitInBytes,
            membership.BytesUsed,
            membership.BytesRemaining);
    }

    /// <summary>Sets or replaces a member's credential in an owned group.</summary>
    public OwnedResourceResult SetGroupMemberCredential(int userId, string groupName, string userName, string? method, string? password)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(userName) ||
            !ShadowsocksMethods.TryNormalize(method, out var normalizedMethod) ||
            !ShadowsocksMethods.IsValidPassword(password))
            return OwnedResourceResult.InvalidInput;

        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (!users.UserDict.TryGetValue(userName, out var user))
            return OwnedResourceResult.NotFound;

        if (!user.Memberships.TryGetValue(groupName, out var membership))
        {
            if (!group!.IsPublic)
                return OwnedResourceResult.NotFound;
            membership = new MemberInfo();
            user.Memberships.Add(groupName, membership);
        }

        membership.Method = normalizedMethod;
        membership.Password = password;
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult SetGroupMemberCredential(string deliverySecret, string groupName, string userName, string? method, string? password) =>
        TryResolveDeliverySecret(deliverySecret, out int id)
            ? SetGroupMemberCredential(id, groupName, userName, method, password)
            : OwnedResourceResult.UserNotFound;

    /// <summary>Clears a member's credential in an owned group without removing the membership.</summary>
    public OwnedResourceResult RemoveGroupMemberCredential(int userId, string groupName, string userName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(userName))
            return OwnedResourceResult.InvalidInput;

        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (!users.UserDict.TryGetValue(userName, out var user))
            return OwnedResourceResult.NotFound;

        if (!user.Memberships.TryGetValue(groupName, out var membership))
        {
            if (!group!.IsPublic)
                return OwnedResourceResult.NotFound;
            return OwnedResourceResult.Success;
        }

        membership.ClearCredential();
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult RemoveGroupMemberCredential(string deliverySecret, string groupName, string userName) =>
        TryResolveDeliverySecret(deliverySecret, out int id)
            ? RemoveGroupMemberCredential(id, groupName, userName)
            : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult GetGroupMembers(string deliverySecret, string groupName, out OwnedGroupMembers? details)
    {
        if (!TryResolveDeliverySecret(deliverySecret, out int userId))
        {
            details = null;
            return OwnedResourceResult.UserNotFound;
        }
        return GetGroupMembers(userId, groupName, out details);
    }

    /// <summary>Changes an owned group between public and private visibility.</summary>
    public OwnedResourceResult SetGroupVisibility(int userId, string groupName, bool isPublic)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        group!.IsPublic = isPublic;
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult SetGroupVisibility(string deliverySecret, string groupName, bool isPublic) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? SetGroupVisibility(id, groupName, isPublic) : OwnedResourceResult.UserNotFound;

    /// <summary>Adds users to an owned private group.</summary>
    public OwnedResourceResult AddGroupMembers(int userId, string groupName, IReadOnlyList<string> userNames)
    {
        if (string.IsNullOrEmpty(groupName) || userNames is null)
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.IsPublic)
            return OwnedResourceResult.Conflict;
        if (userNames.Any(name => !users.UserDict.ContainsKey(name)))
            return OwnedResourceResult.NotFound;

        foreach (var userName in userNames)
            users.UserDict[userName].Memberships.TryAdd(groupName, new MemberInfo());
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult AddGroupMembers(string deliverySecret, string groupName, IReadOnlyList<string> userNames) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? AddGroupMembers(id, groupName, userNames) : OwnedResourceResult.UserNotFound;

    /// <summary>Removes users from an owned private group.</summary>
    public OwnedResourceResult RemoveGroupMembers(int userId, string groupName, IReadOnlyList<string> userNames)
    {
        if (string.IsNullOrEmpty(groupName) || userNames is null)
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.IsPublic)
            return OwnedResourceResult.Conflict;
        if (userNames.Any(name => !users.UserDict.ContainsKey(name)))
            return OwnedResourceResult.NotFound;

        foreach (var userName in userNames)
            users.UserDict[userName].Memberships.Remove(groupName);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult RemoveGroupMembers(string deliverySecret, string groupName, IReadOnlyList<string> userNames) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? RemoveGroupMembers(id, groupName, userNames) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult CreateNode(int userId, string groupName, string nodeName, OwnedNodeDetails details)
    {
        if (string.IsNullOrEmpty(groupName) || !IsValidName(nodeName) || !IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.NodeDict.ContainsKey(nodeName))
            return OwnedResourceResult.Conflict;
        group.NodeDict.Add(nodeName, CreateNodeValue(userId, details));
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult RenameGroup(string secret, string group, string newName) =>
        TryResolveDeliverySecret(secret, out int id) ? RenameGroup(id, group, newName) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult CreateNode(string secret, string group, string node, OwnedNodeDetails details) =>
        TryResolveDeliverySecret(secret, out int id) ? CreateNode(id, group, node, details) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult UpdateNode(int userId, string groupName, string nodeName, OwnedNodeDetails details)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out var node);
        if (result != OwnedResourceResult.Success)
            return result;
        ApplyDetails(node!, details);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult UpdateNode(string secret, string group, string node, OwnedNodeDetails details) =>
        TryResolveDeliverySecret(secret, out int id) ? UpdateNode(id, group, node, details) : OwnedResourceResult.UserNotFound;

    /// <summary>Applies a partial update to an owned node.</summary>
    public OwnedResourceResult UpdateNode(int userId, string groupName, string nodeName, OwnedNodePatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out var node);
        if (result != OwnedResourceResult.Success)
            return result;
        var current = GetDetails(node!);
        var details = new OwnedNodeDetails(
            patch.Host ?? current.Host,
            patch.Port ?? current.Port,
            patch.Plugin is null ? current.Plugin : EmptyToNull(patch.Plugin),
            patch.PluginVersion is null ? current.PluginVersion : EmptyToNull(patch.PluginVersion),
            patch.PluginOptions is null ? current.PluginOptions : EmptyToNull(patch.PluginOptions),
            patch.PluginArguments is null ? current.PluginArguments : EmptyToNull(patch.PluginArguments),
            patch.Deactivated ?? current.Deactivated,
            patch.Tags ?? current.Tags,
            patch.IdentityPsks ?? current.IdentityPsks);
        if (!IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        ApplyDetails(node!, details);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult UpdateNode(string secret, string group, string node, OwnedNodePatch patch) =>
        TryResolveDeliverySecret(secret, out int id) ? UpdateNode(id, group, node, patch) : OwnedResourceResult.UserNotFound;

    /// <summary>Reads the full details of an owned node.</summary>
    public OwnedResourceResult GetNode(int userId, string groupName, string nodeName, out OwnedNodeDetails? details)
    {
        details = null;
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out var node);
        if (result != OwnedResourceResult.Success)
            return result;
        details = GetDetails(node!);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult GetNode(string deliverySecret, string groupName, string nodeName, out OwnedNodeDetails? details)
    {
        if (!TryResolveDeliverySecret(deliverySecret, out int userId))
        {
            details = null;
            return OwnedResourceResult.UserNotFound;
        }
        return GetNode(userId, groupName, nodeName, out details);
    }

    public OwnedResourceResult RenameNode(int userId, string groupName, string nodeName, string newName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out _);
        if (result != OwnedResourceResult.Success)
            return result;
        return nodes.RenameNodeInGroup(groupName, nodeName, newName) == 0 ? OwnedResourceResult.Success : OwnedResourceResult.Conflict;
    }

    public OwnedResourceResult RenameNode(string secret, string group, string node, string newName) =>
        TryResolveDeliverySecret(secret, out int id) ? RenameNode(id, group, node, newName) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult DeleteNode(int userId, string groupName, string nodeName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out _);
        if (result != OwnedResourceResult.Success)
            return result;
        nodes.RemoveNodeFromGroup(groupName, nodeName);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult DeleteNode(string secret, string group, string node) =>
        TryResolveDeliverySecret(secret, out int id) ? DeleteNode(id, group, node) : OwnedResourceResult.UserNotFound;

    /// <summary>
    /// Associates the group with an SSMv1 server or updates the existing association.
    /// A null <paramref name="baseUri"/> keeps the current base URI, which allows updating
    /// only the server method. A changed base URI points the group at the new server but keeps
    /// the server method and stored traffic statistics, so per-user accounting is not reset.
    /// Server information is refreshed by the next pull.
    /// </summary>
    public OwnedResourceResult SetSsmv1Server(int userId, string groupName, string? baseUri, string? serverMethod)
    {
        if (string.IsNullOrEmpty(groupName) || (baseUri is null && serverMethod is null))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        Uri? uri = null;
        if (baseUri is not null && !TryParseSsmv1BaseUri(baseUri, out uri))
            return OwnedResourceResult.InvalidInput;
        if (serverMethod is not null && !IsValidServerMethod(serverMethod))
            return OwnedResourceResult.InvalidInput;
        if (baseUri is not null)
        {
            if (group!.SSMv1Server is not { } current)
            {
                group.SSMv1Server = new SSMv1Server { BaseUri = uri! };
            }
            else if (current.BaseUri != uri)
            {
                // Traffic is accounted against the group, so keep the statistics when the
                // group is pointed at a different server.
                group.SSMv1Server = new SSMv1Server
                {
                    BaseUri = uri!,
                    ServerMethod = current.ServerMethod,
                    CurrentStats = current.CurrentStats,
                    HistoricalStats = current.HistoricalStats,
                };
            }
        }
        else if (group!.SSMv1Server is null)
        {
            return OwnedResourceResult.InvalidInput;
        }
        if (serverMethod is not null)
            group!.SSMv1Server!.ServerMethod = serverMethod;
        return OwnedResourceResult.Success;
    }

    /// <summary>Reads the group's SSMv1 association, if any.</summary>
    public OwnedResourceResult GetSsmv1Server(int userId, string groupName, out Ssmv1ServerDetails? details)
    {
        details = null;
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.SSMv1Server is { } server)
            details = new Ssmv1ServerDetails(server.BaseUri.ToString(), server.ServerMethod, server.ServerInfo?.Server, server.ServerInfo?.ApiVersion);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult GetSsmv1Server(string deliverySecret, string groupName, out Ssmv1ServerDetails? details)
    {
        if (!TryResolveDeliverySecret(deliverySecret, out int userId))
        {
            details = null;
            return OwnedResourceResult.UserNotFound;
        }
        return GetSsmv1Server(userId, groupName, out details);
    }

    /// <summary>Removes the group's SSMv1 association and clears its stored statistics.</summary>
    public OwnedResourceResult RemoveSsmv1Server(int userId, string groupName)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        group!.RemoveSSMv1Server(groupName, users);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult SetSsmv1Server(string deliverySecret, string groupName, string? baseUri, string? serverMethod) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? SetSsmv1Server(id, groupName, baseUri, serverMethod) : OwnedResourceResult.UserNotFound;

    public OwnedResourceResult RemoveSsmv1Server(string deliverySecret, string groupName) =>
        TryResolveDeliverySecret(deliverySecret, out int id) ? RemoveSsmv1Server(id, groupName) : OwnedResourceResult.UserNotFound;

    private OwnedResourceResult GetOwnedGroup(int userId, string groupName, out Group? group)
    {
        group = null;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (!nodes.Groups.TryGetValue(groupName, out group))
            return OwnedResourceResult.NotFound;

        return group.OwnerId == userId ? OwnedResourceResult.Success : OwnedResourceResult.Forbidden;
    }

    private OwnedResourceResult GetOwnedNode(int userId, string groupName, string nodeName, out Node? node)
    {
        node = null;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (!nodes.Groups.TryGetValue(groupName, out var group) || !group.NodeDict.TryGetValue(nodeName, out node))
            return OwnedResourceResult.NotFound;

        return node.OwnerId == userId ? OwnedResourceResult.Success : OwnedResourceResult.Forbidden;
    }

    private bool IsKnownUser(int userId) => users.TryGetUserById(userId, out _);
    private bool TryResolveDeliverySecret(string? secret, out int userId)
    {
        if (secret is not null && users.TryGetUserByDeliverySecret(secret, out var userEntry))
        {
            userId = userEntry.Value.Id;
            return true;
        }
        userId = default;
        return false;
    }
    private bool GroupNameExists(string name) => nodes.Groups.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ||
        users.UserDict.Values.Any(user => user.Memberships.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)));
    private static bool SameUser(int? left, int right) => left == right;

    private static bool IsValidName(string? name) => ResourceNames.IsValidName(name);

    private static bool TryParseSsmv1BaseUri(string value, out Uri? uri)
    {
        uri = null;
        return value.Length <= 2048 &&
            Uri.TryCreate(value, UriKind.Absolute, out uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    private static bool IsValidServerMethod(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128 && !value.Any(char.IsControl);

    private static bool IsValidDetails(OwnedNodeDetails? details) => details is not null &&
        !string.IsNullOrWhiteSpace(details.Host) && details.Host.Length <= 512 && Uri.CheckHostName(details.Host) != UriHostNameType.Unknown &&
        details.Port is > 0 and <= 65535 &&
        (details.Plugin?.Length ?? 0) <= 512 && (details.PluginVersion?.Length ?? 0) <= 512 &&
        (details.PluginOptions?.Length ?? 0) <= 65536 && (details.PluginArguments?.Length ?? 0) <= 65536 &&
        IsValidValues(details.Tags) && IsValidValues(details.IdentityPsks);

    private static bool IsValidValues(IReadOnlyList<string>? values) =>
        values is not null && values.Count <= 64 && values.All(value => value is not null && value.Length <= 512);

    private static Node CreateNodeValue(int userId, OwnedNodeDetails details)
    {
        var node = new Node { OwnerId = userId };
        ApplyDetails(node, details);
        return node;
    }

    private static OwnedNodeDetails GetDetails(Node node) =>
        new(node.Host, node.Port, node.Plugin, node.PluginVersion, node.PluginOpts, node.PluginArguments, node.Deactivated, [.. node.Tags], [.. node.IdentityPSKs], node.Uuid, node.OwnerId);

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private static void ApplyDetails(Node node, OwnedNodeDetails details)
    {
        node.Host = details.Host;
        node.Port = details.Port;
        node.Plugin = details.Plugin;
        node.PluginVersion = details.PluginVersion;
        node.PluginOpts = details.PluginOptions;
        node.PluginArguments = details.PluginArguments;
        node.Deactivated = details.Deactivated;
        node.Tags = [.. details.Tags];
        node.IdentityPSKs = [.. details.IdentityPsks];
    }
}
