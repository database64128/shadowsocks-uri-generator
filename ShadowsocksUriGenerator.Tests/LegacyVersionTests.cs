using ShadowsocksUriGenerator.Data;

namespace ShadowsocksUriGenerator.Tests;

public class LegacyVersionTests
{
    [Test]
    [Arguments(-1)]
    [Arguments(5)]
    public async Task UsersRejectUnsupportedVersions(int version)
    {
        var users = new Users { Version = version };
        await Assert.That(users.UpdateUsers).Throws<InvalidDataException>();
        await Assert.That(users.Version).IsEqualTo(version);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(3)]
    public async Task NodesRejectUnsupportedVersions(int version)
    {
        using var nodes = new Nodes { Version = version };
        await Assert.That(nodes.UpdateNodes).Throws<InvalidDataException>();
        await Assert.That(nodes.Version).IsEqualTo(version);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(2)]
    public async Task SettingsRejectUnsupportedVersions(int version)
    {
        var settings = new Settings { Version = version };
        await Assert.That(settings.UpdateSettings).Throws<InvalidDataException>();
        await Assert.That(settings.Version).IsEqualTo(version);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task SupportedUserVersionsReachCurrentVersionWithoutChangingSecrets(int version)
    {
        var users = new Users { Version = version };
        users.UserDict.Add("alice", new User { DeliverySecret = "legacy-secret" });
        users.UpdateUsers();
        await Assert.That(users.Version).IsEqualTo(Users.DefaultVersion);
        await Assert.That(users.UserDict["alice"].Id).IsEqualTo(1);
        await Assert.That(users.UserDict["alice"].DeliverySecret).IsEqualTo("legacy-secret");
        users.UpdateUsers();
        await Assert.That(users.UserDict["alice"].Id).IsEqualTo(1);
        await Assert.That(users.NextUserId).IsEqualTo(2);
    }

    [Test]
    public async Task SupportedLegacyVersionsStillUpgrade()
    {
        var users = new Users { Version = 0 };
        users.UserDict.Add("alice", new User { Credentials = new() { ["group"] = new("method", "password") } });
        using var nodes = new Nodes { Version = 0 };
        nodes.Groups.Add("group", new Group { NodeDict = new() { ["node"] = new Node { Plugin = "", PluginOpts = "" } } });
        var settings = new Settings { Version = 0 };

        users.UpdateUsers();
        nodes.UpdateNodes();
        settings.UpdateSettings();

        await Assert.That(users.Version).IsEqualTo(Users.DefaultVersion);
        await Assert.That(users.UserDict["alice"].Memberships["group"].Password).IsEqualTo("password");
        await Assert.That(users.UserDict["alice"].Credentials).IsNull();
        await Assert.That(users.UserDict["alice"].Id).IsEqualTo(1);
        await Assert.That(users.NextUserId).IsEqualTo(2);
        await Assert.That(nodes.Version).IsEqualTo(Nodes.DefaultVersion);
        await Assert.That(nodes.Groups["group"].NodeDict["node"].Plugin).IsNull();
        await Assert.That(nodes.Groups["group"].NodeDict["node"].PluginOpts).IsNull();
        await Assert.That(settings.Version).IsEqualTo(Settings.DefaultVersion);
    }
}
