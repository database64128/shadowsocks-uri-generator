using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.OnlineConfig;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Reads and updates singleton application settings in SQLite.</summary>
public sealed class SettingsDatabase(DbContextOptions<StorageContext> options)
{
    /// <summary>Gets the current application settings record.</summary>
    public async Task<SettingsRecord> GetAsync(CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        return await db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken);
    }

    /// <summary>Applies an update to the application settings record and bumps the storage revision.</summary>
    public async Task SetAsync(Action<SettingsRecord> update, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var settings = await db.Settings.SingleAsync(x => x.Id == 1, cancellationToken);
        update(settings);
        if (settings.ApiRequestConcurrency <= 0)
            throw new InvalidOperationException("API request concurrency must be greater than zero.");
        settings.ApiServerBaseUrl = OOCv1ApiToken.NormalizeBaseUrl(settings.ApiServerBaseUrl);
        await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(
            setters => setters.SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
