using System.Net.Sockets;

namespace ShadowsocksUriGenerator.Probing;

internal static class SocketMark
{
    public static void Validate(ProbeOptions[] probes, Action<Socket, uint>? apply = null)
    {
        foreach (var probe in probes)
        {
            if (probe.Fwmark == 0)
                continue;
            try
            {
                using var socket = new Socket(SocketType.Dgram, ProtocolType.Udp);
                (apply ?? Apply)(socket, probe.Fwmark);
            }
            catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException or NotSupportedException)
            {
                string code = ex is SocketException socket ? socket.SocketErrorCode.ToString() : ex.GetType().Name;
                string hint = OperatingSystem.IsFreeBSD() ? "Check permission to set SO_USER_COOKIE."
                    : "SO_MARK requires CAP_NET_RAW on Linux 5.17+ or CAP_NET_ADMIN.";
                throw new InvalidDataException($"Probe {probe.Name} cannot set Fwmark ({code}). {hint}");
            }
        }
    }

    public static void Apply(Socket socket, uint mark)
    {
        if (mark == 0)
            return;
        // Raw socket options take the native SOL_SOCKET level and a native-endian uint.
        if (OperatingSystem.IsLinux())
            socket.SetRawSocketOption(1, 36, BitConverter.GetBytes(mark)); // SO_MARK
        else if (OperatingSystem.IsFreeBSD())
            socket.SetRawSocketOption(0xffff, 0x1015, BitConverter.GetBytes(mark)); // SO_USER_COOKIE
        else
            throw new PlatformNotSupportedException();
    }
}
