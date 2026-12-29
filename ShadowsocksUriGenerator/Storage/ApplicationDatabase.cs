using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Opens the application database without silently ignoring legacy data.</summary>
public static class ApplicationDatabase
{
    /// <summary>The default SQLite database file name.</summary>
    public const string DefaultFileName = "data.db";

    /// <summary>The configuration connection-string key under <c>ConnectionStrings</c>.</summary>
    public const string ConnectionStringName = "Storage";

    /// <summary>The default SQLite connection string when none is configured.</summary>
    public const string DefaultConnectionString = "Data Source=" + DefaultFileName;

    /// <summary>The removed legacy database-path configuration key.</summary>
    public const string LegacyDatabasePathConfigurationKey = "Storage:DatabasePath";

    private static readonly string[] s_legacyFiles = ["Users.json", "Nodes.json", "Settings.json", "TelegramBotConfig.json"];

    /// <summary>Opens the default database in the specified data directory.</summary>
    public static Task<StorageDatabase> OpenAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.GetFullPath(directory);
        return OpenAsync(Path.Combine(root, DefaultFileName), root, cancellationToken);
    }

    /// <summary>
    /// Opens the application database from a SQLite connection string, resolving relative file paths
    /// against <paramref name="contentRoot"/> and rejecting legacy configuration keys, non-file, or non-writable data sources.
    /// </summary>
    public static Task<StorageDatabase> OpenConnectionStringAsync(
        string? connectionString,
        string contentRoot,
        string? legacyDatabasePath = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        if (!string.IsNullOrWhiteSpace(legacyDatabasePath))
        {
            throw new InvalidOperationException(
                $"Legacy configuration key '{LegacyDatabasePathConfigurationKey}' (or environment variable 'Storage__DatabasePath') is no longer supported. " +
                $"Remove it and configure 'ConnectionStrings:{ConnectionStringName}' (for example, \"Data Source={legacyDatabasePath.Trim()}\") instead.");
        }

        string effective = string.IsNullOrWhiteSpace(connectionString) ? DefaultConnectionString : connectionString;

        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(effective);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidOperationException($"Invalid SQLite connection string in ConnectionStrings:{ConnectionStringName}: {ex.Message}", ex);
        }

        string rawDataSource = builder.DataSource?.Trim() ?? "";
        if (rawDataSource.Length == 0)
            throw new InvalidOperationException($"ConnectionStrings:{ConnectionStringName} must specify a non-empty SQLite file path in Data Source.");
        SqliteOpenMode openMode = builder.Mode;
        if (openMode == SqliteOpenMode.Memory || string.Equals(rawDataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"In-memory SQLite databases are not supported in ConnectionStrings:{ConnectionStringName}; specify a local database file.");
        if (openMode == SqliteOpenMode.ReadOnly)
            throw new InvalidOperationException($"Read-only SQLite databases are not supported in ConnectionStrings:{ConnectionStringName}; the database must be writable.");
        if (openMode is not (SqliteOpenMode.ReadWriteCreate or SqliteOpenMode.ReadWrite))
            throw new InvalidOperationException($"Unsupported SQLite open mode '{openMode}' in ConnectionStrings:{ConnectionStringName}.");
        if (rawDataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SQLite 'file:' URI data sources are not supported in ConnectionStrings:{ConnectionStringName}; specify a local file path.");

        string root = Path.GetFullPath(contentRoot);
        string path;
        try
        {
            path = Path.GetFullPath(rawDataSource, root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidOperationException($"Invalid database file path in ConnectionStrings:{ConnectionStringName}: {ex.Message}", ex);
        }

        bool allowCreate = openMode == SqliteOpenMode.ReadWriteCreate;
        string dataDirectory = Path.GetDirectoryName(path) ?? root;
        builder.DataSource = path;
        builder.Mode = SqliteOpenMode.ReadWrite;
        builder.ForeignKeys = true;
        return OpenCoreAsync(path, dataDirectory, builder.ToString(), allowCreate, cancellationToken);
    }

    /// <summary>Opens a database at an explicit path while checking legacy JSON in the data directory.</summary>
    public static Task<StorageDatabase> OpenAsync(string databasePath, string dataDirectory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        string path = Path.GetFullPath(databasePath);
        string root = Path.GetFullPath(dataDirectory);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
        }.ToString();
        return OpenCoreAsync(path, root, connectionString, allowCreate: true, cancellationToken);
    }

    private static async Task<StorageDatabase> OpenCoreAsync(
        string path,
        string root,
        string connectionString,
        bool allowCreate,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Data directory does not exist: {root}");
        var databaseDirectory = Path.GetDirectoryName(path);
        if (databaseDirectory is null || !Directory.Exists(databaseDirectory))
            throw new DirectoryNotFoundException($"Database directory does not exist: {databaseDirectory}");

        if (!File.Exists(path))
        {
            if (!allowCreate)
                throw new InvalidOperationException($"Database file does not exist at '{path}' and ConnectionStrings:{ConnectionStringName} specifies Mode=ReadWrite (automatic database creation is disabled).");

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
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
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
