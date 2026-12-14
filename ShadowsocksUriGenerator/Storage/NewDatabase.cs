using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Creates a complete database before publishing it at its final path.</summary>
public static class NewDatabase
{
    /// <summary>Creates, initializes, populates, and atomically publishes a new SQLite database at the specified path.</summary>
    public static async Task CreateAsync(string databasePath, Func<StorageDatabase, CancellationToken, Task> populate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(populate);
        var destination = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(destination)!;
        var temporary = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.tmp");
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (new FileStream(temporary, fileOptions)) { }
        try
        {
            var connectionString = new SqliteConnectionStringBuilder { DataSource = temporary, Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true }.ToString();
            var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
            await store.InitializeAsync(cancellationToken);
            await populate(store, cancellationToken);
            await DatabaseJournal.EnableWalAsync(connectionString, checkpoint: true, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // Closing the pooled handle is required before publishing the staged file.
            SqliteConnection.ClearAllPools();
            File.Move(temporary, destination);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(temporary);
        }
    }
}
