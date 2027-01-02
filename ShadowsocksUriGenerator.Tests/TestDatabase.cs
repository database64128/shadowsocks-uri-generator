using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Clears SQLite connection pools before removing temporary test directories.</summary>
internal static class TestDirectory
{
    public static void Delete(string path, bool recursive = false)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(path))
            Directory.Delete(path, recursive);
    }
}

/// <summary>Small direct-EF inspection helpers for integration tests.</summary>
internal static class TestDatabase
{
    // Database fixtures that rewind a fresh database also need the pre-v15 node keys.
    public const string CreateLegacyNodeTablesSql = """
        CREATE TABLE "Nodes" (
            "GroupId" INTEGER NOT NULL,
            "Name" TEXT NOT NULL,
            "Uuid" TEXT NOT NULL,
            "Host" TEXT NOT NULL,
            "Port" INTEGER NOT NULL,
            "Plugin" TEXT NULL,
            "PluginVersion" TEXT NULL,
            "PluginOpts" TEXT NULL,
            "PluginArguments" TEXT NULL,
            "Deactivated" INTEGER NOT NULL,
            "OwnerUserId" INTEGER NULL,
            CONSTRAINT "PK_Nodes" PRIMARY KEY ("GroupId", "Name"),
            CONSTRAINT "FK_Nodes_Groups_GroupId" FOREIGN KEY ("GroupId") REFERENCES "Groups" ("Id") ON DELETE CASCADE,
            CONSTRAINT "FK_Nodes_Users_OwnerUserId" FOREIGN KEY ("OwnerUserId") REFERENCES "Users" ("Id") ON DELETE SET NULL
        );
        CREATE INDEX "IX_Nodes_Uuid" ON "Nodes" ("Uuid");
        CREATE INDEX "IX_Nodes_OwnerUserId" ON "Nodes" ("OwnerUserId");
        CREATE TABLE "NodeValues" (
            "GroupId" INTEGER NOT NULL,
            "NodeName" TEXT NOT NULL,
            "IsIdentityPsk" INTEGER NOT NULL,
            "Position" INTEGER NOT NULL,
            "Value" TEXT NOT NULL,
            CONSTRAINT "PK_NodeValues" PRIMARY KEY ("GroupId", "NodeName", "IsIdentityPsk", "Position"),
            CONSTRAINT "FK_NodeValues_Nodes_GroupId_NodeName" FOREIGN KEY ("GroupId", "NodeName") REFERENCES "Nodes" ("GroupId", "Name") ON DELETE CASCADE
        );
        """;

    public const string DropRuleTablesSql = "DROP TABLE TagRuleConditions; DROP TABLE TagRules; ";

    public const string DropProbeTablesSql = DropRuleTablesSql + "DROP TABLE ProbeResults; DROP TABLE ProbeNodeStates; DROP TABLE ProbeRuns; DROP TABLE Probes; ";

    public const string RecreateV14NodesSql = DropProbeTablesSql + "DROP TABLE NodeValues; DROP TABLE Nodes; " + CreateLegacyNodeTablesSql;

    public static Task<StorageDatabase> OpenAsync(string directory, CancellationToken cancellationToken = default) =>
        ApplicationDatabase.OpenAsync(Path.Combine(directory, ApplicationDatabase.DefaultFileName), cancellationToken);

    public static async Task<string[]> ReadSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_schema ORDER BY type, name";
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<string>();
        while (await reader.ReadAsync())
        {
            string? sql = reader.IsDBNull(3) ? null : reader.GetString(3);
            // SQLite inserts ADD COLUMN on the same line as the preceding column.
            if (reader.GetString(1) == "Nodes")
                sql = sql?.Replace($",{Environment.NewLine}    \"TcpFastOpen\"", ", \"TcpFastOpen\"");
            entries.Add($"{reader.GetString(0)}:{reader.GetString(1)}:{reader.GetString(2)}:{sql}");
        }
        return [.. entries];
    }

    public static async Task<TResult> ReadAsync<TResult>(this StorageDatabase store, Func<StorageContext, Task<TResult>> read, CancellationToken _ = default)
    {
        await using var db = new StorageContext(store.Options);
        return await read(db);
    }

    public static async Task WriteAsync(this StorageDatabase store, Func<StorageContext, Task> write, CancellationToken cancellationToken = default)
    {
        await using var db = new StorageContext(store.Options);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await write(db);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public static Task ExecuteAsync(this StorageDatabase store, Func<StorageContext, Task<int>> execute, CancellationToken cancellationToken = default) =>
        store.WriteAsync(async db => { await execute(db); }, cancellationToken);

    public static Task<SettingsRecord> GetSettingsAsync(this StorageDatabase store, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Settings.AsNoTracking().SingleAsync(x => x.Id == 1, cancellationToken), cancellationToken);

    public static Task<UserRecord?> FindUserAsync(this StorageDatabase store, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken), cancellationToken);

    public static Task<MembershipRecord?> FindMembershipAsync(this StorageDatabase store, string userName, string groupName, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => (from membership in db.Memberships.AsNoTracking()
                               join u in db.Users.AsNoTracking() on membership.UserId equals u.Id
                               join g in db.Groups.AsNoTracking() on membership.GroupId equals g.Id
                               where u.Name == userName && g.Name == groupName
                               select membership).SingleOrDefaultAsync(cancellationToken), cancellationToken);

    public static Task<GroupRecord?> FindGroupAsync(this StorageDatabase store, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Groups.AsNoTracking().SingleOrDefaultAsync(x => x.Name == name, cancellationToken), cancellationToken);

    public static Task<NodeRecord?> FindNodeAsync(this StorageDatabase store, string groupName, string name, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => (from node in db.Nodes.AsNoTracking()
                               join g in db.Groups.AsNoTracking() on node.GroupId equals g.Id
                               where g.Name == groupName && node.Name == name
                               select node).SingleOrDefaultAsync(cancellationToken), cancellationToken);

    public static Task<long> GetRevisionAsync(this StorageDatabase store, CancellationToken cancellationToken = default) =>
        store.ReadAsync(db => db.Revisions.AsNoTracking().Where(x => x.Id == 1).Select(x => x.Revision).SingleAsync(cancellationToken), cancellationToken);
}

internal sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
{
    public T CurrentValue => currentValue;
    public T Get(string? name) => currentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
