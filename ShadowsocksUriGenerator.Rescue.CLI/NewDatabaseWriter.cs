using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Rescue.CLI;

internal static class NewDatabaseWriter
{
    public static async Task<int> WriteAsync(string databasePath, StorageSnapshot snapshot, BotData? bot, CancellationToken cancellationToken)
    {
        try
        {
            await NewDatabase.CreateAsync(databasePath, async (store, token) => await store.SaveAsync(snapshot, bot, token), cancellationToken);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or SqliteException or DbUpdateException)
        {
            Console.Error.WriteLine($"Failed to create SQLite database: {ex.Message}");
            return 1;
        }
    }
}
