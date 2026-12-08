using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// A minimal, hand-rolled RFB (RFB 3.8) server — just enough of the real wire protocol for
/// <c>MarcusW.VncClient</c>'s real client implementation to successfully negotiate a connection and
/// receive one crafted framebuffer update, so tests can verify PolyTerm's actual decoded output
/// against known input bytes without needing a real VNC server. Same fake-server technique already
/// used for Telnet's real-server verification, applied to RFB's specific handshake.
/// Security type "None" by default, or "VNC Authentication" (type 2) when <see cref="RequiredPassword"/>
/// is set; one rectangle (Raw by default, or Tight JPEG when <see cref="TightJpegPayload"/> is set).
/// </summary>
internal sealed class FakeRfbServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly int _width;
    private readonly int _height;
    private readonly byte[] _pixelRgb; // one R,G,B triple, repeated for every pixel in the crafted rectangle
    private Task? _acceptTask;
    private IReadOnlyList<int>? _clientEncodings;
    private int _challengeResponseReceived;

    public int Port { get; }

    /// <summary>
    /// When set, the server offers only VNC Authentication (security type 2) and verifies the client's
    /// 16-byte DES challenge response against this password (RFC 6143 §7.2.2).
    /// </summary>
    public string? RequiredPassword { get; init; }

    /// <summary>True if the client sent a 16-byte VNC Authentication challenge response.</summary>
    public bool ChallengeResponseReceived => Volatile.Read(ref _challengeResponseReceived) != 0;

    /// <summary>
    /// Encodings advertised by the client's <c>SetEncodings</c> message, if one arrived during the
    /// post-handshake burst.
    /// </summary>
    public IReadOnlyList<int>? ClientEncodings => Volatile.Read(ref _clientEncodings);

    /// <summary>
    /// When set, the framebuffer update uses Tight encoding (7) with JPEG compression (0x90) carrying
    /// these exact JPEG bytes instead of a Raw pixel rectangle (issue #371).
    /// </summary>
    public byte[]? TightJpegPayload { get; init; }

    /// <summary>
    /// What the server does once it has sent its framebuffer update, given the connection and that
    /// update's bytes (to send again). The connection closes when this returns. Left unset, the server
    /// just keeps the connection open briefly.
    /// </summary>
    public Func<NetworkStream, byte[], CancellationToken, Task>? AfterUpdate { get; init; }

    public FakeRfbServer(int width, int height, (byte R, byte G, byte B) pixel)
    {
        _width = width;
        _height = height;
        _pixelRgb = [pixel.R, pixel.G, pixel.B];

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public void Start(CancellationToken ct) => _acceptTask = RunAsync(ct);

    private async Task RunAsync(CancellationToken ct)
    {
        using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        using var stream = client.GetStream();

        // 1. ProtocolVersion handshake
        await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), ct).ConfigureAwait(false);
        await ReadExactAsync(stream, 12, ct).ConfigureAwait(false); // client's version string, unused

        // 2. Security negotiation: "VNC Authentication" (type 2) when RequiredPassword is set, else "None" (type 1)
        if (RequiredPassword is { } expectedPassword)
        {
            await stream.WriteAsync(new byte[] { 1, 2 }, ct).ConfigureAwait(false);
            await ReadExactAsync(stream, 1, ct).ConfigureAwait(false); // client's chosen type (2)

            var challenge = new byte[16];
            for (var i = 0; i < challenge.Length; i++)
                challenge[i] = (byte)(i + 1);
            await stream.WriteAsync(challenge, ct).ConfigureAwait(false);

            var response = await ReadExactAsync(stream, 16, ct).ConfigureAwait(false);
            Volatile.Write(ref _challengeResponseReceived, 1);

            var expectedResponse = EncryptVncChallenge(challenge, expectedPassword);
            if (!response.AsSpan().SequenceEqual(expectedResponse))
            {
                // 3. SecurityResult = 1 (failed) + RFB 3.8 reason string
                var reason = Encoding.UTF8.GetBytes("Authentication failed");
                var fail = new List<byte>();
                fail.AddRange(BigEndianU32(1));
                fail.AddRange(BigEndianU32((uint)reason.Length));
                fail.AddRange(reason);
                await stream.WriteAsync(fail.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            await stream.WriteAsync(new byte[] { 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        }
        else
        {
            await stream.WriteAsync(new byte[] { 1, 1 }, ct).ConfigureAwait(false);
            await ReadExactAsync(stream, 1, ct).ConfigureAwait(false); // client's chosen type, unused

            // 3. SecurityResult — required even for "None" under RFB 3.8
            await stream.WriteAsync(new byte[] { 0, 0, 0, 0 }, ct).ConfigureAwait(false);
        }

        // 4. ClientInit
        await ReadExactAsync(stream, 1, ct).ConfigureAwait(false); // shared-flag, unused

        // 5. ServerInit — standard 32bpp true-color format: R at bit-shift 16, G at 8, B at 0,
        // little-endian, no real alpha (depth 24, the classic "default" VNC server pixel format).
        var serverInit = new List<byte>();
        serverInit.AddRange(BigEndianU16((ushort)_width));
        serverInit.AddRange(BigEndianU16((ushort)_height));
        serverInit.Add(32);              // bits-per-pixel
        serverInit.Add(24);              // depth
        serverInit.Add(0);               // big-endian-flag = false
        serverInit.Add(1);               // true-color-flag = true
        serverInit.AddRange(BigEndianU16(255)); // red-max
        serverInit.AddRange(BigEndianU16(255)); // green-max
        serverInit.AddRange(BigEndianU16(255)); // blue-max
        serverInit.Add(16);              // red-shift
        serverInit.Add(8);               // green-shift
        serverInit.Add(0);               // blue-shift
        serverInit.AddRange(new byte[] { 0, 0, 0 }); // padding
        var name = Encoding.ASCII.GetBytes("test");
        serverInit.AddRange(BigEndianU32((uint)name.Length));
        serverInit.AddRange(name);
        await stream.WriteAsync(serverInit.ToArray(), ct).ConfigureAwait(false);

        // 6. Wait for the client's post-connect message burst (SetPixelFormat/SetEncodings/
        // FramebufferUpdateRequest) — content is ignored; Raw encoding is a mandatory baseline
        // every RFB client must support, so replying with it is always valid regardless of what
        // encodings the client declared support for.
        //
        // MarcusW.VncClient's own RfbMessageSender writes each queued message as a separate call
        // (see its ThreadWorker — one dequeue+WriteToTransport per loop iteration, not batched), so
        // the burst can legitimately arrive as more than one TCP segment rather than coalescing into
        // whatever this server's first ReadAsync happens to catch. A single one-shot read here was a
        // real, timing-dependent bug: on a fast, idle machine the whole burst is essentially always
        // already sitting in the socket buffer by the time this read runs, but under enough
        // scheduling delay for the sender loop's later writes (exactly the kind of contention a
        // shared CI runner has and a local dev box doesn't) this could read only the first fragment
        // and reply prematurely, before the client had even finished sending its own handshake tail —
        // a plausible mechanism for issue #22's CI-only hang, now closed off by settling before
        // proceeding rather than racing whichever fragment arrives first.
        var drain = new byte[4096];
        var received = new List<byte>();
        var n = await stream.ReadAsync(drain, ct).ConfigureAwait(false);
        for (var i = 0; i < n; i++) received.Add(drain[i]);
        await Task.Delay(200, ct).ConfigureAwait(false);
        while (client.Available > 0)
        {
            n = await stream.ReadAsync(drain, ct).ConfigureAwait(false);
            for (var i = 0; i < n; i++) received.Add(drain[i]);
        }

        if (TryParseSetEncodings(received, out var encodings))
            Volatile.Write(ref _clientEncodings, encodings);

        // 7. FramebufferUpdate: one rectangle, either Tight JPEG (when TightJpegPayload is supplied)
        // or Raw encoding with every pixel the same known R/G/B.
        var update = new List<byte> { 0, 0 }; // message-type=0, padding
        update.AddRange(BigEndianU16(1)); // number-of-rectangles
        update.AddRange(BigEndianU16(0)); // x
        update.AddRange(BigEndianU16(0)); // y
        update.AddRange(BigEndianU16((ushort)_width));
        update.AddRange(BigEndianU16((ushort)_height));

        if (TightJpegPayload is { } jpeg)
        {
            update.AddRange(BigEndianU32(7)); // encoding-type = Tight
            update.Add(0x90);                 // compression control: bit 7 + bit 4 = JPEG compression
            WriteCompactLength(update, jpeg.Length);
            update.AddRange(jpeg);
        }
        else
        {
            update.AddRange(BigEndianU32(0)); // encoding-type = Raw

            for (var i = 0; i < _width * _height; i++)
            {
                // Server's declared format: R<<16 | G<<8 | B, written little-endian (byte0=B,1=G,2=R,3=pad).
                update.Add(_pixelRgb[2]); // B
                update.Add(_pixelRgb[1]); // G
                update.Add(_pixelRgb[0]); // R
                update.Add(0);           // padding byte (unused in a 24-depth/32bpp format)
            }
        }

        var updateBytes = update.ToArray();
        await stream.WriteAsync(updateBytes, ct).ConfigureAwait(false);

        if (AfterUpdate is not null)
        {
            await AfterUpdate(stream, updateBytes, ct).ConfigureAwait(false);
            return;
        }

        // Keep the connection open briefly so the client has time to process the update before the
        // test disposes everything — the client-side read loop runs on its own background thread.
        await Task.Delay(500, ct).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct).ConfigureAwait(false);
            if (n == 0) throw new IOException("Client closed the connection during handshake.");
            read += n;
        }
        return buffer;
    }

    /// <summary>RFB 3.8 / RFC 6143 §7.2.2 VNC Authentication: DES-ECB over the 16-byte challenge using the 8-byte bit-reversed password key.</summary>
    private static byte[] EncryptVncChallenge(byte[] challenge, string password)
    {
        var key = new byte[8];
        var raw = Encoding.ASCII.GetBytes(password);
        for (var i = 0; i < Math.Min(raw.Length, 8); i++)
            key[i] = ReverseBits(raw[i]);

#pragma warning disable CA5351 // DES is mandated by the RFB VNC Authentication protocol (RFC 6143 §7.2.2)
        using var des = DES.Create();
#pragma warning restore CA5351
        des.Key     = key;
        des.Mode    = CipherMode.ECB;
        des.Padding = PaddingMode.None;
        using var encryptor = des.CreateEncryptor();
        return encryptor.TransformFinalBlock(challenge, 0, challenge.Length);
    }

    private static byte ReverseBits(byte value)
    {
        byte reversed = 0;
        for (var i = 0; i < 8; i++)
        {
            reversed = (byte)((reversed << 1) | (value & 1));
            value >>= 1;
        }
        return reversed;
    }

    private static byte[] BigEndianU16(ushort value) => [(byte)(value >> 8), (byte)value];

    private static byte[] BigEndianU32(uint value) =>
        [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    /// <summary>Encodes a Tight compact length (1 to 3 bytes, 7 bits per byte, MSB continuation flag).</summary>
    private static void WriteCompactLength(List<byte> target, int length)
    {
        target.Add((byte)((length & 0x7F) | (length >= 0x80 ? 0x80 : 0)));
        if (length >= 0x80)
        {
            target.Add((byte)(((length >> 7) & 0x7F) | (length >= 0x4000 ? 0x80 : 0)));
            if (length >= 0x4000)
                target.Add((byte)((length >> 14) & 0xFF));
        }
    }

    /// <summary>
    /// Scans the client's post-handshake bytes for a <c>SetEncodings</c> message (type 2, padding 0,
    /// uint16 count, count × big-endian int32). Walks message-by-message from the start of the burst
    /// for the standard client messages (<c>SetPixelFormat</c> = 0, <c>SetEncodings</c> = 2,
    /// <c>FramebufferUpdateRequest</c> = 3) so a coincidence in another message's payload can't match.
    /// </summary>
    private static bool TryParseSetEncodings(List<byte> bytes, out IReadOnlyList<int> encodings)
    {
        var i = 0;
        while (i < bytes.Count)
        {
            switch (bytes[i])
            {
                case 0: // SetPixelFormat: 20 bytes
                    i += 20;
                    break;
                case 2: // SetEncodings: 4 + 4*count bytes
                    if (i + 4 > bytes.Count) { encodings = []; return false; }
                    var count = (bytes[i + 2] << 8) | bytes[i + 3];
                    if (i + 4 + count * 4 > bytes.Count) { encodings = []; return false; }
                    var list = new int[count];
                    for (var k = 0; k < count; k++)
                    {
                        var o = i + 4 + k * 4;
                        list[k] = (bytes[o] << 24) | (bytes[o + 1] << 16) | (bytes[o + 2] << 8) | bytes[o + 3];
                    }
                    encodings = list;
                    return true;
                case 3: // FramebufferUpdateRequest: 10 bytes
                    i += 10;
                    break;
                default:
                    encodings = [];
                    return false;
            }
        }
        encodings = [];
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (IOException) { } // listener stopped mid-accept/read — expected on teardown
        }
    }
}
