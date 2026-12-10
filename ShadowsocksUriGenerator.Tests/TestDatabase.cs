using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Small direct-EF inspection helpers for integration tests.</summary>
internal static class TestDatabase
{
    public static async Task<TResult> ReadAsync<TResult>(this StorageDatabase store, Func<StorageContext, Task<TResult>> read, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(store.Options);
        return await read(db);
    }

    public static async Task WriteAsync(this StorageDatabase store, Func<StorageContext, Task> write, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await write(db);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static Task ExecuteAsync(this StorageDatabase store, Func<StorageContext, Task<int>> execute, CancellationToken cancellationToken = default) =>
        store.WriteAsync(async db => { await execute(db); }, cancellationToken);

    public static Task<SettingsRecord> GetSettingsAsync(this StorageDatabase store, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken), cancellationToken);

    public static Task<UserRecord?> FindUserAsync(this StorageDatabase store, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken), cancellationToken);

    public static Task<MembershipRecord?> FindMembershipAsync(this StorageDatabase store, string userName, string groupName, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.UserName == userName && x.GroupName == groupName, cancellationToken), cancellationToken);

    public static Task<GroupRecord?> FindGroupAsync(this StorageDatabase store, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken), cancellationToken);

    public static Task<NodeRecord?> FindNodeAsync(this StorageDatabase store, string groupName, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Nodes.AsNoTracking().SingleOrDefaultAsync(x => x.GroupName == groupName && x.Name == name, cancellationToken), cancellationToken);

    public static Task<long> GetRevisionAsync(this StorageDatabase store, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Revisions.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Revision).SingleAsync(cancellationToken), cancellationToken);
}
