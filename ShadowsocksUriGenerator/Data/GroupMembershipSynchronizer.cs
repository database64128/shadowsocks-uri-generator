namespace ShadowsocksUriGenerator.Data;

/// <summary>Keeps materialized memberships in sync with public group visibility.</summary>
public static class GroupMembershipSynchronizer
{
    /// <summary>
    /// Adds every user to every public group. Existing memberships and credentials are preserved.
    /// </summary>
    public static void EnsurePublicMemberships(Users users, Nodes nodes)
    {
        foreach (var (groupName, group) in nodes.Groups)
        {
            if (!group.IsPublic)
                continue;

            foreach (var user in users.UserDict.Values)
                user.Memberships.TryAdd(groupName, new MemberInfo());
        }
    }

    /// <summary>
    /// Infers visibility for data that predates explicit group types. A group is public
    /// when at least one user exists and every current user is already a member.
    /// </summary>
    public static void InferLegacyVisibility(Users users, Nodes nodes)
    {
        foreach (var groupEntry in nodes.Groups)
        {
            groupEntry.Value.IsPublic = users.UserDict.Count > 0 &&
                users.UserDict.Values.All(user => user.Memberships.ContainsKey(groupEntry.Key));
        }
    }
}
