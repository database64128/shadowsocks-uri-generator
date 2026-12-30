using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Provides a database with two users and a controllable clock for probe tests.</summary>
internal sealed class ProbeFixture : IAsyncDisposable
{
    public const int AliceId = 1;
    public const int BobId = 2;

    private readonly SqliteConnection? _connection;

    public ManualClock Clock { get; } = new();
    public StorageDatabase Store { get; }
    public ProbeDatabase Probes { get; }
    public ProbeRunDatabase Runs { get; }
    public ProbeConnectivityDatabase Connectivity { get; }
    public NodeDatabase Nodes { get; }
    public GroupDatabase Groups { get; }
    public ManagementActor Alice { get; } = new(AliceId, ManagementToken.Generate().Hash);
    public ManagementActor Bob { get; } = new(BobId, ManagementToken.Generate().Hash);

    private ProbeFixture(string? path)
    {
        var builder = new DbContextOptionsBuilder<StorageContext>();
        if (path is null)
            builder.UseSqlite(_connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True"));
        else
            builder.UseSqlite($"Data Source={path};Foreign Keys=True");
        Store = new StorageDatabase(builder.Options);
        Probes = new ProbeDatabase(Store.Options, Clock);
        Runs = new ProbeRunDatabase(Store.Options, Clock);
        Connectivity = new ProbeConnectivityDatabase(Store.Options);
        Nodes = new NodeDatabase(Store.Options);
        Groups = new GroupDatabase(Store.Options);
    }

    /// <summary>Uses a private in-memory database unless a file path is given, which allows concurrent connections.</summary>
    public static async Task<ProbeFixture> CreateAsync(string? path = null)
    {
        var fixture = new ProbeFixture(path);
        if (fixture._connection is not null)
            await fixture._connection.OpenAsync();
        await fixture.Store.InitializeAsync();
        if (path is not null)
            await fixture.Store.ReadAsync(db => db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL"));
        await new AdminDatabase(fixture.Store.Options).AddUsersAsync(["alice", "bob"]);
        var tokens = new ManagementTokenStore(fixture.Store.Options);
        await tokens.CreateAsync("alice", "fixture", fixture.Alice.TokenHash);
        await tokens.CreateAsync("bob", "fixture", fixture.Bob.TokenHash);
        return fixture;
    }

    public async Task<(int Id, string TokenHash)> AddProbeAsync(string owner = "alice", string name = "probe", int threshold = 3)
    {
        string hash = ManagementToken.Generate().Hash;
        var (status, id) = await Probes.CreateAsync(owner, name, threshold, hash);
        await Assert.That(status).IsEqualTo(ProbeMutationStatus.Success);
        return (id!.Value, hash);
    }

    /// <summary>Adds a private group in which alice has a credential.</summary>
    public async Task<int> AddGroupAsync(string name = "alpha", string? owner = null, bool isPublic = false)
    {
        await Groups.AddAsync([name], owner, isPublic, null, null);
        await SetCredentialAsync("alice", group: name);
        return (await Store.FindGroupAsync(name))!.Id;
    }

    public Task SetCredentialAsync(string user, string method = "aes-256-gcm", string password = "pw", string group = "alpha") =>
        Groups.SetCredentialAsync(group, method, password, [user], allUsers: false, generate: false, overwrite: true);

    public async Task<Guid> AddNodeAsync(string name = "node", string host = "192.0.2.1", string group = "alpha", string? plugin = null, string? owner = null, params string[] psks)
    {
        await Nodes.AddAsync(group, name, host, 8388, plugin, null, null, null, owner, [], psks);
        return (await Store.FindNodeAsync(group, name))!.Uuid;
    }

    public async Task<ProbeRunStart> StartRunAsync(string tokenHash, string name = "probe")
    {
        Clock.Now += TimeSpan.FromMinutes(1);
        var run = await Runs.StartAsync(tokenHash, name, ipv4: true, ipv6: true);
        await Assert.That(run.Status).IsEqualTo(ProbeRunStatus.Success);
        return run;
    }

    public static ProbeReport Report(ProbeTarget target, ProbeOutcome tcp, ProbeOutcome udp) => new(
        target.NodeUuid, target.EndpointVersion, target.CredentialHash,
        tcp, tcp == ProbeOutcome.Success ? 0 : null, udp, udp == ProbeOutcome.Success ? 7 : null);

    /// <summary>Completes a run with the same outcome for every target and returns the number of discarded entries.</summary>
    public async Task<int> ReportAsync(string tokenHash, ProbeRunStart run, ProbeOutcome tcp, ProbeOutcome udp)
    {
        var (status, discarded) = await Runs.CompleteAsync(tokenHash, run.RunId, [.. run.Targets!.Select(x => Report(x, tcp, udp))]);
        await Assert.That(status).IsEqualTo(ProbeRunStatus.Success);
        return discarded;
    }

    public async Task ProbeAsync(string tokenHash, ProbeOutcome tcp, ProbeOutcome udp) =>
        await Assert.That(await ReportAsync(tokenHash, await StartRunAsync(tokenHash), tcp, udp)).IsEqualTo(0);

    /// <summary>Gets what the only probe currently knows about the only node, as seen by the administrator.</summary>
    public async Task<ProbeConnectivity> GetConnectivityAsync() =>
        (await Connectivity.GetAllAsync([]))!.Single().Probes.Single();

    /// <summary>Issues a management token for a user.</summary>
    public async Task<ManagementActor> SignInAsync(string user)
    {
        string hash = ManagementToken.Generate().Hash;
        await new ManagementTokenStore(Store.Options).CreateAsync(user, "sign-in", hash);
        return new((await Store.FindUserAsync(user))!.Id, hash);
    }

    public ValueTask DisposeAsync() => _connection?.DisposeAsync() ?? ValueTask.CompletedTask;
}

internal sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}
