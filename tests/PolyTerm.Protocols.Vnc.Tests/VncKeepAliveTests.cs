using System.Net.Sockets;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>That each system accepts the settings that make it notice a server that vanished (issue #900).</summary>
public sealed class VncKeepAliveTests
{
    [Fact]
    public void Enable_SetsTheProbesAndTheLimitOnResending()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        VncKeepAlive.Enable(socket);

        socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive).Should().NotBe(0);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime).Should().Be(30);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval).Should().Be(10);
        socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount).Should().Be(3);

        if (OperatingSystem.IsLinux()) Raw(VncKeepAlive.LinuxTcpUserTimeout).Should().Be(VncKeepAlive.GiveUpAfterSeconds * 1000);
        if (OperatingSystem.IsMacOS()) Raw(VncKeepAlive.MacTcpRxtConnDropTime).Should().Be(VncKeepAlive.GiveUpAfterSeconds);

        int Raw(int option)
        {
            var value = new byte[sizeof(int)];
            socket.GetRawSocketOption(VncKeepAlive.IpProtoTcp, option, value);
            return BitConverter.ToInt32(value);
        }
    }
}
