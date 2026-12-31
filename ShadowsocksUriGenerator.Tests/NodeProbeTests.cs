using Shadowsocks.Crypto;
using ShadowsocksUriGenerator.Probing;
using System.Diagnostics;
using System.Net;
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
        foreach (string password in new[] { node.Target.Password, "AQID" })
        {
            var bad = await probe.TestAsync(node.Target with { Method = "2022-blake3-aes-256-gcm", Password = password }, node.Token);
            await Assert.That((bad.TcpOutcome, bad.UdpOutcome)).IsEqualTo((ProbeOutcome.Unsupported, ProbeOutcome.Unsupported));
        }
        await Assert.That(NodeProbe.Classify(new ArgumentException())).IsEqualTo(ProbeOutcome.LocalError);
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
        var options = Options with { Timeout = TimeSpan.FromSeconds(4) };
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
    [Arguments(false)]
    [Arguments(true)]
    public async Task BlockedLookupDoesNotHoldUpOtherNodesOrShutdown(bool cancel)
    {
        using var node = new TestProbeNode();
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Options with { Timeout = TimeSpan.FromSeconds(cancel ? 30 : 2) };
        var probe = new NodeProbe(options, new TestProbeLogger(), host =>
        {
            started.SetResult(Thread.CurrentThread.IsThreadPoolThread);
            release.Task.GetAwaiter().GetResult();
            return [IPAddress.Loopback];
        });
        try
        {
            var elapsed = Stopwatch.StartNew();
            var stalled = probe.TestAsync(node.Target with { Host = "blocked.invalid" }, stop.Token);
            bool onPool = await started.Task.WaitAsync(node.Token);
            var replies = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
            var healthy = await probe.TestAsync(node.Target, node.Token);
            await replies;
            await Assert.That((healthy.TcpOutcome, healthy.UdpOutcome)).IsEqualTo((ProbeOutcome.Success, ProbeOutcome.Success));
            if (cancel)
            {
                stop.Cancel();
                await Assert.That(async () => await stalled.WaitAsync(TimeSpan.FromSeconds(2))).Throws<OperationCanceledException>();
            }
            else
            {
                var result = await stalled.WaitAsync(TimeSpan.FromSeconds(5));
                await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.Timeout, ProbeOutcome.Timeout));
                await Assert.That(elapsed.Elapsed.TotalSeconds is >= 1.8 and < 6).IsTrue();
            }
            await Assert.That(onPool).IsFalse();
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Test]
    [Arguments(SocketError.NetworkUnreachable)]
    [Arguments(SocketError.AddressFamilyNotSupported)]
    public async Task OnlyLocalRouteErrorsTryAnotherAddress(SocketError error)
    {
        using var node = new TestProbeNode();
        int attempts = 0;
        var probe = new NodeProbe(Options, new TestProbeLogger(), _ => [IPAddress.IPv6Loopback, IPAddress.Loopback], (endpoint, protocol) =>
        {
            Interlocked.Increment(ref attempts);
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
                throw new SocketException((int)error);
            return OpenSocket(endpoint, protocol);
        });
        var replies = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid", TcpFastOpen = true }, node.Token);
        await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.Success, ProbeOutcome.Success));
        await replies;
        await Assert.That((attempts, node.Connections, node.Pending)).IsEqualTo((4, 1, false));
    }

    [Test]
    public async Task NoRouteIsNeutralAndLogsTheProbeAndError()
    {
        using var node = new TestProbeNode();
        var logger = new TestProbeLogger();
        var probe = new NodeProbe(Options with { Name = "test-network" }, logger, _ => [IPAddress.IPv6Loopback, IPAddress.Loopback],
            (_, _) => throw new SocketException((int)SocketError.NetworkUnreachable));
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid" }, node.Token);
        await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.LocalError, ProbeOutcome.LocalError));
        await Assert.That(logger.Text).Contains("test-network");
        await Assert.That(logger.Text).Contains("NetworkUnreachable");
        await Assert.That(logger.Text).DoesNotContain(Options.APIToken);
        await Assert.That(logger.Text).DoesNotContain(node.Target.Password);
    }

    [Test]
    public async Task FastOpenConnectCanBeCancelledWithAFullListenQueue()
    {
        // Fill the loopback accept queue and never accept. No external black-hole address is needed.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var first = new TcpClient();
        await first.ConnectAsync(endpoint);
        using var second = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var fill = second.ConnectAsync(endpoint, timeout.Token).AsTask();
        using var socket = OpenSocket(endpoint, ProtocolType.Tcp);
        using var stream = new ProbeStream(socket, endpoint, fastOpen: true, new TestProbeLogger());
        var write = stream.WriteAsync(new byte[64], timeout.Token).AsTask();
        await Assert.That(async () => await write.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        await fill.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    [Test]
    public async Task FastOpenRefusalDoesNotRetryWithOrdinaryTcpOrAnotherAddress()
    {
        using var node = new TestProbeNode();
        node.CloseTcp();
        int attempts = 0;
        var probe = new NodeProbe(Options, new TestProbeLogger(), _ => [IPAddress.Loopback, IPAddress.Loopback], (endpoint, protocol) =>
        {
            if (protocol == ProtocolType.Tcp)
                Interlocked.Increment(ref attempts);
            return OpenSocket(endpoint, protocol);
        });
        var reply = node.UdpAsync();
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid", TcpFastOpen = true }, node.Token);
        await reply;
        await Assert.That((attempts, result.TcpOutcome, result.UdpOutcome)).IsEqualTo((1, ProbeOutcome.ConnectFailed, ProbeOutcome.Success));
    }

    private static Socket OpenSocket(IPEndPoint endpoint, ProtocolType protocol) =>
        new(endpoint.AddressFamily, protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);

    [Test]
    public async Task UdpRecoversAfterAnInitialPortRefusal()
    {
        using var node = new TestProbeNode();
        node.Udp.Dispose();
        var tcp = node.TcpAsync();
        var probe = new NodeProbe(Options, new TestProbeLogger());
        var run = probe.TestAsync(node.Target, node.Token);
        await Task.Delay(500, node.Token);
        node.ReopenUdp();
        var udp = node.UdpAsync();
        var result = await run;
        await Assert.That(result.UdpOutcome).IsEqualTo(ProbeOutcome.Success);
        await Task.WhenAll(tcp, udp);
        await Assert.That(result.UdpLatencyMs >= 900).IsTrue();
    }

    [Test]
    public async Task UdpWithOnlyMalformedOrMismatchedRepliesTimesOut()
    {
        using var node = new TestProbeNode();
        var replies = Task.WhenAll(node.TcpAsync(), node.UdpAsync(onlyInvalid: true));
        var result = await new NodeProbe(Options, new TestProbeLogger()).TestAsync(node.Target, node.Token);
        await replies;
        await Assert.That(result.UdpOutcome).IsEqualTo(ProbeOutcome.Timeout);
        await Assert.That(result.UdpLatencyMs).IsNull();
    }

    [Test]
    public async Task SocketFailuresAreClassifiedEvenDuringARead()
    {
        foreach (var error in new[] { SocketError.ConnectionRefused, SocketError.ConnectionReset, SocketError.HostUnreachable })
            await Assert.That(NodeProbe.Classify(new IOException("read", new SocketException((int)error)))).IsEqualTo(ProbeOutcome.ConnectFailed);
        await Assert.That(NodeProbe.Classify(new SocketException((int)SocketError.AccessDenied))).IsEqualTo(ProbeOutcome.LocalError);
        await Assert.That(NodeProbe.Classify(new SocketException((int)SocketError.NetworkUnreachable))).IsEqualTo(ProbeOutcome.LocalError);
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
