using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Tests;

public class OwnedResourceManagerTests
{
    private static readonly OwnedNodeDetails ValidDetails = new("example.com", 8388, null, null, null, null, false, ["tag"], ["psk"]);

    [Test]
    public async Task OwnersCanManageTheirResourcesAndMemberships()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        users.UserDict.Add("bob", new User { Id = 2, DeliverySecret = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);

        await Assert.That(manager.CreateGroup(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        users.UserDict["bob"].Memberships.Add("group", new MemberInfo("method", "password"));
        await Assert.That(manager.CreateNode(1, "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        var node = nodes.Groups["group"].NodeDict["node"];
        var nodeId = node.Uuid;
        await Assert.That(node.OwnerId).IsEqualTo(1);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { Host = "new.example.com", Port = 443, Deactivated = true })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(node.Host).IsEqualTo("new.example.com");
        await Assert.That(node.Port).IsEqualTo(443);
        await Assert.That(node.Deactivated).IsTrue();
        await Assert.That(node.Uuid).IsEqualTo(nodeId);
        await Assert.That(manager.RenameNode(1, "group", "node", "renamed-node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameGroup(1, "group", "renamed-group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(users.UserDict["bob"].Memberships.ContainsKey("group")).IsFalse();
        await Assert.That(users.UserDict["bob"].Memberships["renamed-group"].Password).IsEqualTo("password");
        await Assert.That(nodes.Groups["renamed-group"].NodeDict["renamed-node"].Uuid).IsEqualTo(nodeId);
        await Assert.That(manager.DeleteNode(1, "renamed-group", "renamed-node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteGroup(1, "renamed-group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups.Count).IsEqualTo(0);
        await Assert.That(users.UserDict["bob"].Memberships.Count).IsEqualTo(0);
    }

    [Test]
    public async Task OwnershipAndValidationPreventCrossUserChanges()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        users.UserDict.Add("bob", new User { Id = 2, DeliverySecret = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup(1, "group");
        manager.CreateNode(1, "group", "node", ValidDetails);
        users.UserDict["bob"].Memberships.Add("orphan", new MemberInfo("method", "password"));

        await Assert.That(manager.CreateGroup(999, "other")).IsEqualTo(OwnedResourceResult.UserNotFound);
        await Assert.That(manager.CreateGroup(1, "orphan")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(nodes.Groups.ContainsKey("orphan")).IsFalse();
        await Assert.That(manager.CreateGroup(1, "../invalid")).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.CreateGroup(1, "group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.CreateNode(2, "group", "new", ValidDetails)).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.UpdateNode(2, "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.DeleteNode(2, "group", "node")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.DeleteGroup(2, "group")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { Port = 0 })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.CreateNode(1, "group", "new", ValidDetails with { Host = "https://example.com" })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].Host).IsEqualTo("example.com");
        await Assert.That(nodes.Groups["group"].NodeDict.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GroupNamesAreValidatedForOwnedApiOperations()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        users.UserDict["alice"].Memberships.Add("orphan", new MemberInfo("method", "password"));
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.CreateGroup(1, "Alpha")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.CreateGroup(1, "alpha")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.CreateGroup(1, "ORPHAN")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameGroup(1, "Alpha", "ALPHA")).IsEqualTo(OwnedResourceResult.Conflict);
        foreach (var name in new[] { "CON", "con.json", "NUL", "AUX", "COM1", "LPT9.txt", "name.", "name ", "name:other" })
            await Assert.That(manager.CreateGroup(1, name)).IsEqualTo(OwnedResourceResult.Success);
        foreach (var name in new[] { ".", "..", "bad/name", "bad\\name", "bad\nname", new string('a', 129) })
            await Assert.That(manager.CreateGroup(1, name)).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups.Count).IsEqualTo(10);
    }

    [Test]
    public async Task ManagedGroupsAllowOwnerNodeWrites()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup(1, "group");
        manager.CreateNode(1, "group", "existing", ValidDetails);
        var group = nodes.Groups["group"];
        group.OutlineApiKey = new(new Uri("https://example.com/api"), "certificate");
        await Assert.That(manager.CreateNode(1, "group", "new", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.UpdateNode(1, "group", "existing", ValidDetails with { Host = "other.example.com" })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameNode(1, "group", "existing", "other")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(group.NodeDict["other"].Host).IsEqualTo("other.example.com");
        await Assert.That(manager.RenameGroup(1, "group", "renamed")).IsEqualTo(OwnedResourceResult.Success);
        group.OutlineApiKey = null;
        group.SSMv1Server = new() { BaseUri = new Uri("https://example.com/") };
        await Assert.That(manager.CreateNode(1, "renamed", "ssm-node", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.UpdateNode(1, "renamed", "ssm-node", ValidDetails with { Port = 443 })).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteNode(1, "renamed", "ssm-node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteGroup(1, "renamed")).IsEqualTo(OwnedResourceResult.Success);
    }

    [Test]
    public async Task Ssmv1ServerCanBeManagedThroughOwnedApi()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        users.UserDict.Add("bob", new User { Id = 2, DeliverySecret = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.CreateGroup(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.SetSsmv1Server(2, "group", "https://ssm.example.com/", null)).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.SetSsmv1Server(1, "group", "ftp://ssm.example.com/", null)).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.SetSsmv1Server(1, "group", "not a uri", null)).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.SetSsmv1Server(1, "group", null, "2022-blake3-aes-128-gcm")).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.SetSsmv1Server(1, "group", "https://ssm.example.com/", "2022-blake3-aes-128-gcm")).IsEqualTo(OwnedResourceResult.Success);
        var server = nodes.Groups["group"].SSMv1Server;
        await Assert.That(server).IsNotNull();
        await Assert.That(server!.BaseUri).IsEqualTo(new Uri("https://ssm.example.com/"));
        await Assert.That(server.ServerMethod).IsEqualTo("2022-blake3-aes-128-gcm");
        await Assert.That(manager.SetSsmv1Server(1, "group", null, "2022-blake3-aes-256-gcm")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(server.ServerMethod).IsEqualTo("2022-blake3-aes-256-gcm");
        server.CurrentStats.GroupStats.DownlinkBytes = 42;
        var stats = server.CurrentStats;
        await Assert.That(manager.SetSsmv1Server(1, "group", "https://ssm.example.com/", null)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(ReferenceEquals(server, nodes.Groups["group"].SSMv1Server)).IsTrue();
        await Assert.That(manager.SetSsmv1Server(1, "group", "https://other.example.com/", null)).IsEqualTo(OwnedResourceResult.Success);
        var replacement = nodes.Groups["group"].SSMv1Server;
        await Assert.That(ReferenceEquals(server, replacement)).IsFalse();
        await Assert.That(replacement!.BaseUri).IsEqualTo(new Uri("https://other.example.com/"));
        await Assert.That(replacement.ServerMethod).IsEqualTo("2022-blake3-aes-256-gcm");
        await Assert.That(ReferenceEquals(stats, replacement.CurrentStats)).IsTrue();
        await Assert.That(replacement.CurrentStats.GroupStats.DownlinkBytes).IsEqualTo(42UL);
        await Assert.That(manager.RemoveSsmv1Server(2, "group")).IsEqualTo(OwnedResourceResult.Forbidden);
        await Assert.That(manager.RemoveSsmv1Server(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups["group"].SSMv1Server).IsNull();
        await Assert.That(manager.RemoveSsmv1Server(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.SetSsmv1Server(1, "missing", "https://ssm.example.com/", null)).IsEqualTo(OwnedResourceResult.NotFound);
    }

    [Test]
    public async Task CanonicalOwnerAndBoundedNodeDetailsAreEnforced()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.CreateGroup(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.CreateNode(1, "group", "node", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups["group"].OwnerId).IsEqualTo(1);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].OwnerId).IsEqualTo(1);
        await Assert.That(manager.CreateGroup(1, "bad\u202ename")).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { Plugin = new string('a', 513) })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { PluginOptions = new string('a', 65537) })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { Tags = [.. Enumerable.Repeat("tag", 65)] })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(manager.UpdateNode(1, "group", "node", ValidDetails with { IdentityPsks = [new string('a', 513)] })).IsEqualTo(OwnedResourceResult.InvalidInput);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].Host).IsEqualTo("example.com");
    }

    [Test]
    public async Task LegacyNamesCanStillBeManaged()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        using var nodes = new Nodes();
        nodes.Groups.Add("old.", new Group { OwnerId = 1 });
        nodes.Groups["old."].NodeDict.Add("CON", new Node { OwnerId = 1 });
        var manager = new OwnedResourceManager(users, nodes);
        await Assert.That(manager.UpdateNode(1, "old.", "CON", ValidDetails)).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameNode(1, "old.", "CON", "node")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.RenameGroup(1, "old.", "new")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups["new"].NodeDict["node"].Host).IsEqualTo("example.com");
    }

