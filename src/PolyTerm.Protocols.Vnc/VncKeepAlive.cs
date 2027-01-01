using System.Net.Sockets;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// Makes the system notice a server that vanished without closing the connection: the network went away, or
/// the machine lost power (issue #900). An idle desktop sends nothing, so without this it's never noticed.
/// </summary>
internal static class VncKeepAlive
{
    /// <summary>About how long the server can go without answering before the connection counts as lost.</summary>
    internal const int GiveUpAfterSeconds = 60;

    internal const int IpProtoTcp = 6;
    internal const int LinuxTcpUserTimeout = 18;      // TCP_USER_TIMEOUT, in milliseconds
    internal const int MacTcpRxtConnDropTime = 0x80;  // TCP_RXT_CONNDROPTIME, in seconds

    public static void Enable(Socket socket)
    {
        // Probes, for a connection with nothing waiting to be acknowledged: after 30 s, then 3 at 10 s.
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);

        // There are no probes while sent data is unacknowledged, such as a mouse movement. Linux and macOS keep
        // resending that for many minutes unless told otherwise. Windows gives up much sooner by itself.
        if (OperatingSystem.IsLinux())
            socket.SetRawSocketOption(IpProtoTcp, LinuxTcpUserTimeout, BitConverter.GetBytes(GiveUpAfterSeconds * 1000));
        else if (OperatingSystem.IsMacOS())
            socket.SetRawSocketOption(IpProtoTcp, MacTcpRxtConnDropTime, BitConverter.GetBytes(GiveUpAfterSeconds));
    }
}
