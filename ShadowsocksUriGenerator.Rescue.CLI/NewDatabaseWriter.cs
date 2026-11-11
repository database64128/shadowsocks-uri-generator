using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class NewDatabaseWriter
{
    public static async Task<int> WriteAsync(string databasePath, StorageSnapshot snapshot, BotData? bot, CancellationToken cancellationToken)
    {
        bool created = false;
        bool completed = false;
        try
        {
            var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
                fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (new FileStream(databasePath, fileOptions)) { }
            created = true;
            var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, ForeignKeys = true, Pooling = false }.ToString();
            var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options;
            var store = new SnapshotStore(options);
            await store.InitializeAsync(cancellationToken);
            await store.SaveAsync(snapshot, bot, cancellationToken);
            completed = true;
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or SqliteException or DbUpdateException)
        {
            Console.Error.WriteLine($"Failed to create SQLite database: {ex.Message}");
            return 1;
        }
        finally
        {
            if (created && !completed)
                Console.Error.WriteLine($"The incomplete database remains at {databasePath}; inspect or remove it before retrying.");
        }
    }
}
