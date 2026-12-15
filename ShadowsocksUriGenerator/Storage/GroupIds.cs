using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>
/// Resolves group names to their numeric identities.
/// </summary>
public static class GroupIds
{
    /// <summary>Finds the numeric ID of a group by its exact, case-sensitive name.</summary>
    public static Task<int?> ResolveAsync(StorageContext db, string name, CancellationToken cancellationToken = default) =>
        db.Groups.AsNoTracking()
            .Where(x => x.Name == name)
            .Select(x => (int?)x.Id)
            .SingleOrDefaultAsync(cancellationToken);
}
