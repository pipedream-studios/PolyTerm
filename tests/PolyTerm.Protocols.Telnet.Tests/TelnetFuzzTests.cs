using System.Net;
using System.Net.Sockets;
using System.Reflection;
using AwesomeAssertions;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.Protocols.Telnet.Tests;

/// <summary>
/// Telnet data from a server (issue #770): no exception, and the text that is left is the same however the data was split
/// into packets.
/// </summary>
public sealed class TelnetFuzzTests(ITestOutputHelper output)
{
    [Fact]
    public void Commands_split_between_packets()
    {
        using var pair = new Pair();

        // An escaped 0xFF: this used to throw, and end the session.
        pair.Process([65, 0xFF]).Should().Equal(65);
        pair.Process([0xFF, 66]).Should().Equal(0xFF, 66);

        // WILL ECHO, a byte at a time: the option used to show as text.
        pair.Process([0xFF]).Should().BeEmpty();
        pair.Process([0xFB]).Should().BeEmpty();
        pair.Process([1]).Should().BeEmpty();

        // The inside of a subnegotiation, too.
        pair.Process([0xFF, 0xFA, 24]).Should().BeEmpty();
        pair.Process([.. "hidden"u8]).Should().BeEmpty();
        pair.Process([0xFF, 0xF0, 67]).Should().Equal(67);
    }

    [Fact]
    public void Incoming_data()
    {
        using var pair = new Pair();
        byte[][] samples = [[0xFF, 0xFD, 24, 0xFF, 0xFB, 1, .. "login: "u8, 0xFF, 0xFA, 24, 1, 65, 66, 0xFF, 0xF0, .. "ok\r\n"u8, 0xFF, 0xFF, 0xFF, 0xF9, 65]];
        Fuzzer.Run("Telnet data", samples, 20_000, bytes =>
        {
            byte[] end = [0xFF, 0xF0, 0xFF, 0xF0, 65];
            var whole = pair.Process(bytes);
            pair.Process(end); // Back to plain data, whatever state that left it in.
            var parts = new List<byte>();
            var random = new Random(bytes.Length);
            try
            {
                for (var at = 0; at < bytes.Length;)
                {
                    var size = Math.Min(random.Next(1, 6), bytes.Length - at);
                    parts.AddRange(pair.Process(bytes[at..(at + size)]));
                    at += size;
                }
            }
            finally
            {
                pair.Process(end);
            }
            parts.Should().Equal(whole);
            return true;
        }, output, maxLength: 256);
    }

    /// <summary>A channel connected to a server that throws away what it is sent.</summary>
    private sealed class Pair : IDisposable
    {
        private readonly Socket _server;
        private readonly TelnetTerminalChannel _channel;
        private readonly Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> _process;

        public Pair()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Connect(listener.LocalEndpoint);
            _server = listener.AcceptSocket();
            // The replies have to go somewhere.
            _ = Task.Run(() =>
            {
                try { new NetworkStream(_server).CopyTo(Stream.Null); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } // the test is over
            }, CancellationToken.None);
            _channel = new TelnetTerminalChannel(socket);
            _process = typeof(TelnetTerminalChannel).GetMethod("ProcessIncoming", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>>(_channel);
        }

        public byte[] Process(byte[] bytes) => _process(bytes).ToArray();

        public void Dispose()
        {
            _channel.Dispose();
            _server.Dispose();
        }
    }
}
