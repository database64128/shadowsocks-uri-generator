using Microsoft.Extensions.Logging;
using Shadowsocks.Crypto;
using Shadowsocks.Protocol;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Probing;

internal sealed class NodeProbe(ProbeOptions options, ILogger logger)
{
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
            if (!IPAddress.TryParse(target.Host, out var address))
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lookup.CancelAfter(options.Timeout);
                address = (await Dns.GetHostAddressesAsync(target.Host, lookup.Token)).FirstOrDefault();
                if (address is null)
                    return Failure(ProbeOutcome.ConnectFailed);
            }

            var endpoint = new IPEndPoint(address, target.Port);
            var tcp = MeasureAsync(token => TcpAsync(client, endpoint, target.TcpFastOpen, token), cancellationToken);
            var udp = MeasureAsync(token => UdpAsync(client, endpoint, token), cancellationToken);
            await Task.WhenAll(tcp, udp);
            var (tcpOutcome, tcpLatency) = await tcp;
            var (udpOutcome, udpLatency) = await udp;
            return new(target.NodeId, target.EndpointVersion, target.CredentialHash, tcpOutcome, tcpLatency, udpOutcome, udpLatency);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Never include key material, host names or exception messages in the log.
            logger.LogWarning("Could not test node {NodeId} ({Type}).", target.NodeId, ex.GetType().Name);
            return Failure(Classify(ex));
        }
    }

    internal static ShadowsocksKey? CreateKey(ProbeTarget target)
    {
        bool aes2022 = target.Method is "2022-blake3-aes-128-gcm" or "2022-blake3-aes-256-gcm";
        if (!aes2022 && (target.IdentityPsks.Length != 0 || target.Method is not
            ("aes-128-gcm" or "aes-256-gcm" or "chacha20-ietf-poly1305" or "2022-blake3-chacha20-poly1305")))
            return null;

        string secret = target.IdentityPsks.Length == 0 ? target.Password : string.Join(':', target.IdentityPsks) + ":" + target.Password;
        return ShadowsocksKey.Create(target.Method, secret);
    }

    private async Task<(ProbeOutcome, int?)> MeasureAsync(Func<CancellationToken, Task<int>> probe, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);
        try
        {
            int latency = await probe(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return (ProbeOutcome.Success, latency);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var outcome = Classify(ex);
            if (outcome == ProbeOutcome.LocalError)
                logger.LogWarning("Local probe error ({Type}).", ex.GetType().Name);
            return (outcome, null);
        }
    }

    internal static ProbeOutcome Classify(Exception error) => error switch
    {
        ShadowsocksException or CryptographicException or InvalidDataException or EndOfStreamException => ProbeOutcome.InvalidResponse,
        OperationCanceledException or TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } => ProbeOutcome.Timeout,
        SocketException
        {
            SocketErrorCode: SocketError.ConnectionRefused or SocketError.ConnectionReset or SocketError.ConnectionAborted
                or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.HostDown or SocketError.HostNotFound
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

    private async Task<int> TcpAsync(ShadowsocksClient client, IPEndPoint endpoint, bool fastOpen, CancellationToken cancellationToken)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        Mark(socket);
        using var network = new ProbeStream(socket, endpoint, fastOpen, logger);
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

    private async Task<int> UdpAsync(ShadowsocksClient client, IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        using var socket = new Socket(endpoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        Mark(socket);
        await socket.ConnectAsync(endpoint, cancellationToken);
        using var encoder = new ShadowsocksUdpEncoder(client);
        using var decoder = encoder.CreateResponseDecoder();
        byte[] query = DnsMessage.Query();
        using var owner = MemoryPool<byte>.Shared.Rent(ushort.MaxValue);
        var buffer = owner.Memory;
        long startedAt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int length = encoder.Encode(options.DNSEndpoint, query, buffer.Span);
            if (startedAt == 0)
                startedAt = Stopwatch.GetTimestamp();
            await socket.SendAsync(buffer[..length], cancellationToken);
            using var retry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            retry.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                while (!retry.IsCancellationRequested)
                {
                    int received = await socket.ReceiveAsync(buffer, retry.Token);
                    if (decoder.Decode(buffer[..received], out _, out var payload) == ShadowsocksError.None &&
                        DnsMessage.IsReply(query, payload.Span))
                        return (int)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Keep the DNS ID, but generate a fresh encrypted packet on every attempt.
            }
        }
    }
}
