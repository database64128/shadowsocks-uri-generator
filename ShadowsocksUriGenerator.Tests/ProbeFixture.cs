using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Provides an in-memory database with two users and a controllable clock for probe tests.</summary>
internal sealed class ProbeFixture : IAsyncDisposable
{
    public const int AliceId = 1;
    public const int BobId = 2;

    private readonly SqliteConnection _connection = new("Data Source=:memory:;Foreign Keys=True");

    public ManualClock Clock { get; } = new();
    public StorageDatabase Store { get; }
    public ProbeDatabase Probes { get; }

    private ProbeFixture()
    {
        Store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(_connection).Options);
        Probes = new ProbeDatabase(Store.Options, Clock);
    }

    public static async Task<ProbeFixture> CreateAsync()
    {
        var fixture = new ProbeFixture();
        await fixture._connection.OpenAsync();
        await fixture.Store.InitializeAsync();
        await new AdminDatabase(fixture.Store.Options).AddUsersAsync(["alice", "bob"]);
        return fixture;
    }

    public async Task<(int Id, string TokenHash)> AddProbeAsync(string owner = "alice", string name = "probe", int threshold = 3)
    {
        string hash = ManagementToken.Generate().Hash;
        var (status, id) = await Probes.CreateAsync(owner, name, threshold, hash);
        await Assert.That(status).IsEqualTo(ProbeMutationStatus.Success);
        return (id!.Value, hash);
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}
