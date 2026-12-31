using Microsoft.Extensions.Logging;
using Shadowsocks.Crypto;
using Shadowsocks.Protocol;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Probing;

internal sealed class NodeProbe(ProbeOptions options, ILogger logger, Func<string, IPAddress[]>? resolver = null,
    Func<IPEndPoint, ProtocolType, Socket>? socketFactory = null)
{
    private readonly ConcurrentDictionary<string, byte> _loggedErrors = new();

    public async Task<ProbeResult> TestAsync(ProbeTarget target, CancellationToken cancellationToken)
    {
        ProbeResult Failure(ProbeOutcome outcome) =>
            new(target.NodeId, target.EndpointVersion, target.CredentialHash, outcome, null, outcome, null);

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var key = CreateKey(target);
            if (key is null)
                return Failure(ProbeOutcome.Unsupported);
            var client = new ShadowsocksClient(key);
            var addresses = IPAddress.TryParse(target.Host, out var literal) ? [literal] : await ResolveAsync(target.Host, cancellationToken);
            if (addresses.Length == 0)
                return Failure(ProbeOutcome.ConnectFailed);

            var endpoints = Array.ConvertAll(addresses, address => new IPEndPoint(address, target.Port));
            var tcp = MeasureAsync(client, endpoints, ProtocolType.Tcp, target.TcpFastOpen, cancellationToken);
            var udp = MeasureAsync(client, endpoints, ProtocolType.Udp, false, cancellationToken);
            await Task.WhenAll(tcp, udp);
            var (tcpOutcome, tcpLatency) = await tcp;
            var (udpOutcome, udpLatency) = await udp;
            return new(target.NodeId, target.EndpointVersion, target.CredentialHash, tcpOutcome, tcpLatency, udpOutcome, udpLatency);
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(ReportError(ex));
        }
    }

    private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
    {
        // A blocking system resolver may outlive the caller. Keep it off the pool serving other probes.
        return await Task.Factory.StartNew(() => (resolver ?? Dns.GetHostAddresses)(host), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).WaitAsync(options.Timeout, cancellationToken);
    }

    internal static ShadowsocksKey? CreateKey(ProbeTarget target)
    {
        bool aes2022 = target.Method is "2022-blake3-aes-128-gcm" or "2022-blake3-aes-256-gcm";
        if (!aes2022 && (target.IdentityPsks.Length != 0 || target.Method is not
            ("aes-128-gcm" or "aes-256-gcm" or "chacha20-ietf-poly1305" or "2022-blake3-chacha20-poly1305")))
            return null;

        string secret = target.IdentityPsks.Length == 0 ? target.Password : string.Join(':', target.IdentityPsks) + ":" + target.Password;
        try
        {
            return ShadowsocksKey.Create(target.Method, secret);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            return null;
        }
    }

    private async Task<(ProbeOutcome, int?)> MeasureAsync(ShadowsocksClient client, IPEndPoint[] endpoints,
        ProtocolType protocol, bool fastOpen, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            for (int i = 0; ; i++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var endpoint = endpoints[i];
                ProbeStream? stream = null;
                bool udpConnected = false;
                try
                {
                    using var socket = socketFactory?.Invoke(endpoint, protocol) ?? new Socket(endpoint.AddressFamily,
                        protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);
                    Mark(socket);
                    int latency;
                    if (protocol == ProtocolType.Tcp)
                    {
                        using (stream = new ProbeStream(socket, endpoint, fastOpen, logger))
                            latency = await TcpAsync(client, stream, timeout.Token);
                    }
                    else
                    {
                        await socket.ConnectAsync(endpoint, timeout.Token);
                        udpConnected = true;
                        latency = await UdpAsync(client, socket, timeout.Token);
                    }
                    timeout.Token.ThrowIfCancellationRequested();
                    return (ProbeOutcome.Success, latency);
                }
                catch (SocketException ex) when (IsLocalRouteError(ex) && i + 1 < endpoints.Length && !udpConnected && stream?.Committed != true)
                {
                    // Only a local failure before connecting or sending any data permits another address.
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return (ReportError(ex), null);
        }
    }

    private ProbeOutcome ReportError(Exception error)
    {
        var outcome = Classify(error);
        if (outcome == ProbeOutcome.LocalError)
        {
            var code = error.GetBaseException() is SocketException socket ? socket.SocketErrorCode.ToString() : error.GetType().Name;
            if (_loggedErrors.TryAdd(code, 0))
                logger.LogWarning("Probe {ProbeName} encountered a local error ({SocketErrorCode}).", options.Name, code);
        }
        return outcome;
    }

    private static bool IsLocalRouteError(SocketException error) =>
        error.SocketErrorCode is SocketError.NetworkUnreachable or SocketError.AddressFamilyNotSupported;

    internal static ProbeOutcome Classify(Exception error) => error switch
    {
        ShadowsocksException or CryptographicException or InvalidDataException or EndOfStreamException => ProbeOutcome.InvalidResponse,
        OperationCanceledException or TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } => ProbeOutcome.Timeout,
        SocketException
        {
            SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted
                or SocketError.HostUnreachable or SocketError.HostDown or SocketError.HostNotFound
                or SocketError.NoData or SocketError.NetworkReset or SocketError.Shutdown
        } => ProbeOutcome.ConnectFailed,
        IOException { InnerException: { } cause } => Classify(cause),
        _ => ProbeOutcome.LocalError,
    };

    private void Mark(Socket socket)
    {
        if (options.Fwmark == 0)
            return;
        // Raw socket options take the native SOL_SOCKET level and a native-endian uint.
        if (OperatingSystem.IsLinux())
            socket.SetRawSocketOption(1, 36, BitConverter.GetBytes(options.Fwmark)); // SO_MARK
        else if (OperatingSystem.IsFreeBSD())
            socket.SetRawSocketOption(0xffff, 0x1015, BitConverter.GetBytes(options.Fwmark)); // SO_USER_COOKIE
    }

    private async Task<int> TcpAsync(ShadowsocksClient client, ProbeStream network, CancellationToken cancellationToken)
    {
        byte[] query = DnsMessage.Query();
        byte[] frame = new byte[2 + query.Length];
        BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)query.Length);
        query.CopyTo(frame, 2);
        await using var stream = await client.ConnectAsync(network, options.DNSEndpoint, frame, cancellationToken);

        await stream.ReadExactlyAsync(frame.AsMemory(0, 2), cancellationToken);
        byte[] reply = new byte[BinaryPrimitives.ReadUInt16BigEndian(frame)];
        await stream.ReadExactlyAsync(reply, cancellationToken);
        if (!DnsMessage.IsReply(query, reply))
            throw new InvalidDataException();
        return (int)Stopwatch.GetElapsedTime(network.StartedAt).TotalMilliseconds;
    }

    private async Task<int> UdpAsync(ShadowsocksClient client, Socket socket, CancellationToken cancellationToken)
    {
        using var encoder = new ShadowsocksUdpEncoder(client);
        using var decoder = encoder.CreateResponseDecoder();
        byte[] query = DnsMessage.Query();
        using var owner = MemoryPool<byte>.Shared.Rent(ushort.MaxValue);
        var buffer = owner.Memory;
        SocketException? lastError = null;
        int length = encoder.Encode(options.DNSEndpoint, query, buffer.Span);
        long startedAt = Stopwatch.GetTimestamp();
        while (!cancellationToken.IsCancellationRequested)
        {
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            retry.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await socket.SendAsync(buffer[..length], retry.Token);
                while (!retry.IsCancellationRequested)
                {
                    int received = await socket.ReceiveAsync(buffer, retry.Token);
                    if (decoder.Decode(buffer[..received], out _, out var payload) == ShadowsocksError.None &&
                        DnsMessage.IsReply(query, payload.Span))
                        return (int)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                }
            }
            catch (SocketException ex) when (IsLocalRouteError(ex) || Classify(ex) == ProbeOutcome.ConnectFailed)
            {
                // A connected UDP socket may surface ICMP errors on either send or receive.
                lastError = ex;
                await Task.Delay(Timeout.InfiniteTimeSpan, retry.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (OperationCanceledException) when (retry.IsCancellationRequested)
            {
            }
            if (cancellationToken.IsCancellationRequested)
                break;
            // Keep the DNS ID, but generate a fresh encrypted packet on every attempt.
            length = encoder.Encode(options.DNSEndpoint, query, buffer.Span);
        }
        if (lastError is not null)
            throw lastError;
        throw new OperationCanceledException(cancellationToken);
    }
}
