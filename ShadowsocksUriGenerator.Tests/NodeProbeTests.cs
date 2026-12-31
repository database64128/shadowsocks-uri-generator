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
        var logger = new TestProbeLogger();
        var probe = new NodeProbe(options, logger, host =>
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
                await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.LocalError, ProbeOutcome.LocalError));
                await Assert.That(logger.Text).Contains("TryAgain");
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
    public async Task BlockedResolversKeepTheirSlotsAcrossBatches()
    {
        using var node = new TestProbeNode();
        var target = node.Target with { Host = "blocked.invalid" };
        var options = Options with { Concurrency = 2, Timeout = TimeSpan.FromSeconds(2) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var together = new Barrier(options.Concurrency);
        int calls = 0;
        var probe = new NodeProbe(options, new TestProbeLogger(), _ =>
        {
            if (Interlocked.Increment(ref calls) <= options.Concurrency)
                release.Task.GetAwaiter().GetResult();
            else if (!together.SignalAndWait(options.Timeout))
                throw new TimeoutException();
            return [];
        });
        try
        {
            for (int batch = 0; batch < 2; batch++)
            {
                probe.BeginRun();
                var results = await Task.WhenAll(probe.TestAsync(target, node.Token), probe.TestAsync(target, node.Token));
                await Assert.That(results.All(r => r.TcpOutcome == ProbeOutcome.LocalError && r.UdpOutcome == ProbeOutcome.LocalError)).IsTrue();
            }
            await Assert.That(calls).IsEqualTo(options.Concurrency);

            using var stop = new CancellationTokenSource();
            var waiting = probe.TestAsync(target, stop.Token);
            stop.Cancel();
            await Assert.That(async () => await waiting).Throws<OperationCanceledException>();
            await Assert.That(calls).IsEqualTo(options.Concurrency);
        }
        finally
        {
            release.TrySetResult();
        }
        // Neither lookup returns before the other one has started, so both slots must be back.
        var reused = await Task.WhenAll(probe.TestAsync(target, node.Token), probe.TestAsync(target, node.Token));
        await Assert.That(reused.All(r => r.TcpOutcome == ProbeOutcome.ConnectFailed && r.UdpOutcome == ProbeOutcome.ConnectFailed)).IsTrue();
        await Assert.That(calls).IsEqualTo(options.Concurrency * 2);
    }

    [Test]
    public async Task FailureToStartTheResolverReturnsItsSlot()
    {
        using var node = new TestProbeNode();
        var target = node.Target with { Host = "node.invalid" };
        var logger = new TestProbeLogger();
        int calls = 0;
        var probe = new NodeProbe(Options with { Concurrency = 1 }, logger, _ =>
        {
            Interlocked.Increment(ref calls);
            return [IPAddress.Loopback];
        }, resolverScheduler: new FirstStartFailsScheduler());
        var failed = await probe.TestAsync(target, node.Token);
        await Assert.That((failed.TcpOutcome, failed.UdpOutcome, calls)).IsEqualTo((ProbeOutcome.LocalError, ProbeOutcome.LocalError, 0));
        await Assert.That(logger.Text).Contains(nameof(TaskSchedulerException));

        var replies = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
        var result = await probe.TestAsync(target, node.Token);
        await Assert.That((result.TcpOutcome, result.UdpOutcome, calls)).IsEqualTo((ProbeOutcome.Success, ProbeOutcome.Success, 1));
        await replies;
    }

    /// <summary>Cannot start the first task, like a host that is out of threads, and runs later ones on their own threads.</summary>
    private sealed class FirstStartFailsScheduler : TaskScheduler
    {
        private int _starts;

        protected override void QueueTask(Task task)
        {
            if (Interlocked.Increment(ref _starts) == 1)
                throw new OutOfMemoryException();
            new Thread(() => TryExecuteTask(task)) { IsBackground = true }.Start();
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        protected override IEnumerable<Task> GetScheduledTasks() => [];
    }

    [Test]
    public async Task ResolverTimeoutIsLoggedOncePerRun()
    {
        using var node = new TestProbeNode();
        var target = node.Target with { Host = "timeout.invalid" };
        var logger = new TestProbeLogger();
        var probe = new NodeProbe(Options, logger, _ => throw new TimeoutException());
        for (int run = 1; run <= 2; run++)
        {
            probe.BeginRun();
            var results = await Task.WhenAll(probe.TestAsync(target, node.Token), probe.TestAsync(target, node.Token));
            await Assert.That(results.All(r => r.TcpOutcome == ProbeOutcome.LocalError && r.UdpOutcome == ProbeOutcome.LocalError)).IsTrue();
            await Assert.That(logger.Text.Split("TryAgain").Length - 1).IsEqualTo(run);
        }
    }

    [Test]
    public async Task NetworkUnreachableDuringConnectDoesNotTryAnotherAddress()
    {
        using var node = new TestProbeNode();
        int checks = 0, tcp = 0, udp = 0;
        var probe = new NodeProbe(Options, new TestProbeLogger(), _ => [IPAddress.Loopback, IPAddress.IPv6Loopback], (_, protocol) =>
        {
            if (protocol == ProtocolType.Tcp)
                Interlocked.Increment(ref tcp);
            else
                Interlocked.Increment(ref udp);
            throw new SocketException((int)SocketError.NetworkUnreachable);
        }, checkRoute: (_, _) => checks++);
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid" }, node.Token);
        await Assert.That(checks).IsEqualTo(1);
        await Assert.That((result.TcpOutcome, result.UdpOutcome, tcp, udp)).IsEqualTo((ProbeOutcome.ConnectFailed, ProbeOutcome.ConnectFailed, 1, 1));
    }

    [Test]
    [Arguments(SocketError.NetworkUnreachable)]
    [Arguments(SocketError.AddressFamilyNotSupported)]
    public async Task OnlyLocalRouteErrorsTryAnotherAddress(SocketError error)
    {
        using var node = new TestProbeNode();
        var checks = new List<IPAddress>();
        var probe = new NodeProbe(Options, new TestProbeLogger(), _ => [IPAddress.IPv6Loopback, IPAddress.Loopback], checkRoute: (endpoint, _) =>
        {
            checks.Add(endpoint.Address);
            if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
                throw new SocketException((int)error);
        });
        var replies = Task.WhenAll(node.TcpAsync(), node.UdpAsync());
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid", TcpFastOpen = true }, node.Token);
        await Assert.That((result.TcpOutcome, result.UdpOutcome)).IsEqualTo((ProbeOutcome.Success, ProbeOutcome.Success));
        await replies;
        await Assert.That(checks.SequenceEqual([IPAddress.IPv6Loopback, IPAddress.Loopback])).IsTrue();
        await Assert.That((node.Connections, node.Pending)).IsEqualTo((1, false));
    }

    [Test]
    public async Task NoRouteIsNeutralAndLogsTheProbeAndError()
    {
        using var node = new TestProbeNode();
        var logger = new TestProbeLogger();
        int attempts = 0;
        var marks = new List<uint>();
        var probe = new NodeProbe(Options with { Name = "test-network", Fwmark = 42 }, logger, _ => [IPAddress.IPv6Loopback, IPAddress.Loopback],
            beforeConnect: (_, _) => Interlocked.Increment(ref attempts), checkRoute: (_, mark) =>
            {
                marks.Add(mark);
                throw new SocketException((int)SocketError.NetworkUnreachable);
            });
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid" }, node.Token);
        await Assert.That(marks.SequenceEqual([42u, 42u])).IsTrue();
        await Assert.That(attempts).IsEqualTo(0);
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
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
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
        var probe = new NodeProbe(Options, new TestProbeLogger(), _ => [IPAddress.Loopback, IPAddress.Loopback], (_, protocol) =>
        {
            if (protocol == ProtocolType.Tcp)
                Interlocked.Increment(ref attempts);
        });
        var reply = node.UdpAsync();
        var result = await probe.TestAsync(node.Target with { Host = "dual.invalid", TcpFastOpen = true }, node.Token);
        await reply;
        await Assert.That((attempts, result.TcpOutcome, result.UdpOutcome)).IsEqualTo((1, ProbeOutcome.ConnectFailed, ProbeOutcome.Success));
    }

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
        await Assert.That(NodeProbe.Classify(new SocketException((int)SocketError.NetworkUnreachable))).IsEqualTo(ProbeOutcome.ConnectFailed);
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
