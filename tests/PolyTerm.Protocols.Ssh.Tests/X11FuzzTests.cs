using System.Buffers.Binary;
using System.Text;
using AwesomeAssertions;
using PolyTerm.Protocols.Ssh.X11;
using PolyTerm.Tests.Fuzzing;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Damaged X11 data (issue #770): the first packet of a forwarded connection, which the server sends, and the local
/// Xauthority file. Neither parser may throw.
/// </summary>
public sealed class X11FuzzTests(ITestOutputHelper output)
{
    private const string Protocol = "MIT-MAGIC-COOKIE-1";
    private static readonly byte[] s_fake = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
    private static readonly byte[] s_real = [.. Enumerable.Range(101, 16).Select(i => (byte)i)];

    [Fact]
    public void First_packets()
    {
        Fuzzer.Run("X11 first packets", [Packet(bigEndian: true), Packet(bigEndian: false)], 8000, bytes =>
        {
            var before = (byte[])bytes.Clone();
            var sent = X11ConnectionSetupRewriter.TryRewriteCookie(bytes, s_fake, s_real);
            bytes.Should().Equal(before, "the packet that came in isn't changed");
            sent.Should().HaveSameCount(bytes);
            // The real cookie only ever takes the place of the fake one.
            return !sent.AsSpan().SequenceEqual(bytes);
        }, output, [Protocol, "\0", "\u0001\u0002\u0003\u0004"]);

        static byte[] Packet(bool bigEndian)
        {
            var packet = new byte[12 + 20 + 16 + 4];
            packet[0] = bigEndian ? (byte)'B' : (byte)'l';
            Write(2, 11);
            Write(6, Protocol.Length);
            Write(8, s_fake.Length);
            Encoding.ASCII.GetBytes(Protocol).CopyTo(packet, 12);
            s_fake.CopyTo(packet, 32);
            return packet;

            void Write(int at, int value)
            {
                if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(at), (ushort)value);
                else BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(at), (ushort)value);
            }
        }
    }

    [Fact]
    public void Xauthority_files()
    {
        var file = new List<byte>();
        foreach (var display in new[] { "10", "0" })
        {
            file.AddRange([0x01, 0x00]);
            foreach (var field in new[] { Encoding.ASCII.GetBytes("host"), Encoding.ASCII.GetBytes(display), Encoding.ASCII.GetBytes(Protocol), s_real })
            {
                file.AddRange([(byte)(field.Length >> 8), (byte)field.Length]);
                file.AddRange(field);
            }
        }

        Fuzzer.Run("Xauthority files", [[.. file]], 8000, bytes =>
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return XauthCookieStore.ReadCookie(stream, 0) is not null;
        }, output, [Protocol, "\0", "0"]);
    }
}
