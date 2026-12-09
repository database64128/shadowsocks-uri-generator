using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

public sealed class SettingsDatabase(DbContextOptions<StorageContext> options)
{
    public async Task<SettingsRecord> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
    }

    public async Task SetAsync(Action<SettingsRecord> update, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.Settings.SingleAsync(x => x.Id == 1, cancellationToken);
        update(settings);
        await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
