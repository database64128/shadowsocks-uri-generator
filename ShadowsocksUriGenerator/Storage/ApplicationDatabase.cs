using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Opens the application database without silently ignoring legacy data.</summary>
public static class ApplicationDatabase
{
    public const string DefaultFileName = "data.db";
    private static readonly string[] s_legacyFiles = ["Users.json", "Nodes.json", "Settings.json", "TelegramBotConfig.json"];

    public static async Task<StorageDatabase> OpenAsync(string directory, CancellationToken cancellationToken = default)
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
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
        if (!File.Exists(databasePath))
        {
            var legacy = s_legacyFiles.Where(name => File.Exists(Path.Combine(root, name))).ToArray();
            if (legacy.Length != 0)
            {
                if (!File.Exists(databasePath))
                    throw new InvalidOperationException($"Legacy data files found in {root}: {string.Join(", ", legacy)}. Run the rescue migrate-json command before starting the application.");
            }
            else
            {
                try
                {
                    await NewDatabase.CreateAsync(databasePath, static (_, _) => Task.CompletedTask, cancellationToken);
                }
                catch (IOException) when (File.Exists(databasePath))
                {
                    // Another process may have completed initialization first.
                }
            }
        }
        await store.UpgradeAsync(cancellationToken);
        using var createdSession = await store.LoadAsync(cancellationToken);
        await DatabaseJournal.EnableWalAsync(connectionString, checkpoint: false, cancellationToken);
        return store;
    }
}