    [Test]
    public async Task GroupOwnerCannotDeleteOrRenameOtherOwnersNodes()
    {
        var users = new Users();
        users.UserDict.Add("alice", new User { Id = 1, DeliverySecret = "alice-id" });
        users.UserDict.Add("bob", new User { Id = 2, DeliverySecret = "bob-id" });
        using var nodes = new Nodes();
        var manager = new OwnedResourceManager(users, nodes);
        manager.CreateGroup(1, "group");
        nodes.Groups["group"].NodeDict.Add("bob-node", new Node { OwnerId = 2, Host = "example.com", Port = 8388 });
        await Assert.That(manager.RenameGroup(1, "group", "new-group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.DeleteGroup(1, "group")).IsEqualTo(OwnedResourceResult.Conflict);
        await Assert.That(manager.RenameNode(2, "group", "bob-node", "renamed")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(manager.DeleteNode(2, "group", "renamed")).IsEqualTo(OwnedResourceResult.Success);
        nodes.Groups["group"].NodeDict.Add("unowned", new Node());
        await Assert.That(manager.DeleteGroup(1, "group")).IsEqualTo(OwnedResourceResult.Conflict);
        nodes.Groups["group"].NodeDict.Clear();
        nodes.Groups["group"].OutlineApiKey = new(new Uri("https://example.com/api"), "certificate");
        await Assert.That(manager.DeleteGroup(1, "group")).IsEqualTo(OwnedResourceResult.Success);
        await Assert.That(nodes.Groups.ContainsKey("group")).IsFalse();
    }
}
