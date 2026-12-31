using Microsoft.Extensions.Configuration;
using ShadowsocksUriGenerator.Probing;
using ShadowsocksUriGenerator.Storage;
using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Tests;

public sealed class ProbeOptionsTests
{
    internal static Dictionary<string, string?> Settings(string? url = null, string? token = null) => new()
    {
        ["Probes:0:Name"] = "probe",
        ["Probes:0:APIBaseUrl"] = url ?? "https://example.org/",
        ["Probes:0:APIToken"] = token ?? ManagementToken.Generate().Token,
        ["Probes:0:Interval"] = "00:01:00",
        ["Probes:0:Timeout"] = "00:00:01",
        ["Probes:0:DNSEndpoint"] = "dns.invalid:53",
        ["Probes:0:IPv4"] = "true",
        ["Probes:0:IPv6"] = "false",
    };

    internal static ProbeOptions Read(Dictionary<string, string?> settings) =>
        ProbeOptions.Load(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()).Single();

    [Test]
    public async Task OutcomesAndTokenFormatMatchStorageWithoutReferencingIt()
    {
        await Assert.That(Enum.GetValues<Probing.ProbeOutcome>().Select(x => (x.ToString(), (int)x))
            .SequenceEqual(Enum.GetValues<Storage.ProbeOutcome>().Select(x => (x.ToString(), (int)x)))).IsTrue();
        await Assert.That(typeof(ProbeOptions).Assembly.GetReferencedAssemblies().Any(x =>
            x.Name!.StartsWith("ShadowsocksUriGenerator") || x.Name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))).IsFalse();
        string token = ManagementToken.Generate().Token;
        foreach (string value in new[] { token, token[..^1], token + "=", "", new string('A', 43), new string('_', 42) + "A" }
            .Concat(Enumerable.Range(0, 128).SelectMany(c => new[] { token[..^1] + (char)c, (char)c + token[1..] })))
            await Assert.That(ProbeOptions.IsValidToken(value)).IsEqualTo(ManagementToken.HashBearer(value) is not null);
    }

    [Test]
    public async Task DefaultsAndInclusiveBounds()
    {
        var settings = Settings();
        var options = Read(settings);
        await Assert.That((options.Jitter, options.Concurrency, options.Fwmark)).IsEqualTo((TimeSpan.Zero, 32, 0u));
        await Assert.That(options.DNSEndpoint.ToEndPoint()).IsTypeOf<DnsEndPoint>();
        settings["Probes:0:Jitter"] = "00:01:00";
        settings["Probes:0:Timeout"] = "00:01:00";
        settings["Probes:0:Concurrency"] = "256";
        settings["Probes:0:DNSEndpoint"] = "[::1]:65535";
        options = Read(settings);
        await Assert.That((options.Jitter, options.Timeout, options.Concurrency)).IsEqualTo((options.Interval, options.Interval, 256));
        await Assert.That(options.DNSEndpoint.ToEndPoint()).IsEqualTo(new IPEndPoint(IPAddress.IPv6Loopback, 65535));
        settings["Probes:0:Concurrency"] = "1";
        settings["Probes:0:DNSEndpoint"] = "127.0.0.1:1";
        settings["Probes:0:Fwmark"] = "4294967295";
        if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD())
            await Assert.That(Read(settings).Fwmark).IsEqualTo(uint.MaxValue);
        else
            await Assert.That(() => Read(settings)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task StartupChecksOnlyMarkedProbesAndReportsMissingPrivileges()
    {
        var options = Read(Settings());
        var marked = options with { Name = "marked", Fwmark = uint.MaxValue };
        var calls = new List<(SocketType, uint)>();
        void Deny(Socket socket, uint mark)
        {
            calls.Add((socket.SocketType, mark));
            throw new SocketException((int)SocketError.AccessDenied);
        }

        var failure = await Assert.That(() => SocketMark.Validate([options, marked], Deny)).Throws<InvalidDataException>();
        await Assert.That(calls.Single()).IsEqualTo((SocketType.Dgram, uint.MaxValue));
        await Assert.That(failure!.Message).Contains("marked");
        await Assert.That(failure.Message).Contains("Fwmark");
        await Assert.That(failure.Message).Contains("AccessDenied");
        await Assert.That(failure.Message).Contains(OperatingSystem.IsFreeBSD() ? "SO_USER_COOKIE" : "CAP_NET_ADMIN");
        await Assert.That(failure.ToString()).DoesNotContain(options.APIToken);
    }

    [Test]
    public async Task RejectsEmptyListAndDuplicateNames()
    {
        await Assert.That(() => Read([])).Throws<InvalidDataException>();
        var settings = Settings();
        foreach (var (key, value) in Settings())
            settings.Add(key.Replace(":0:", ":1:"), value);
        await Assert.That(() => Read(settings)).Throws<InvalidDataException>();
    }

    [Test]
    [Arguments("Name", " ")]
    [Arguments("Unknown", "value")]
    [Arguments("APIToken", "secret")]
    [Arguments("APIBaseUrl", "http://remote.example")]
    [Arguments("APIBaseUrl", "http://localhost.example")]
    [Arguments("APIBaseUrl", "http://localhost@remote.example")]
    [Arguments("APIBaseUrl", "https://user:password@example.org")]
    [Arguments("APIBaseUrl", "ftp://localhost")]
    [Arguments("APIBaseUrl", "unix://relative/path")]
    [Arguments("APIBaseUrl", "http://unix:relative")]
    [Arguments("Interval", "00:00:59")]
    [Arguments("Timeout", "00:00:00")]
    [Arguments("Timeout", "00:01:01")]
    [Arguments("Jitter", "-00:00:01")]
    [Arguments("Jitter", "00:01:01")]
    [Arguments("DNSEndpoint", "")]
    [Arguments("DNSEndpoint", "example.org")]
    [Arguments("DNSEndpoint", "dns:0")]
    [Arguments("DNSEndpoint", "dns:65536")]
    [Arguments("DNSEndpoint", "bad host:53")]
    [Arguments("DNSEndpoint", "::1:53")]
    [Arguments("Concurrency", "0")]
    [Arguments("Concurrency", "257")]
    [Arguments("Concurrency", " 32")]
    [Arguments("Concurrency", "+32")]
    [Arguments("IPv4", "false")]
    [Arguments("IPv6", "invalid")]
    [Arguments("Fwmark", "-1")]
    [Arguments("Fwmark", "0 ")]
    [Arguments("Fwmark", "+0")]
    public async Task RejectsInvalidConfigurationWithoutLoggingValues(string key, string value)
    {
        var settings = Settings();
        settings["Probes:0:" + key] = value;
        var error = await Assert.That(() => Read(settings)).Throws<InvalidDataException>();
        await Assert.That(error!.ToString()).DoesNotContain(settings["Probes:0:APIToken"]!);
        await Assert.That(error.ToString()).DoesNotContain("password");
    }

    [Test]
    [Arguments("http://unix:/run/server.sock:/prefix", "/run/server.sock", "/prefix/")]
    [Arguments("unix:///run/server.sock:/v1/api/", "/run/server.sock", "/v1/api/")]
    [Arguments("http://unix:/C:/path/server.sock", "/C:/path/server.sock", "/")]
    [Arguments("http://unix:/C:/path/server.sock:/prefix", "/C:/path/server.sock", "/prefix/")]
    public async Task SocketPathsAndApiPrefixesAreIndependent(string url, string path, string prefix)
    {
        var endpoint = Read(Settings(url)).APIBaseUrl;
        if (OperatingSystem.IsWindows() && path.StartsWith("/C:/"))
            path = path[1..];
        await Assert.That(endpoint.Socket!.ToString()).IsEqualTo(path);
        await Assert.That(new Uri(endpoint.BaseAddress, "probe/v1/runs").AbsoluteUri).IsEqualTo("http://localhost" + prefix + "probe/v1/runs");
    }

    [Test]
    public async Task ParsesLocalTransports()
    {
        foreach (string url in new[] { "http://localhost:5000", "http://127.0.0.1", "http://[::1]" })
            await Assert.That(Read(Settings(url)).APIBaseUrl.BaseAddress.IsLoopback).IsTrue();
        foreach (string prefix in new[] { "http://unix:", "unix:", "unix://" })
            await Assert.That(Read(Settings(prefix + "/run/server.sock")).APIBaseUrl.Socket!.ToString()).IsEqualTo("/run/server.sock");
    }
}
