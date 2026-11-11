using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class SnapshotWriteTransactionTests
{
    [Test]
    public async Task FailedCallbackRollsBackAndReleasesTransaction()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();

        await Assert.That(() => store.ExecuteWriteAsync<int>((snapshot, _) =>
        {
            snapshot.Users.AddUser("discarded");
            snapshot.Nodes.AddGroup("discarded");
            throw new InvalidOperationException("failed operation");
        })).Throws<InvalidOperationException>();
        using var afterFailure = await store.LoadAsync();
        await Assert.That(afterFailure.Revision).IsEqualTo(0);
        await Assert.That(afterFailure.Users.UserDict.Count).IsEqualTo(0);
        await Assert.That(afterFailure.Nodes.Groups.Count).IsEqualTo(0);
        var result = await store.ExecuteWriteAsync((snapshot, _) =>
        {
            snapshot.Users.AddUser("saved");
            snapshot.Nodes.AddGroup("saved");
            return Task.FromResult(42);
        });
        await Assert.That(result).IsEqualTo(42);
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Revision).IsEqualTo(1);
        await Assert.That(loaded.Users.UserDict.ContainsKey("saved")).IsTrue();
        await Assert.That(loaded.Nodes.Groups.ContainsKey("saved")).IsTrue();
    }

    [Test]
    public async Task WriteTransactionExcludesOtherConnectionsBeforeCallback()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-transaction-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(directory, "data.db"),
                DefaultTimeout = 1,
                ForeignKeys = true,
                Pooling = false,
            }.ToString();
            var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connectionString).Options);
            await store.InitializeAsync();
            using var stale = await store.LoadAsync();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = store.ExecuteWriteAsync(async (snapshot, cancellationToken) =>
            {
                snapshot.Users.AddUser("first");
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
                return true;
            });
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                using var duringWrite = await Task.Run(() => store.LoadAsync());
                await Assert.That(duringWrite.Revision).IsEqualTo(0);
                await Assert.That(duringWrite.Users.UserDict.ContainsKey("first")).IsFalse();
                stale.Users.AddUser("second");
                await Assert.That(() => Task.Run(() => store.SaveAsync(stale))).Throws<SqliteException>();
            }
            finally
            {
                release.TrySetResult();
                await writer;
            }

            await Assert.That(() => store.SaveAsync(stale)).Throws<DbUpdateConcurrencyException>();
            using var loaded = await store.LoadAsync();
            await Assert.That(loaded.Users.UserDict.ContainsKey("first")).IsTrue();
            await Assert.That(loaded.Users.UserDict.ContainsKey("second")).IsFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
