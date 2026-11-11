using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Opens the application database without silently ignoring legacy data.</summary>
public static class ApplicationDatabase
{
    public const string DefaultFileName = "data.db";
    private static readonly string[] s_legacyFiles = ["Users.json", "Nodes.json", "Settings.json", "TelegramBotConfig.json"];

    public static async Task<SnapshotStore> OpenAsync(string directory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Data directory does not exist: {root}");

        string databasePath = Path.Combine(root, DefaultFileName);
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false,
        }.ToString();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
        if (File.Exists(databasePath))
        {
            using var snapshot = await store.LoadAsync(cancellationToken);
            return store;
        }

        var legacy = s_legacyFiles.Where(name => File.Exists(Path.Combine(root, name))).ToArray();
        if (legacy.Length != 0)
            throw new InvalidOperationException($"Legacy data files found in {root}: {string.Join(", ", legacy)}. Run the rescue migrate-json command before starting the application.");

        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (new FileStream(databasePath, fileOptions)) { }
        try
        {
            await store.InitializeAsync(cancellationToken);
            return store;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Database initialization failed. The incomplete database remains at {databasePath}; inspect or remove it before retrying.", ex);
        }
    }
}
