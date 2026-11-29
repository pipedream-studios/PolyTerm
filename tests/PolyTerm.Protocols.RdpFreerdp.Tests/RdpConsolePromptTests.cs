using System.IO.Pipes;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// FreeRDP's own command-line callbacks prompt for credentials on stdin, which hangs a connect inside an
/// app (issue #409). These drive the real shim against a stand-in server that only gets as far as choosing
/// the security protocol (plus TLS for NLA) - far enough for FreeRDP to ask for credentials - and then
/// looks at whether the client carried on or gave up.
/// </summary>
public sealed class RdpConsolePromptTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private const int SentBytes = 9;
    private const byte NlaMessageStart = 0x30;

    private enum SecurityProtocol
    {
        Rdp = 0,
        Tls = 1,
        Nla = 2,
    }

    [Fact]
    public async Task Nla_WithABlankUsername_FailsWithoutPromptingOnStdin()
    {
        SkipIfNoShim();
        // An open pipe that nothing is ever written to: a console prompt would wait on it for good, where
        // a closed or /dev/null stdin would end the prompt at once and let this pass without the fix.
        using var stdin = SilentStdin.Redirect();

        var (sent, error) = await ConnectAsync(SecurityProtocol.Nla, username: "", password: "");

        // It may still send a goodbye packet on the way out.
        sent.Take(1).Should().NotEqual([NlaMessageStart], "with no credentials to offer, the client gives up instead of starting NLA");
        error.Message.Should().Contain("0x0002000B", "that's FreeRDP's \"connection cancelled\"");
    }

    [Fact]
    public async Task Nla_WithCredentials_StartsAuthenticating()
    {
        SkipIfNoShim();

        var (sent, _) = await ConnectAsync(SecurityProtocol.Nla, "someone", "not-a-real-password");

        sent.Take(1).Should().Equal([NlaMessageStart], "the first NLA message is an ASN.1 sequence");
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("someone", "")]
    [InlineData("someone", "not-a-real-password")]
    public async Task Tls_CarriesOnWithWhateverCredentialsThereAre(string username, string password)
    {
        SkipIfNoShim();

        var (sent, _) = await ConnectAsync(SecurityProtocol.Tls, username, password);

        sent.Take(2).Should().Equal([0x16, 0x03], "a TLS handshake follows");
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("someone", "not-a-real-password")]
    public async Task StandardRdpSecurity_CarriesOnWithWhateverCredentialsThereAre(string username, string password)
    {
        SkipIfNoShim();

        var (sent, _) = await ConnectAsync(SecurityProtocol.Rdp, username, password);

        // Past the TPKT length and X.224 data header. The first byte alone won't do: the goodbye packet a
        // client sends as it gives up starts the same way.
        sent.Skip(7).Should().Equal([0x7F, 0x65], "an MCS Connect Initial follows");
    }

    private static void SkipIfNoShim()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");
    }

    /// <summary>
    /// Connects to a stand-in server that picks <paramref name="protocol"/>. Returns the start of what the
    /// client sent after that (after the TLS handshake for NLA) - up to <see cref="SentBytes"/> bytes,
    /// none if it sent nothing more - and the error the connect ended with: it always fails, as the server
    /// goes no further.
    /// </summary>
    private static async Task<(byte[] Sent, InvalidOperationException Error)> ConnectAsync(
        SecurityProtocol protocol, string username, string password)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeAsync(listener, protocol, ct);

        using var channel = new RdpFreerdpFramebufferChannel();
        var connect = channel.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, username,
            password, domain: null, 1024, 768, [], shareClipboard: false, ct);

        var sent = await server.WaitAsync(Timeout, ct);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => connect.WaitAsync(Timeout, ct));
        return (sent, error);
    }

    private static async Task<byte[]> ServeAsync(TcpListener listener, SecurityProtocol protocol, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        // FreeRDP tries again once if the connection drops this early. Refuse that: left listening, the
        // retry would be accepted by the OS and then wait for an answer that never comes.
        listener.Stop();
        await using var stream = client.GetStream();

        // The client's X.224 Connection Request, in a TPKT header that carries the packet's length.
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        await stream.ReadExactlyAsync(new byte[((header[2] << 8) | header[3]) - header.Length], ct);

        // X.224 Connection Confirm carrying an RDP Negotiation Response that picks the protocol.
        byte[] confirm =
        [
            0x03, 0x00, 0x00, 0x13,
            0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
            0x02, 0x00, 0x08, 0x00, (byte)protocol, 0x00, 0x00, 0x00,
        ];
        await stream.WriteAsync(confirm, ct);

        if (protocol != SecurityProtocol.Nla)
            return await ReadStartAsync(stream, ct);

        using var certificate = CreateCertificate();
        await using var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
        return await ReadStartAsync(tls, ct);
    }

    private static async Task<byte[]> ReadStartAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[SentBytes];
        try
        {
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)
                .AsTask().WaitAsync(Timeout, ct);
            return buffer[..read];
        }
        catch (IOException)
        {
            return []; // the client reset the connection
        }
    }

    private static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Round-tripped through PFX because Windows can't serve TLS with a key that only exists in memory.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
    }

    /// <summary>
    /// Points the process's stdin at a pipe that stays open and empty until disposed. macOS and Linux only:
    /// does nothing on Windows.
    /// </summary>
    private sealed class SilentStdin : IDisposable
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Dup(int fd);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Dup2(int from, int to);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Close(int fd);

        private AnonymousPipeServerStream? _pipe;
        private int _original = -1;

        public static SilentStdin Redirect()
        {
            var redirect = new SilentStdin();
            if (OperatingSystem.IsWindows()) return redirect;

            // We hold the write end; the client handle is the read end's file descriptor.
            redirect._pipe = new AnonymousPipeServerStream(PipeDirection.Out);
            var readEnd = (int)redirect._pipe.ClientSafePipeHandle.DangerousGetHandle();
            redirect._original = LibC<Dup>("dup")(0);
            redirect._original.Should().BeGreaterThanOrEqualTo(0);
            LibC<Dup2>("dup2")(readEnd, 0).Should().Be(0);
            return redirect;
        }

        public void Dispose()
        {
            if (_original >= 0)
            {
                LibC<Dup2>("dup2")(_original, 0);
                LibC<Close>("close")(_original);
                _original = -1;
            }

            _pipe?.Dispose();
        }

        private static T LibC<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(
                NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), name));
    }
}
