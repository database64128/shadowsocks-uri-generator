using Microsoft.Data.Sqlite;

namespace ShadowsocksUriGenerator.Storage;

internal static class DatabaseJournal
{
    public static async Task EnableWalAsync(string connectionString, bool checkpoint, CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        var mode = await command.ExecuteScalarAsync(cancellationToken);
        if (!string.Equals(mode as string, "wal", StringComparison.OrdinalIgnoreCase))
        {
            command.CommandText = "PRAGMA journal_mode=WAL";
            mode = await command.ExecuteScalarAsync(cancellationToken);
            if (!string.Equals(mode as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SQLite refused WAL journal mode (reported {mode}).");
        }
        if (checkpoint)
        {
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.GetInt64(0) != 0 || reader.GetInt64(1) != reader.GetInt64(2))
                throw new InvalidOperationException("Could not fully checkpoint the new SQLite database before publication.");
        }
    }
}
