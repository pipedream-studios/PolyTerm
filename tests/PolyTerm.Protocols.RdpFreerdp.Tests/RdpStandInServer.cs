using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// The opening of an RDP server's side of a connect, for tests that run the real shim against a socket on
/// loopback: choosing the security protocol, plus TLS.
/// </summary>
internal static class RdpStandInServer
{
    internal enum SecurityProtocol
    {
        Rdp = 0,
        Tls = 1,
        Nla = 2,
    }

    public static void SkipIfNoShim()
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");
    }

    /// <summary>Reads the client's X.224 Connection Request, in a TPKT header that carries the packet's length.</summary>
    public static async Task ReadConnectionRequestAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        await stream.ReadExactlyAsync(new byte[((header[2] << 8) | header[3]) - header.Length], ct);
    }

    /// <summary>Sends an X.224 Connection Confirm carrying an RDP Negotiation Response that picks <paramref name="protocol"/>.</summary>
    public static async Task ConfirmAsync(Stream stream, SecurityProtocol protocol, CancellationToken ct)
    {
        byte[] confirm =
        [
            0x03, 0x00, 0x00, 0x13,
            0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
            0x02, 0x00, 0x08, 0x00, (byte)protocol, 0x00, 0x00, 0x00,
        ];
        await stream.WriteAsync(confirm, ct);
    }

    /// <summary>The server's end of the TLS handshake, with a throwaway certificate. Disposes <paramref name="stream"/> along with the result.</summary>
    public static async Task<SslStream> StartTlsAsync(Stream stream, CancellationToken ct)
    {
        using var certificate = CreateCertificate();
        return await StartTlsAsync(stream, certificate, ct);
    }

    /// <summary>The same, presenting <paramref name="certificate"/>.</summary>
    public static async Task<SslStream> StartTlsAsync(Stream stream, X509Certificate2 certificate, CancellationToken ct)
    {
        var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
        return tls;
    }

    /// <summary>Plays the server up to the client's MCS Connect Initial, which carries its settings, such as
    /// the static channels it wants and its keyboard layout. Returned without the TPKT header.</summary>
    public static async Task<byte[]> ReadConnectInitialAsync(TcpListener listener, CancellationToken ct)
    {
        // FreeRDP may reconnect to retry with another security protocol, so keep serving until one gets that far.
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            var stream = client.GetStream();
            try
            {
                await ReadConnectionRequestAsync(stream, ct);
                await ConfirmAsync(stream, SecurityProtocol.Tls, ct);
                await using var tls = await StartTlsAsync(stream, ct);
                var connectInitial = await ReadPacketAsync(tls, ct);
                // Before hanging up, so that FreeRDP's retry is refused rather than left waiting.
                listener.Stop();
                return connectInitial;
            }
            catch (IOException)
            {
                // The client dropped this attempt.
            }
        }
    }

    /// <summary>One TPKT packet: a 4-byte header whose last two bytes are the total length.</summary>
    private static async Task<byte[]> ReadPacketAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var body = new byte[((header[2] << 8) | header[3]) - header.Length];
        await stream.ReadExactlyAsync(body, ct);
        return body;
    }

    /// <summary>A policy that trusts any certificate, for tests that are about something else.</summary>
    public static IHostKeyPolicy TrustAny { get; } = new FixedPolicy();

    private sealed class FixedPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    public static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Round-tripped through PFX because Windows can't serve TLS with a key that only exists in memory.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), password: null);
    }
}
