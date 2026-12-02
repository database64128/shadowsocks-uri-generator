using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.Outline;
using ShadowsocksUriGenerator.SSMv1;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public class SnapshotStoreTests
{
    [Test]
    public async Task RoundTripsDataAndRejectsStaleSnapshots()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options;
        var store = new SnapshotStore(options);
        await store.InitializeAsync();
        using var snapshot = await store.LoadAsync();
        using var stale = await store.LoadAsync();
        snapshot.Users.UserDict.Add("alice", new User { Uuid = "user-id", BytesUsed = ulong.MaxValue, DataLimitInBytes = ulong.MaxValue });
        snapshot.Users.UserDict["alice"].Memberships.Add("alpha", new MemberInfo("method", "password") { BytesUsed = ulong.MaxValue, BytesRemaining = 17 });
        var group = new Group
        {
            OwnerUuid = "user-id",
            BytesUsed = ulong.MaxValue,
            OutlineApiKey = new(new Uri("https://example.com/api"), "cert"),
            OutlineServerInfo = new OutlineServerInfo { Name = "outline", AccessKeyDataLimit = new(ulong.MaxValue) },
            OutlineAccessKeys = [new OutlineAccessKey { Id = "1", Name = "alice", Password = "secret", DataLimit = new(ulong.MaxValue) }],
            OutlineDataUsage = new(new Dictionary<int, ulong> { [1] = ulong.MaxValue }),
            SSMv1Server = new SSMv1Server
            {
                BaseUri = new Uri("https://example.com/ssm"),
                ServerInfo = new SSMv1ServerInfo { Server = "ssm", ApiVersion = "v1" },
                CurrentStats = new() { Date = new DateOnly(2026, 1, 2), GroupStats = new() { DownlinkBytes = ulong.MaxValue }, UserStats = new() { ["alice"] = new() { UplinkBytes = ulong.MaxValue } } },
                HistoricalStats = new([new() { Date = new DateOnly(2026, 1, 1), GroupStats = new() { TcpSessions = 42 } }]),
            },
        };
        group.NodeDict.Add("node", new Node { Uuid = "node-id", Host = "example.com", Port = 8388, Tags = ["tag", "tag"], IdentityPSKs = ["one", "two"] });
        snapshot.Nodes.Groups.Add("alpha", group);
        snapshot.Settings.ApiServerBaseUrl = "https://example.com";

        await Assert.That(await store.SaveAsync(snapshot)).IsEqualTo(1);
        await Assert.That(() => store.SaveAsync(stale)).Throws<DbUpdateConcurrencyException>();
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Revision).IsEqualTo(1);
        await Assert.That(loaded.Users.UserDict["alice"].BytesUsed).IsEqualTo(ulong.MaxValue);
        await Assert.That(loaded.Users.UserDict["alice"].Memberships["alpha"].Password).IsEqualTo("password");
        await Assert.That(loaded.Users.UserDict["alice"].Memberships["alpha"].BytesRemaining).IsEqualTo(17UL);
        var loadedGroup = loaded.Nodes.Groups["alpha"];
        await Assert.That(loadedGroup.OwnerId).IsEqualTo(1);
        await Assert.That(loadedGroup.NodeDict["node"].Tags).IsEquivalentTo(new[] { "tag", "tag" });
        await Assert.That(loadedGroup.NodeDict["node"].IdentityPSKs).IsEquivalentTo(new[] { "one", "two" });
        await Assert.That(loadedGroup.OutlineApiKey!.CertSha256).IsEqualTo("cert");
        await Assert.That(loadedGroup.OutlineServerInfo!.AccessKeyDataLimit!.Bytes).IsEqualTo(ulong.MaxValue);
        await Assert.That(loadedGroup.OutlineAccessKeys![0].DataLimit!.Bytes).IsEqualTo(ulong.MaxValue);
        await Assert.That(loadedGroup.OutlineDataUsage!.BytesTransferredByUserId[1]).IsEqualTo(ulong.MaxValue);
        await Assert.That(loadedGroup.SSMv1Server!.CurrentStats.GroupStats.DownlinkBytes).IsEqualTo(ulong.MaxValue);
        await Assert.That(loadedGroup.SSMv1Server.CurrentStats.UserStats["alice"].UplinkBytes).IsEqualTo(ulong.MaxValue);
        await Assert.That(loadedGroup.SSMv1Server.HistoricalStats.Peek().GroupStats.TcpSessions).IsEqualTo(42UL);
        await Assert.That(loaded.Settings.ApiServerBaseUrl).IsEqualTo("https://example.com");
    }

    [Test]
    public async Task FailedWriteRollsBackAllRowsAndRevision()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options;
        var store = new SnapshotStore(options);
        await store.InitializeAsync();
        using var snapshot = await store.LoadAsync();
        snapshot.Users.UserDict.Add("alice", new User { Uuid = "original" });
        await store.SaveAsync(snapshot);
        using var invalid = await store.LoadAsync();
        invalid.Users.UserDict["alice"].Uuid = null!;
        invalid.Nodes.AddGroup("new-group");

        await Assert.That(() => store.SaveAsync(invalid)).Throws<DbUpdateException>();
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Revision).IsEqualTo(1);
        await Assert.That(loaded.Users.UserDict["alice"].Uuid).IsEqualTo("original");
        await Assert.That(loaded.Nodes.Groups.ContainsKey("new-group")).IsFalse();
    }

    [Test]
    public async Task RejectsUnconvertedLegacyCredentials()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using var snapshot = await store.LoadAsync();
        snapshot.Users.UserDict.Add("alice", new User { Credentials = new() { ["alpha"] = new("method", "password") } });

        await Assert.That(() => store.SaveAsync(snapshot)).Throws<InvalidDataException>();
        using var loaded = await store.LoadAsync();
        await Assert.That(loaded.Revision).IsEqualTo(0);
        await Assert.That(loaded.Users.UserDict.Count).IsEqualTo(0);
    }

    [Test]
    public async Task RejectsUnsupportedSchemaForInitializationReadingAndWriting()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options;
        var store = new SnapshotStore(options);
        await store.InitializeAsync();
        using var snapshot = await store.LoadAsync();
        await using (var context = new StorageContext(options))
        {
            await context.Revisions.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SchemaVersion, SnapshotStore.CurrentSchemaVersion + 1));
        }

        await Assert.That(() => store.InitializeAsync()).Throws<InvalidDataException>();
        await Assert.That(() => store.LoadAsync()).Throws<InvalidDataException>();
        await Assert.That(() => store.SaveAsync(snapshot)).Throws<InvalidDataException>();
        await using var check = new StorageContext(options);
        await Assert.That((await check.Revisions.SingleAsync()).Revision).IsEqualTo(0);
    }

    [Test]
    public async Task BotDataParticipatesInSnapshotConcurrency()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var store = new SnapshotStore(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        using var original = await store.LoadAsync();
        original.Users.AddUser("alice"); original.Users.AddUser("bob"); original.Users.AddUser("charlie");
        await store.SaveAsync(original, new BotData { BotToken = "token", ChatAssociations = new() { [123] = 1 } });
        using var current = await store.LoadAsync();
        using var stale = await store.LoadAsync();
        current.Bot!.ChatAssociations[456] = 2;
        await store.SaveAsync(current);
        stale.Bot!.ChatAssociations.Clear();

        await Assert.That(() => store.SaveAsync(stale)).Throws<DbUpdateConcurrencyException>();
        using var result = await store.LoadAsync();
        await Assert.That(result.Bot!.BotToken).IsEqualTo("token");
        await Assert.That(result.Bot.ChatAssociations[123]).IsEqualTo(1);
        await Assert.That(result.Bot.ChatAssociations[456]).IsEqualTo(2);
        await Assert.That(result.Revision).IsEqualTo(2);
        result.Bot.BotToken = "updated-token";
        result.Bot.ChatAssociations.Remove(123);
        result.Bot.ChatAssociations[456] = 3;
        await store.SaveAsync(result);
        using var updated = await store.LoadAsync();
        await Assert.That(updated.Bot!.BotToken).IsEqualTo("updated-token");
        await Assert.That(updated.Bot.ChatAssociations.ContainsKey(123)).IsFalse();
        await Assert.That(updated.Bot.ChatAssociations[456]).IsEqualTo(3);
    }
}
