using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Probing;

/// <summary>Connects on the first encrypted write so Fast Open can send it with the SYN.</summary>
internal sealed class ProbeStream(Socket socket, IPEndPoint endpoint, bool fastOpen, ILogger logger) : Stream
{
    private static int _warned;
    private NetworkStream? _stream;
    public long StartedAt { get; private set; }
    public bool Committed { get; private set; }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_stream is null)
        {
            bool sendOnConnect = fastOpen && TryEnableFastOpen();
            StartedAt = Stopwatch.GetTimestamp();
            if (sendOnConnect)
                buffer = buffer[(await ConnectAsync(buffer, cancellationToken))..];
            else
                await socket.ConnectAsync(endpoint, cancellationToken);
            Committed = true;
            _stream = new NetworkStream(socket);
        }
        if (!buffer.IsEmpty)
            await _stream.WriteAsync(buffer, cancellationToken);
    }

    private bool TryEnableFastOpen()
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.FastOpen, true);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or UnauthorizedAccessException or SocketException
        {
            SocketErrorCode: SocketError.ProtocolOption or SocketError.OperationNotSupported or SocketError.ProtocolNotSupported
                or SocketError.AccessDenied or SocketError.InvalidArgument
        } or SocketException { NativeErrorCode: 1 }) // EPERM
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                logger.LogWarning("TCP Fast Open is unavailable on this host. Using ordinary TCP.");
            return false;
        }
    }

    private async Task<int> ConnectAsync(ReadOnlyMemory<byte> firstWrite, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var args = new SocketAsyncEventArgs { RemoteEndPoint = endpoint };
        args.SetBuffer(firstWrite.ToArray(), 0, firstWrite.Length);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        args.Completed += (_, _) => completed.SetResult();
        if (socket.ConnectAsync(args))
        {
            using var registration = cancellationToken.Register(() => Socket.CancelConnectAsync(args));
            await completed.Task;
        }
        cancellationToken.ThrowIfCancellationRequested();
        Committed = args.BytesTransferred > 0;
        if (args.SocketError != SocketError.Success)
            throw new SocketException((int)args.SocketError);
        return Math.Min(args.BytesTransferred, firstWrite.Length);
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _stream!.ReadAsync(buffer, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _stream?.Dispose();
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
