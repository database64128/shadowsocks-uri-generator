using Shadowsocks.Crypto;
using ShadowsocksUriGenerator.Probing;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Tests;

public sealed class NodeProbeTests
{
    private static readonly ProbeOptions Options = ProbeOptionsTests.Read(ProbeOptionsTests.Settings()) with { Timeout = TimeSpan.FromSeconds(5) };

    [Test]
    [Arguments("aes-128-gcm", false, false)]
    [Arguments("aes-256-gcm", false, true)]
    [Arguments("chacha20-ietf-poly1305", false, false)]
    [Arguments("2022-blake3-aes-128-gcm", true, false)]
    [Arguments("2022-blake3-aes-256-gcm", true, true)]
    [Arguments("2022-blake3-chacha20-poly1305", false, false)]
    public async Task BothTransportsRequireAValidDnsReply(string method, bool identity, bool fastOpen)
    {
        using var node = new TestProbeNode(method, identity);
        var target = node.Target with { TcpFastOpen = fastOpen };
        var server = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
        var result = await new NodeProbe(Options, new TestProbeLogger()).TestAsync(target, node.Token);
        await server;
        await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.Success, ProbeOutcome.Success));
        await Assert.That(result.TcpLatencyMs >= 0 && result.UdpLatencyMs >= 0).IsTrue();
        await Assert.That((node.Connections, node.Pending)).IsEqualTo((1, false));
        await Assert.That((result.NodeId, result.EndpointVersion, result.CredentialHash)).IsEqualTo((target.NodeId, target.EndpointVersion, target.CredentialHash));
    }

    [Test]
    public async Task IdentityKeysStayInWireOrder()
    {
        using var node = new TestProbeNode("2022-blake3-aes-128-gcm", identity: true);
        var target = node.Target with { IdentityPsks = [.. node.Target.IdentityPsks, Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))] };
        using var key = NodeProbe.CreateKey(target)!;
        using var user = ShadowsocksKey.Create(target.Method, target.Password);
        await Assert.That(key.IdentityHash).IsEqualTo(user.IdentityHash);
        for (int i = 0; i < 2; i++)
        {
            using var identity = ShadowsocksKey.Create(target.Method, target.IdentityPsks[i]);
            await Assert.That(key.IdentityKeys[i].IdentityHash).IsEqualTo(identity.IdentityHash);
        }
    }

    [Test]
    public async Task UnsupportedMethodsAndBadKeysAreIsolated()
    {
        using var node = new TestProbeNode();
        var logger = new TestProbeLogger();
        var probe = new NodeProbe(Options, logger);
        foreach (var target in new[]
        {
            node.Target with { Method = "2022-blake3-chacha8-poly1305" },
            node.Target with { Method = "2022-blake3-chacha12-poly1305" },
            node.Target with { Method = "2022-blake3-chacha20-poly1305", IdentityPsks = ["secret-psk"] },
            node.Target with { Method = "none" },
        })
        {
            var result = await probe.TestAsync(target, node.Token);
            await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.Unsupported, ProbeOutcome.Unsupported));
            await Assert.That(result.TcpLatencyMs is null && result.UdpLatencyMs is null).IsTrue();
        }
        var bad = await probe.TestAsync(node.Target with { Method = "2022-blake3-aes-256-gcm" }, node.Token);
        await Assert.That((bad.TcpOutcome, bad.UdpOutcome)).IsEqualTo((ProbeOutcome.LocalError, ProbeOutcome.LocalError));
        await Assert.That(node.Pending).IsFalse();
        await Assert.That(logger.Text).DoesNotContain(node.Target.Password);
        await Assert.That(logger.Text).DoesNotContain("secret-psk");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    public async Task InvalidTcpResponseDoesNotTriggerAnotherConnection(bool fastOpen, bool corrupt)
    {
        using var node = new TestProbeNode();
        var server = Task.WhenAll(node.TcpAsync(corrupt, mismatch: true), node.UdpAsync());
        var result = await new NodeProbe(Options, new TestProbeLogger()).TestAsync(node.Target with { TcpFastOpen = fastOpen }, node.Token);
        await server;
        await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.InvalidResponse, ProbeOutcome.Success));
        await Assert.That(result.TcpLatencyMs).IsNull();
        await Assert.That((node.Connections, node.Pending)).IsEqualTo((1, false));
    }

    [Test]
    [Arguments("2022-blake3-aes-256-gcm")]
    [Arguments("aes-128-gcm")]
    public async Task RetransmitsWithNewCiphertextAndAcceptsALateReply(string method)
    {
        using var node = new TestProbeNode(method);
        var server = Task.WhenAll(node.TcpAsync(), node.UdpAsync(dropFirst: true));
        var result = await new NodeProbe(Options, new TestProbeLogger()).TestAsync(node.Target, node.Token);
        await server;
        await Assert.That(result.UdpOutcome).IsEqualTo(ProbeOutcome.Success);
        await Assert.That(result.UdpLatencyMs >= 1000).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TransportsRunInParallelAndTimeOutIndependently(bool udpTimeout)
    {
        using var node = new TestProbeNode();
        var options = Options with { Timeout = TimeSpan.FromSeconds(2) };
        var task = new NodeProbe(options, new TestProbeLogger()).TestAsync(node.Target, node.Token);
        if (udpTimeout)
        {
            // The TCP response waits for UDP traffic.
            await node.TcpAsync(wait: node.Udp.ReceiveAsync(node.Token).AsTask());
        }
        else
            await node.UdpAsync();
        var result = await task;
        await Assert.That(result.TcpOutcome).IsEqualTo(udpTimeout ? ProbeOutcome.Success : ProbeOutcome.Timeout);
        await Assert.That(result.UdpOutcome).IsEqualTo(udpTimeout ? ProbeOutcome.Timeout : ProbeOutcome.Success);
    }

    [Test]
    public async Task SocketFailuresAreClassifiedEvenDuringARead()
    {
        foreach (var error in new[] { SocketError.ConnectionRefused, SocketError.ConnectionReset, SocketError.HostUnreachable })
            await Assert.That(NodeProbe.Classify(new IOException("read", new SocketException((int)error)))).IsEqualTo(ProbeOutcome.ConnectFailed);
        await Assert.That(NodeProbe.Classify(new SocketException((int)SocketError.AccessDenied))).IsEqualTo(ProbeOutcome.LocalError);
        await Assert.That(NodeProbe.Classify(new CryptographicException())).IsEqualTo(ProbeOutcome.InvalidResponse);
    }

    [Test]
    public async Task ChecksRecordLengthsAndCompressionPointers()
    {
        byte[] query = DnsMessage.Query();
        byte[] reply = [.. query, 0xc0, 12, 0, 2, 0, 1, 0, 0, 0, 1, 0, 2, 0xc0, 12];
        reply[2] |= 0x80;
        reply[7] = 1;
        await Assert.That(DnsMessage.IsReply(query, reply)).IsTrue();
        for (int length = 0; length < reply.Length; length++)
            await Assert.That(DnsMessage.IsReply(query, reply.AsSpan(0, length))).IsFalse();
        reply[^1] = (byte)(reply.Length - 2);
        await Assert.That(DnsMessage.IsReply(query, reply)).IsFalse();
    }
}
