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
    IReadOnlyList<string> IdentityPsks);

/// <summary>
/// Applies ownership rules to a coherent users-and-nodes snapshot. Callers must authenticate
/// the supplied user ID and persist successful changes atomically with concurrency protection.
/// </summary>
public sealed class OwnedResourceManager(Users users, Nodes nodes)
{
    public OwnedResourceResult CreateGroup(string userId, string groupName)
    {
        if (!IsValidName(groupName))
            return OwnedResourceResult.InvalidInput;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (GroupNameExists(groupName))
            return OwnedResourceResult.Conflict;
        return nodes.AddGroup(groupName, userId) == 0 ? OwnedResourceResult.Success : OwnedResourceResult.Conflict;
    }

    public OwnedResourceResult RenameGroup(string userId, string groupName, string newName)
    {
        if (string.IsNullOrEmpty(groupName) || !IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (GroupNameExists(newName))
            return OwnedResourceResult.Conflict;
        if (group!.NodeDict.Values.Any(node => !SameUser(node.OwnerUuid, userId)))
            return OwnedResourceResult.Conflict;
        nodes.RenameGroup(groupName, newName);
        users.UpdateCredentialGroupsForAllUsers(groupName, newName);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult DeleteGroup(string userId, string groupName)
    {
        if (string.IsNullOrEmpty(groupName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedGroup(userId, groupName, out var group);
        if (result != OwnedResourceResult.Success)
            return result;
        if (group!.NodeDict.Values.Any(node => !SameUser(node.OwnerUuid, userId)) || group.OutlineApiKey is not null || group.SSMv1Server is not null)
            return OwnedResourceResult.Conflict;
        users.RemoveAllUsersFromGroups([groupName]);
        nodes.RemoveGroup(groupName);
        group.Dispose();
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult CreateNode(string userId, string groupName, string nodeName, OwnedNodeDetails details)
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

    public OwnedResourceResult UpdateNode(string userId, string groupName, string nodeName, OwnedNodeDetails details)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !IsValidDetails(details))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out var node);
        if (result != OwnedResourceResult.Success)
            return result;
        ApplyDetails(node!, details);
        return OwnedResourceResult.Success;
    }

    public OwnedResourceResult RenameNode(string userId, string groupName, string nodeName, string newName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName) || !IsValidName(newName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out _);
        if (result != OwnedResourceResult.Success)
            return result;
        return nodes.RenameNodeInGroup(groupName, nodeName, newName) == 0 ? OwnedResourceResult.Success : OwnedResourceResult.Conflict;
    }

    public OwnedResourceResult DeleteNode(string userId, string groupName, string nodeName)
    {
        if (string.IsNullOrEmpty(groupName) || string.IsNullOrEmpty(nodeName))
            return OwnedResourceResult.InvalidInput;
        var result = GetOwnedNode(userId, groupName, nodeName, out _);
        if (result != OwnedResourceResult.Success)
            return result;
        nodes.RemoveNodeFromGroup(groupName, nodeName);
        return OwnedResourceResult.Success;
    }

    private OwnedResourceResult GetOwnedGroup(string userId, string groupName, out Group? group)
    {
        group = null;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (!nodes.Groups.TryGetValue(groupName, out group))
            return OwnedResourceResult.NotFound;
        return SameUser(group.OwnerUuid, userId) ? OwnedResourceResult.Success : OwnedResourceResult.Forbidden;
    }

    private OwnedResourceResult GetOwnedNode(string userId, string groupName, string nodeName, out Node? node)
    {
        node = null;
        if (!IsKnownUser(userId))
            return OwnedResourceResult.UserNotFound;
        if (!nodes.Groups.TryGetValue(groupName, out var group) || !group.NodeDict.TryGetValue(nodeName, out node))
            return OwnedResourceResult.NotFound;
        return SameUser(node.OwnerUuid, userId) ? OwnedResourceResult.Success : OwnedResourceResult.Forbidden;
    }

    private bool IsKnownUser(string userId) => !string.IsNullOrEmpty(userId) && users.UserDict.Values.Count(user => SameUser(user.Uuid, userId)) == 1;
    private bool GroupNameExists(string name) => nodes.Groups.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) ||
        users.UserDict.Values.Any(user => user.Memberships.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)));
    private static bool SameUser(string? left, string right) => left is not null && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool IsValidName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.EndsWith(' ') || name.EndsWith('.') ||
            name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".IndexOf(c) >= 0))
            return false;
        var stem = name.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'));
    }

    private static bool IsValidDetails(OwnedNodeDetails? details) => details is not null && !string.IsNullOrWhiteSpace(details.Host) && Uri.CheckHostName(details.Host) != UriHostNameType.Unknown && details.Port is > 0 and <= 65535 && details.Tags is not null && details.IdentityPsks is not null && details.Tags.All(x => x is not null) && details.IdentityPsks.All(x => x is not null);

    private static Node CreateNodeValue(string userId, OwnedNodeDetails details)
    {
        var node = new Node { OwnerUuid = userId };
        ApplyDetails(node, details);
        return node;
    }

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
