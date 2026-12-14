using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Opens the application database without silently ignoring legacy data.</summary>
public static class ApplicationDatabase
{
    /// <summary>The default SQLite database file name.</summary>
    public const string DefaultFileName = "data.db";
    private static readonly string[] s_legacyFiles = ["Users.json", "Nodes.json", "Settings.json", "TelegramBotConfig.json"];

    /// <summary>Opens the default database in the specified data directory.</summary>
    public static Task<StorageDatabase> OpenAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.GetFullPath(directory);
        return OpenAsync(Path.Combine(root, DefaultFileName), root, cancellationToken);
    }

    /// <summary>Opens a database at an explicit path while checking legacy JSON in the data directory.</summary>
    public static async Task<StorageDatabase> OpenAsync(string databasePath, string dataDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        string path = Path.GetFullPath(databasePath);
        string root = Path.GetFullPath(dataDirectory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Data directory does not exist: {root}");
        var databaseDirectory = Path.GetDirectoryName(path);
        if (databaseDirectory is null || !Directory.Exists(databaseDirectory))
            throw new DirectoryNotFoundException($"Database directory does not exist: {databaseDirectory}");

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
        }.ToString();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
        if (!File.Exists(path))
        {
            var legacy = s_legacyFiles.Where(name => File.Exists(Path.Combine(root, name))).ToArray();
            if (legacy.Length != 0)
                throw new InvalidOperationException($"Legacy data files found in {root}: {string.Join(", ", legacy)}. Run the rescue migrate-json command before starting the application.");
            else
            {
                try
                {
                    await NewDatabase.CreateAsync(path, static (_, _) => Task.CompletedTask, cancellationToken);
                }
                catch (IOException) when (File.Exists(path))
                {
                    // Another process may have completed initialization first.
                }
            }
        }
        try
        {
            await store.UpgradeAsync(cancellationToken);
            await DatabaseJournal.EnableWalAsync(connectionString, checkpoint: false, cancellationToken);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            throw;
        }
        return store;
    }
}
