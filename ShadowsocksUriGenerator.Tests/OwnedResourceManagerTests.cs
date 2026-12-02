using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Tests;

public class OwnedResourceManagerTests
{
    private static readonly OwnedNodeDetails ValidDetails = new("example.com", 8388, null, null, null, null, false, ["tag"], ["psk"]);

    [Test]
    public async Task OwnersCanManageTheirResourcesAndMemberships()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        users.UserDict.Add("bob", new User { Uuid = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);

        await Assert.That(manager.CreateGroup("alice-id", "group")).IsEqualTo(OwnedResourceResult.Success);
        users.UserDict["bob"].Memberships.Add("group", new MemberInfo("method", "password"));
        await Assert.That(manager.CreateNode("alice-id", "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        var node = nodes.Groups["group"].NodeDict["node"];
        var nodeId = node.Uuid;
        await Assert.That(node.OwnerUuid).IsEqualTo("alice-id");
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { Host = "new.example.com", Port = 443, Deactivated = true })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(node.Host).IsEqualTo("new.example.com");
        await Assert.That(node.Port).IsEqualTo(443);
        await Assert.That(node.Deactivated).IsTrue();
        await Assert.That(node.Uuid).IsEqualTo(nodeId);
        await Assert.That(manager.RenameNode("alice-id", "group", "node", "renamed-node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameGroup("alice-id", "group", "renamed-group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(users.UserDict["bob"].Memberships.ContainsKey("group")).IsFalse();
        await Assert.That(users.UserDict["bob"].Memberships["renamed-group"].Password).IsEqualTo("password");
        await Assert.That(nodes.Groups["renamed-group"].NodeDict["renamed-node"].Uuid).IsEqualTo(nodeId);
        await Assert.That(manager.DeleteNode("alice-id", "renamed-group", "renamed-node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteGroup("alice-id", "renamed-group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups.Count).IsEqualTo(0);
        await Assert.That(users.UserDict["bob"].Memberships.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OwnershipAndValidationPreventCrossUserChanges()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        users.UserDict.Add("bob", new User { Uuid = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup("alice-id", "group");
        manager.CreateNode("alice-id", "group", "node", ValidDetails);
        users.UserDict["bob"].Memberships.Add("orphan", new MemberInfo("method", "password"));

        await Assert.That(manager.CreateGroup("unknown", "other")).IsEqualTo(OwnedResourceResult.UserNotFound);
        await Assert.That(manager.CreateGroup("alice-id", "orphan")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(nodes.Groups.ContainsKey("orphan")).IsFalse();
        await Assert.That(manager.CreateGroup("alice-id", "../invalid")).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.CreateGroup("alice-id", "group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.CreateNode("bob-id", "group", "new", ValidDetails)).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.UpdateNode("bob-id", "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.DeleteNode("bob-id", "group", "node")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.DeleteGroup("bob-id", "group")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { Port = 0 })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.CreateNode("alice-id", "group", "new", ValidDetails with { Host = "https://example.com" })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].Host).IsEqualTo("example.com");
        await Assert.That(nodes.Groups["group"].NodeDict.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GroupNamesAvoidStaticFileCollisions()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        users.UserDict["alice"].Memberships.Add("orphan", new MemberInfo("method", "password"));
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.CreateGroup("alice-id", "Alpha")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.CreateGroup("alice-id", "alpha")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.CreateGroup("alice-id", "ORPHAN")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameGroup("alice-id", "Alpha", "ALPHA")).IsEqualTo(OwnedResourceResult.Conflict);
        foreach (var name in new[] { "CON", "con.json", "NUL", "AUX", "COM1", "LPT9.txt", "bad.", "bad " })
            await Assert.That(manager.CreateGroup("alice-id", name)).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups.Keys).IsEquivalentTo(new[] { "Alpha" });
    }

    [Test]
    public async Task ManagedGroupsRejectOwnerNodeWrites()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup("alice-id", "group");
        manager.CreateNode("alice-id", "group", "existing", ValidDetails);
        var group = nodes.Groups["group"];
        group.OutlineApiKey = new(new Uri("https://example.com/api"), "certificate");
        await Assert.That(manager.CreateNode("alice-id", "group", "new", ValidDetails)).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.UpdateNode("alice-id", "group", "existing", ValidDetails with { Host = "other.example.com" })).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameNode("alice-id", "group", "existing", "other")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameGroup("alice-id", "group", "other")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(group.NodeDict["existing"].Host).IsEqualTo("example.com");
        group.OutlineApiKey = null;
        group.SSMv1Server = new() { BaseUri = new Uri("https://example.com/") };
        await Assert.That(manager.CreateNode("alice-id", "group", "new", ValidDetails)).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.UpdateNode("alice-id", "group", "existing", ValidDetails)).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.DeleteNode("alice-id", "group", "existing")).IsEqualTo(OwnedResourceResult.Success);
    }

    [Test]
    public async Task CanonicalOwnerAndBoundedNodeDetailsAreEnforced()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.CreateGroup("ALICE-ID", "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.CreateNode("ALICE-ID", "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups["group"].OwnerUuid).IsEqualTo("alice-id");
        await Assert.That(nodes.Groups["group"].NodeDict["node"].OwnerUuid).IsEqualTo("alice-id");
        await Assert.That(manager.CreateGroup("alice-id", "bad\u202ename")).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { Plugin = new string('a', 513) })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { PluginOptions = new string('a', 65537) })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { Tags = Enumerable.Repeat("tag", 65).ToArray() })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode("alice-id", "group", "node", ValidDetails with { IdentityPsks = [new string('a', 513)] })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].Host).IsEqualTo("example.com");
    }

    [Test]
    public async Task LegacyNamesCanStillBeManaged()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        using var nodes = new Nodes();
        nodes.Groups.Add("old.", new Group { OwnerUuid = "alice-id" });
        nodes.Groups["old."].NodeDict.Add("CON", new Node { OwnerUuid = "alice-id" });
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.UpdateNode("alice-id", "old.", "CON", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameNode("alice-id", "old.", "CON", "node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameGroup("alice-id", "old.", "new")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups["new"].NodeDict["node"].Host).IsEqualTo("example.com");
    }

    [Test]
    public async Task GroupOwnerCannotDeleteOrRenameOtherOwnersNodes()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Uuid = "alice-id" });
        users.UserDict.Add("bob", new User { Uuid = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup("alice-id", "group");
        nodes.Groups["group"].NodeDict.Add("bob-node", new Node { OwnerUuid = "bob-id", Host = "example.com", Port = 8388 });
        await Assert.That(manager.RenameGroup("alice-id", "group", "new-group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.DeleteGroup("alice-id", "group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameNode("bob-id", "group", "bob-node", "renamed")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteNode("bob-id", "group", "renamed")).IsEqualTo(OwnedResourceResult.Success);
        nodes.Groups["group"].NodeDict.Add("unowned", new Node());
        await Assert.That(manager.DeleteGroup("alice-id", "group")).IsEqualTo(OwnedResourceResult.Conflict);
        nodes.Groups["group"].NodeDict.Clear();
        nodes.Groups["group"].OutlineApiKey = new(new Uri("https://example.com/api"), "certificate");
        await Assert.That(manager.DeleteGroup("alice-id", "group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(nodes.Groups.ContainsKey("group")).IsTrue();
    }
}
