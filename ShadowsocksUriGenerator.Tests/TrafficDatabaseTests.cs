using ShadowsocksUriGenerator.Storage;
using Microsoft.EntityFrameworkCore;

namespace ShadowsocksUriGenerator.Tests;

public class TrafficDatabaseTests
{
    [Test]
    public async Task SsmSamplesAccumulateAndRangeDeletionKeepsOtherDates()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-traffic-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(async db =>
            {
                db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice" });
                db.Groups.Add(new GroupRecord { Name = "alpha" });
                db.Memberships.Add(new MembershipRecord { UserName = "alice", GroupName = "alpha" });
                db.SsmTrafficSamples.AddRange(
                    Sample("alpha", new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero), 10, 100, 1, 10, 2, 3, 50, 5, 1, 5),
                    Sample("alpha", new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero), 20, 200, 2, 20, 3, 4, 150, 15, 2, 6),
                    Sample("alpha", new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero), 40, 400, 4, 40, 5, 6, 300, 30, 3, 7));
                db.Revisions.Where(x => x.Id == 1).ExecuteUpdate(setters => setters.SetProperty(x => x.NextUserId, 2));
            });

            await Assert.That(TrafficRange.TryParseDateRange("2026-01-01", "2026-01-31", out var january)).IsTrue();
            var traffic = new TrafficDatabase(store.Options);
            var januaryUsage = await traffic.GetSsmGroupAsync("alpha", january);
            await Assert.That(januaryUsage).IsNotNull();
            await Assert.That(januaryUsage!.SampleCount).IsEqualTo(2);
            await Assert.That(januaryUsage.Totals.DownlinkPackets).IsEqualTo(30UL);
            await Assert.That(januaryUsage.Totals.DownlinkBytes).IsEqualTo(300UL);
            await Assert.That(januaryUsage.Totals.UplinkPackets).IsEqualTo(3UL);
            await Assert.That(januaryUsage.Totals.UplinkBytes).IsEqualTo(30UL);
            await Assert.That(januaryUsage.Totals.TcpSessions).IsEqualTo(5UL);
            await Assert.That(januaryUsage.Totals.UdpSessions).IsEqualTo(7UL);
            await Assert.That(januaryUsage.Users.Single().Counters.TotalBytes).IsEqualTo(220UL);

            int removed = await traffic.DeleteSsmGroupRangeAsync("alpha", january);
            await Assert.That(removed).IsEqualTo(2);
            var all = await traffic.GetSsmGroupAsync("alpha", TrafficRange.All);
            await Assert.That(all!.SampleCount).IsEqualTo(1);
            await Assert.That(all.Totals.DownlinkBytes).IsEqualTo(400UL);
            await Assert.That(await store.ReadAsync(db => db.SsmUserTrafficSamples.CountAsync())).IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task RetentionDeletionRemovesOldSamplesAndUserPortions()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-retention-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(async db =>
            {
                db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice" });
                db.Groups.Add(new GroupRecord { Name = "alpha" });
                db.SsmTrafficSamples.AddRange(
                    Sample("alpha", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 1, 10, 1, 1, 1, 1, 2, 1, 1, 1),
                    Sample("alpha", new DateTimeOffset(2026, 1, 10, 0, 0, 0, TimeSpan.Zero), 1, 10, 1, 1, 1, 1, 2, 1, 1, 1),
                    Sample("alpha", new DateTimeOffset(2026, 1, 20, 0, 0, 0, TimeSpan.Zero), 1, 10, 1, 1, 1, 1, 2, 1, 1, 1));
                await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NextUserId, 2));
            });

            int removed = 0;
            await store.WriteAsync(async db =>
            {
                removed = await TrafficDatabase.DeleteSsmSamplesBeforeAsync(
                    db,
                    "alpha",
                    new DateTimeOffset(2026, 1, 15, 0, 0, 0, TimeSpan.Zero));
            });
            await Assert.That(removed).IsEqualTo(2);
            await Assert.That(await store.ReadAsync(db => db.SsmTrafficSamples.CountAsync())).IsEqualTo(1);
            await Assert.That(await store.ReadAsync(db => db.SsmUserTrafficSamples.CountAsync())).IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task VersionSixLegacySsmStatsAreMigratedToTrafficSamples()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-migrate-stats-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(async db =>
            {
                db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice" });
                db.Groups.Add(new GroupRecord { Name = "alpha" });
                await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NextUserId, 2));
            });
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(directory, ApplicationDatabase.DefaultFileName)};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE SsmStats (
                        GroupName TEXT NOT NULL,
                        Position INTEGER NOT NULL,
                        Date TEXT NOT NULL,
                        DownlinkPackets TEXT NOT NULL,
                        DownlinkBytes TEXT NOT NULL,
                        UplinkPackets TEXT NOT NULL,
                        UplinkBytes TEXT NOT NULL,
                        TcpSessions TEXT NOT NULL,
                        UdpSessions TEXT NOT NULL,
                        PRIMARY KEY (GroupName, Position)
                    );
                    CREATE TABLE SsmUserStats (
                        GroupName TEXT NOT NULL,
                        Position INTEGER NOT NULL,
                        UserName TEXT NOT NULL,
                        DownlinkPackets TEXT NOT NULL,
                        DownlinkBytes TEXT NOT NULL,
                        UplinkPackets TEXT NOT NULL,
                        UplinkBytes TEXT NOT NULL,
                        TcpSessions TEXT NOT NULL,
                        UdpSessions TEXT NOT NULL,
                        PRIMARY KEY (GroupName, Position, UserName)
                    );
                    INSERT INTO SsmStats VALUES ('alpha', -1, '2026-01-02', '10', '100', '2', '20', '3', '4');
                    INSERT INTO SsmUserStats VALUES ('alpha', -1, 'alice', '10', '100', '2', '20', '3', '4');
                    UPDATE Revisions SET SchemaVersion = 6 WHERE Id = 1;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await store.UpgradeAsync();
            var usage = await new TrafficDatabase(store.Options).GetSsmGroupAsync("alpha", TrafficRange.All);
            await Assert.That(usage!.SampleCount).IsEqualTo(1);
            await Assert.That(usage.Totals.DownlinkBytes).IsEqualTo(100UL);
            await Assert.That(usage.Users.Single().UserName).IsEqualTo("alice");
            await Assert.That(await store.ReadAsync(db => db.SsmUserTrafficSamples.CountAsync())).IsEqualTo(1);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task DatesAreInterpretedAsInclusiveUtcDays()
    {
        var start = new DateTimeOffset(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);
        await Assert.That(TrafficRange.TryParseDateRange("2026-01-01", "2026-01-02", out var range)).IsTrue();
        await Assert.That(range.From).IsEqualTo(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(range.ToExclusive).IsEqualTo(new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(start >= range.From && start < range.ToExclusive).IsTrue();
        await Assert.That(TrafficRange.TryParseDateRange("2026-01-03", "2026-01-02", out _)).IsFalse();
        await Assert.That(TrafficRange.TryParseDateRange("2026-13-01", null, out _)).IsFalse();
    }

    [Test]
    public async Task GroupAndUserNamesAreCaseSensitive()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-case-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            var groups = await new GroupDatabase(store.Options).AddAsync(["Alpha", "alpha"], null, false, null, null);
            await Assert.That(groups.Select(x => x.Result)).IsEquivalentTo([0, 0]);
            var users = await new AdminDatabase(store.Options).AddUsersAsync(["Alice", "alice"]);
            await Assert.That(users.All(x => x.Changed)).IsTrue();
            await Assert.That(await store.ReadAsync(db => db.Groups.CountAsync())).IsEqualTo(2);
            await Assert.That(await store.ReadAsync(db => db.Users.CountAsync())).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    public async Task MultipleTelegramAccountsCanLinkToOneUser()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"ss-uri-gen-telegram-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var store = await ApplicationDatabase.OpenAsync(directory);
            await store.WriteAsync(async db =>
            {
                db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "alice" });
                await db.Revisions.Where(x => x.Id == 1).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.NextUserId, 2));
            });
            var telegram = new TelegramStore(store.Options);
            await Assert.That(await telegram.LinkByUserIdAsync(1001, 1)).IsEqualTo(TelegramAssociationResult.Success);
            await Assert.That(await telegram.LinkByUserIdAsync(1002, 1)).IsEqualTo(TelegramAssociationResult.Success);
            var associations = await telegram.ListAssociationsAsync();
            await Assert.That(associations.Count(x => x.UserId == 1)).IsEqualTo(2);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SsmTrafficSampleRecord Sample(
        string group,
        DateTimeOffset collectedAt,
        ulong downlinkPackets,
        ulong downlinkBytes,
        ulong uplinkPackets,
        ulong uplinkBytes,
        ulong tcpSessions,
        ulong udpSessions,
        ulong userDownlinkBytes,
        ulong userUplinkBytes,
        ulong userDownlinkPackets,
        ulong userUplinkPackets)
    {
        var sample = new SsmTrafficSampleRecord
        {
            GroupName = group,
            CollectedAt = collectedAt,
            DownlinkPackets = downlinkPackets,
            DownlinkBytes = downlinkBytes,
            UplinkPackets = uplinkPackets,
            UplinkBytes = uplinkBytes,
            TcpSessions = tcpSessions,
            UdpSessions = udpSessions,
        };
        if (userDownlinkBytes != 0 || userUplinkBytes != 0)
        {
            sample.Users.Add(new SsmUserTrafficSampleRecord
            {
                UserName = "alice",
                UserId = 1,
                DownlinkPackets = userDownlinkPackets,
                DownlinkBytes = userDownlinkBytes,
                UplinkPackets = userUplinkPackets,
                UplinkBytes = userUplinkBytes,
                TcpSessions = 1,
                UdpSessions = 1,
            });
        }
        return sample;
    }
}
