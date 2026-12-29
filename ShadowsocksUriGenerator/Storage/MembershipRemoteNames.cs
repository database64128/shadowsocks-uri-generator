using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Utils;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Allocates immutable per-group remote user identifiers and loads the names that are already taken.</summary>
public static class MembershipRemoteNames
{
    /// <summary>
    /// Allocates a unique remote user identifier for a group membership, recording the allocated
    /// name in <paramref name="usedRemoteNames"/>. Uses <paramref name="userName"/> unchanged when it is
    /// free, and otherwise appends a deterministic suffix within <see cref="ResourceNames.MaxLength"/>.
    /// </summary>
    public static string Allocate(string userName, int userId, ISet<string> usedRemoteNames)
    {
        ArgumentException.ThrowIfNullOrEmpty(userName);

        if (usedRemoteNames.Add(userName))
            return userName;

        for (int attempt = 1; ; attempt++)
        {
            string suffix = attempt == 1 ? $"-{userId}" : $"-{userId}-{attempt}";
            int prefixLength = Math.Min(userName.Length, ResourceNames.MaxLength - suffix.Length);
            if (char.IsHighSurrogate(userName[prefixLength - 1]))
                prefixLength--;
            string candidate = string.Concat(userName.AsSpan(0, prefixLength), suffix);
            if (usedRemoteNames.Add(candidate))
                return candidate;
        }
    }

    /// <summary>Creates a <see cref="MembershipRecord"/> with an allocated unique <see cref="MembershipRecord.RemoteUserName"/>.</summary>
    public static MembershipRecord Create(
        int userId,
        int groupId,
        string userName,
        ISet<string> usedRemoteNames,
        string method = "",
        string password = "",
        long dataLimitInBytes = 0L) =>
        new()
        {
            UserId = userId,
            GroupId = groupId,
            RemoteUserName = Allocate(userName, userId, usedRemoteNames),
            Method = method,
            Password = password,
            DataLimitInBytes = dataLimitInBytes,
        };

    /// <summary>
    /// Loads the remote names a local enrollment in the group must avoid. Cached Outline key names count as
    /// taken, so a new member never inherits the password and usage of a key left behind by someone else.
    /// </summary>
    internal static Task<HashSet<string>> LoadGroupAsync(
        StorageContext db,
        int groupId,
        CancellationToken cancellationToken = default) =>
        LoadGroupAsync(db, groupId, null, cancellationToken);

    /// <summary>
    /// Loads the remote names to avoid when the Outline key <paramref name="claimedKeyId"/> is being assigned to the
    /// new member. That key's own cached name stays available.
    /// </summary>
    internal static Task<HashSet<string>> LoadGroupAsync(
        StorageContext db,
        int groupId,
        string? claimedKeyId,
        CancellationToken cancellationToken) =>
        db.Memberships.Where(x => x.GroupId == groupId).Select(x => x.RemoteUserName)
            .Union(db.OutlineKeys.Where(x => x.GroupId == groupId && x.Id != claimedKeyId).Select(x => x.Name))
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken);

    /// <summary>Loads the remote names a local enrollment must avoid in each of the given groups.</summary>
    internal static async Task<Dictionary<int, HashSet<string>>> LoadGroupsAsync(
        StorageContext db,
        IReadOnlyCollection<int> groupIds,
        CancellationToken cancellationToken = default)
    {
        var result = groupIds.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (int[] chunk in groupIds.Chunk(500))
        {
            var rows = await db.Memberships.Where(x => chunk.Contains(x.GroupId)).Select(x => new { x.GroupId, Name = x.RemoteUserName })
                .Union(db.OutlineKeys.Where(x => chunk.Contains(x.GroupId)).Select(x => new { x.GroupId, x.Name }))
                .ToArrayAsync(cancellationToken);
            foreach (var row in rows)
                result[row.GroupId].Add(row.Name);
        }
        return result;
    }

    /// <summary>
    /// Returns whether a self-service name is reserved: it is another user's remote name, or the name of a cached
    /// Outline key that is not the user's own. Pass <see langword="null"/> for a user who is still registering.
    /// </summary>
    internal static async Task<bool> IsReservedAsync(
        StorageContext db,
        string name,
        int? userId,
        CancellationToken cancellationToken = default) =>
        await db.Memberships.AnyAsync(x => x.RemoteUserName == name && x.UserId != userId, cancellationToken)
        || await db.OutlineKeys.AnyAsync(
            key => key.Name == name
                && !db.Memberships.Any(x => x.GroupId == key.GroupId && x.RemoteUserName == name && x.UserId == userId),
            cancellationToken);
}
