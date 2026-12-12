using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>
/// Resolves group names to their stable numeric identities and allocates new ones.
/// </summary>
public static class GroupIds
{
    /// <summary>Finds the numeric ID of a group by its exact, case-sensitive name.</summary>
    public static Task<int?> ResolveAsync(StorageContext db, string name, CancellationToken cancellationToken = default) =>
        db.Groups.AsNoTracking()
            .Where(x => x.Name == name)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>Allocates the next group ID from the revision row. The caller owns the transaction.</summary>
    public static async Task<int> AllocateAsync(StorageContext db, CancellationToken cancellationToken = default)
    {
        var revision = await db.Revisions.SingleAsync(x => x.Id == 1, cancellationToken);
        int id = revision.NextGroupId;
        revision.NextGroupId = checked(revision.NextGroupId + 1);
        return id;
    }
}
