using Microsoft.Data.Sqlite;
using ShadowsocksUriGenerator.Storage;

namespace ShadowsocksUriGenerator.Tests;

public sealed class NodeIdentityTests
{
    private static readonly OwnedNodeDetails Details = new("node.example", 8388, null, null, null, null, false, ["tag"], ["a", "b"]);

    private static async Task<StorageDatabase> CreateAsync(SqliteConnection connection)
    {
        await connection.OpenAsync();
        var store = new StorageDatabase(new DbContextOptionsBuilder<StorageContext>().UseSqlite(connection).Options);
        await store.InitializeAsync();
        await store.WriteAsync(db =>
        {
            db.Users.Add(new UserRecord { Id = 1, Name = "alice", DeliverySecret = "secret" });
            db.Groups.Add(new GroupRecord { Id = 1, Name = "group", OwnerUserId = 1 });
            return Task.CompletedTask;
        });
        return store;
    }

    [Test]
    public async Task RenamesKeepBothIdsAndValuesButRecreationStartsFresh()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var owned = new OwnedResourceDatabase(store.Options);
        var nodes = new NodeDatabase(store.Options);
        var (result, uuid) = await owned.CreateNodeAsync(1, 1, "one", Details);
        await Assert.That(result).IsEqualTo(OwnedResourceResult.Success);
        var original = (await store.FindNodeAsync("group", "one"))!;
        await Assert.That(original.Id).IsGreaterThan(0);
        await Assert.That(original.Uuid).IsEqualTo(uuid!.Value);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid.Value, Details with { Port = 8390 })).IsEqualTo(OwnedResourceResult.Success);

        await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER NoRewrite BEFORE UPDATE ON NodeValues BEGIN SELECT RAISE(ABORT, 'child update'); END;
            CREATE TRIGGER NoDelete BEFORE DELETE ON NodeValues BEGIN SELECT RAISE(ABORT, 'child delete'); END;
            """));
        await Assert.That((await nodes.RenameAsync("group", "one", "two")).Status).IsEqualTo(NodeMutationStatus.Success);
        await Assert.That(await owned.RenameNodeAsync(1, "group", "two", "three")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.RenameNodeAsync(1, uuid.Value, "four")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await owned.RenameGroupAsync(1, 1, "renamed")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await new GroupDatabase(store.Options).RenameAsync("renamed", "final")).IsEqualTo(GroupRenameStatus.Success);
        var renamed = (await store.FindNodeAsync("final", "four"))!;
        await Assert.That(renamed.Id).IsEqualTo(original.Id);
        await Assert.That(renamed.Uuid).IsEqualTo(original.Uuid);
        await Assert.That(renamed.EndpointVersion).IsEqualTo(1L);
        var listed = (await owned.ListNodesAsync(1)).Single();
        await Assert.That(listed.Details.Uuid).IsEqualTo(uuid);
        await Assert.That(listed.Details.IdentityPsks.SequenceEqual(["a", "b"])).IsTrue();
        await Assert.That(listed.Details.Tags.Single()).IsEqualTo("tag");
        await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER NoRewrite; DROP TRIGGER NoDelete;"));

        await Assert.That(await owned.DeleteNodeAsync(1, uuid.Value)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(await store.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(0);
        await Assert.That((await nodes.AddAsync("final", "four", "node.example", 8390, null, null, null, null, "alice", [], [])).Status)
            .IsEqualTo(NodeMutationStatus.Success);
        var recreated = (await store.FindNodeAsync("final", "four"))!;
        // An INTEGER PRIMARY KEY may reuse the deleted row ID. The UUID distinguishes the new node.
        await Assert.That(recreated.Uuid).IsNotEqualTo(original.Uuid);
        await Assert.That(recreated.EndpointVersion).IsEqualTo(0L);
        await Assert.That(await owned.UpdateNodeAsync(1, original.Uuid, Details)).IsEqualTo(OwnedResourceResult.NotFound);
        await Assert.That(await store.ReadAsync(db => db.NodeValues.CountAsync())).IsEqualTo(0);
    }

    [Test]
    public async Task OwnerUpdatesCountActualEndpointChangesOnceAcrossUuidNameAndPatchPaths()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var owned = new OwnedResourceDatabase(store.Options);
        var (_, uuid) = await owned.CreateNodeAsync(1, 1, "node", Details);

        async Task CheckVersion(long version)
        {
            var node = (await store.FindNodeAsync("group", "node"))!;
            await Assert.That(node.Uuid).IsEqualTo(uuid!.Value);
            await Assert.That(node.EndpointVersion).IsEqualTo(version);
        }

        async Task Patch(OwnedNodePatch patch, long version)
        {
            await Assert.That(await owned.UpdateNodeAsync(1, "group", "node", patch)).IsEqualTo(OwnedResourceResult.Success);
            await CheckVersion(version);
        }

        await CheckVersion(0);
        await Patch(new(Tags: ["new"], IdentityPsks: ["a", "b"]), 0);
        await Patch(new(Host: "new.example"), 1);
        await Patch(new(Port: 8390), 2);
        await Patch(new(Plugin: "plugin"), 3);
        await Patch(new(PluginVersion: "1"), 4);
        await Patch(new(PluginOptions: "opt"), 5);
        await Patch(new(PluginArguments: "arg"), 6);
        await Patch(new(PluginArguments: "arg", Deactivated: false), 6);
        await Patch(new(Deactivated: true), 7);
        await Patch(new(Deactivated: true), 7);
        await Patch(new(Deactivated: false), 8);
        await Patch(new(IdentityPsks: ["b", "a"]), 9);
        await Patch(new(IdentityPsks: ["b", "a"]), 9);
        await Patch(new(IdentityPsks: []), 10);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid!.Value, Details)).IsEqualTo(OwnedResourceResult.Success);
        await CheckVersion(11);
        await Assert.That(await owned.UpdateNodeAsync(1, uuid.Value, Details with { Tags = [] })).IsEqualTo(OwnedResourceResult.Success);
        await CheckVersion(11);
        await Assert.That(await owned.UpdateNodeAsync(1, "group", "node", Details with { Port = 9000 })).IsEqualTo(OwnedResourceResult.Success);
        await CheckVersion(12);
        var current = (await owned.GetNodeAsync(1, "group", "node"))!.Details;
        await Assert.That(current.IdentityPsks.SequenceEqual(["a", "b"])).IsTrue();
        await Assert.That(current.Tags.Single()).IsEqualTo("tag");
    }

    [Test]
    public async Task NullAndEmptyPluginFieldsRoundTripWithoutAdvancingEndpointVersion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var owned = new OwnedResourceDatabase(store.Options);
        var (_, uuid) = await owned.CreateNodeAsync(1, 1, "node", Details);

        async Task Update(OwnedNodeDetails details, long version)
        {
            await Assert.That(await owned.UpdateNodeAsync(1, uuid!.Value, details)).IsEqualTo(OwnedResourceResult.Success);
            await Assert.That((await store.FindNodeAsync("group", "node"))!.EndpointVersion).IsEqualTo(version);
            var current = (await owned.ListNodesAsync(1)).Single().Details;
            await Assert.That(current.Plugin).IsEqualTo(details.Plugin);
            await Assert.That(current.PluginVersion).IsEqualTo(details.PluginVersion);
            await Assert.That(current.PluginOptions).IsEqualTo(details.PluginOptions);
            await Assert.That(current.PluginArguments).IsEqualTo(details.PluginArguments);
        }

        await Update(Details with { Plugin = "", PluginVersion = "", PluginOptions = "", PluginArguments = "" }, 0);
        await Update(Details, 0);
        await Update(Details with { Plugin = "plugin" }, 1);
    }

    [Test]
    public async Task EndpointVersionOverflowRollsBackBothTrackedAndBulkUpdates()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var owned = new OwnedResourceDatabase(store.Options);
        var (_, uuid) = await owned.CreateNodeAsync(1, 1, "node", Details);
        await store.ExecuteAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE Nodes SET EndpointVersion = 9223372036854775807"));

        await Assert.That(() => owned.UpdateNodeAsync(1, uuid!.Value, Details with { Port = 9000 })).Throws<OverflowException>();
        var nodes = new NodeDatabase(store.Options);
        await Assert.That(() => nodes.SetActiveAsync("group", [], true, false)).Throws<SqliteException>();
        var unchanged = (await store.FindNodeAsync("group", "node"))!;
        await Assert.That(unchanged.Port).IsEqualTo(Details.Port);
        await Assert.That(unchanged.Deactivated).IsFalse();
        await Assert.That(unchanged.EndpointVersion).IsEqualTo(long.MaxValue);
    }

    [Test]
    public async Task CliEditsAndBulkActivationOnlyAdvanceChangedNodes()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        using var store = await CreateAsync(connection);
        var nodes = new NodeDatabase(store.Options);
        foreach (string name in new[] { "one", "two" })
            await nodes.AddAsync("group", name, "node.example", 8388, null, null, null, null, null, ["old"], ["psk"]);

        async Task CheckVersions(long one, long two)
        {
            await Assert.That((await store.FindNodeAsync("group", "one"))!.EndpointVersion).IsEqualTo(one);
            await Assert.That((await store.FindNodeAsync("group", "two"))!.EndpointVersion).IsEqualTo(two);
        }

        async Task Edit(long expected, string? host = null, int port = 0, string? plugin = null,
            string? version = null, string? options = null, string? arguments = null, bool unset = false,
            string[]? psks = null, bool clear = false)
        {
            var edit = await nodes.EditAsync("group", "one", host, port, plugin, version, options, arguments,
                unset, "alice", false, false, ["tag"], ["old"], psks ?? [], clear);
            await Assert.That(edit.Status).IsEqualTo(NodeMutationStatus.Success);
            await CheckVersions(expected, 0);
        }

        await Edit(0, host: "node.example", port: 8388, psks: ["psk"]);
        await Edit(1, host: "new.example", port: 8390);
        await Edit(2, plugin: "p");
        await Edit(3, version: "v");
        await Edit(4, options: "opts");
        await Edit(5, arguments: "args");
        await Edit(6, unset: true);
        await Edit(6, unset: true);
        await Edit(7, psks: ["changed"]);
        await Edit(8, clear: true);
        await Edit(8, clear: true);
        await nodes.SetOwnerAsync([], true, [], true, null, true);
        await nodes.EditTagsAsync([], true, [], true, true, ["new"], []);
        await CheckVersions(8, 0);
        await nodes.SetActiveAsync("group", ["one"], false, false);
        await CheckVersions(9, 0);
        await nodes.SetActiveAsync("group", [], true, false);
        await CheckVersions(9, 1);
        await nodes.SetActiveAsync("group", [], true, true);
        await nodes.SetActiveAsync("group", [], true, true);
        await CheckVersions(10, 2);
        await nodes.RemoveAsync("group", ["two"]);
        await Assert.That(await store.ReadAsync(db => db.NodeValues.Select(x => x.Value).SingleAsync())).IsEqualTo("new");
    }
}
