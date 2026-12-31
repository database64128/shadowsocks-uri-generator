using Shadowsocks.Crypto;
using Shadowsocks.Protocol;
using ShadowsocksUriGenerator.Probing;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace ShadowsocksUriGenerator.Tests;

/// <summary>Answers root NS queries on a loopback Shadowsocks node without contacting a resolver.</summary>
internal sealed class TestProbeNode : IDisposable
{
    private readonly TcpListener _listener;
    private readonly ShadowsocksKey _key;
    private readonly ShadowsocksKey? _identity;
    private readonly ShadowsocksServer _server;
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));

    public ProbeTarget Target { get; }
    public UdpClient Udp { get; private set; }
    public int Connections { get; private set; }
    public bool Pending => _listener.Pending();
    public CancellationToken Token => _deadline.Token;

    public TestProbeNode(string method = "aes-256-gcm", bool identity = false)
    {
        int size = method.Contains("128") ? 16 : 32;
        string Psk() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(size));
        string password = method.StartsWith("2022-") ? Psk() : "test-password";
        _key = ShadowsocksKey.Create(method, password);
        string[] psks = identity ? [Psk()] : [];
        if (identity)
        {
            _identity = ShadowsocksKey.Create(method, psks[0]);
            _server = new ShadowsocksServer(_identity, new Dictionary<string, ShadowsocksKey> { ["user"] = _key });
        }
        else
            _server = new ShadowsocksServer(_key);
        (_listener, Udp) = Bind();
        var endpoint = (IPEndPoint)_listener.LocalEndpoint;
        Target = new(Guid.NewGuid(), 7, new string('a', 64), "127.0.0.1", endpoint.Port, false, method, password, psks);
    }

    private static (TcpListener, UdpClient) Bind()
    {
        // The TCP port chosen by the OS may already be taken for UDP.
        for (int attempt = 1; ; attempt++)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                return (listener, new UdpClient((IPEndPoint)listener.LocalEndpoint));
            }
            catch (SocketException ex) when (attempt < 10 && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                listener.Dispose();
            }
            catch
            {
                listener.Dispose();
                throw;
            }
        }
    }

    public void CloseTcp() => _listener.Stop();

    public void ReopenUdp() => Udp = new UdpClient((IPEndPoint)_listener.LocalEndpoint);

    public async Task TcpAsync(bool corrupt = false, bool mismatch = false, Task? wait = null)
    {
        using var tcp = await _listener.AcceptTcpClientAsync(Token);
        Connections++;
        using var network = tcp.GetStream();
        await using var stream = await _server.AcceptAsync(network, Token);
        byte[] frame = new byte[19];
        await stream.ReadExactlyAsync(frame, Token);
        await Assert.That(BinaryPrimitives.ReadUInt16BigEndian(frame)).IsEqualTo((ushort)17);
        await CheckQueryAsync(stream.Destination, frame.AsMemory(2));
        if (wait is not null)
            await wait.WaitAsync(Token);
        if (corrupt)
        {
            await network.WriteAsync(new byte[256], Token);
            return;
        }
        frame[4] |= 0x80;
        frame[5] = 5; // REFUSED still proves connectivity.
        if (mismatch)
            frame[2] ^= 1;
        await stream.WriteAsync(frame, Token);
    }

    public async Task UdpAsync(bool dropFirst = false, bool onlyInvalid = false)
    {
        using var decoder = new ShadowsocksUdpDecoder(_server);
        var packet = await Udp.ReceiveAsync(Token);
        byte[] original = [.. packet.Buffer];
        await Assert.That(decoder.Decode(packet.Buffer, out var destination, out var payload)).IsEqualTo(ShadowsocksError.None);
        await CheckQueryAsync(destination, payload);
        byte[] reply = payload.ToArray();
        using var encoder = decoder.CreateResponseEncoder();
        byte[] buffer = new byte[ushort.MaxValue];

        async Task SendAsync()
        {
            int length = encoder.Encode(destination, reply, buffer);
            await Udp.SendAsync(buffer.AsMemory(0, length), packet.RemoteEndPoint, Token);
        }

        if (dropFirst)
        {
            var next = await Udp.ReceiveAsync(Token);
            await Assert.That(next.Buffer.SequenceEqual(original)).IsFalse();
            await Assert.That(decoder.Decode(next.Buffer, out _, out var second)).IsEqualTo(ShadowsocksError.None);
            await Assert.That(second.Span.SequenceEqual(reply)).IsTrue();
        }
        if (dropFirst || onlyInvalid)
        {
            await Udp.SendAsync(new byte[4], packet.RemoteEndPoint, Token);
            await SendAsync(); // Not a response.
            reply[2] |= 0x80;
            reply[0] ^= 1;
            await SendAsync(); // Wrong ID.
            reply[0] ^= 1;
            reply[14] = 1;
            await SendAsync(); // Wrong question.
            if (onlyInvalid)
                return;
            reply[14] = 2;
            await Task.Delay(100, Token);
        }
        reply[2] |= 0x80;
        await SendAsync();
    }

    private static async Task CheckQueryAsync(ShadowsocksAddress destination, ReadOnlyMemory<byte> query)
    {
        await Assert.That(destination.ToEndPoint()).IsEqualTo(new DnsEndPoint("dns.invalid", 53));
        await Assert.That(query.Span[2..].SequenceEqual(new byte[] { 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 1 })).IsTrue();
    }

    public void Dispose()
    {
        _deadline.Cancel();
        _listener.Dispose();
        Udp.Dispose();
        _key.Dispose();
        _identity?.Dispose();
        _deadline.Dispose();
    }
}
