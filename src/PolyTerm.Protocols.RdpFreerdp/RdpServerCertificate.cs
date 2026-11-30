using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>
/// Reads the certificate an RDP server presented into what <see cref="IHostKeyPolicy"/> decides on
/// (issue #350). The shim has FreeRDP leave certificates entirely to the app, so this is also where the
/// OS's trust store is asked about them.
/// </summary>
internal static class RdpServerCertificate
{
    /// <summary>The extended key usage for authenticating a TLS server.</summary>
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>Building a chain can mean downloading a missing intermediate; the user is waiting.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(5);

    /// <param name="pem">The server's certificate, then the chain it sent, as FreeRDP hands them over.</param>
    /// <param name="host">The server being connected to.</param>
    /// <param name="port">Its port.</param>
    /// <param name="trustedRoots">For tests: the only roots to trust, in place of the OS's.</param>
    /// <exception cref="CryptographicException"><paramref name="pem"/> holds no readable certificate.</exception>
    public static HostKeyInfo Read(ReadOnlySpan<byte> pem, string host, int port,
        X509Certificate2Collection? trustedRoots = null)
    {
        var certificates = new X509Certificate2Collection();
        try
        {
            certificates.ImportFromPem(Encoding.ASCII.GetString(pem));
            if (certificates.Count == 0)
                throw new CryptographicException("The server didn't present a certificate that could be read.");

            var leaf = certificates[0];
            return new HostKeyInfo
            {
                Host = host,
                Port = port,
                Algorithm = HostKeyInfo.TlsCertificateAlgorithm,
                FingerprintSha256 = Convert.ToBase64String(SHA256.HashData(leaf.RawData)),
                KeyBytes = leaf.RawData,
                IsSystemTrusted = IsTrustedFor(leaf, certificates, host, trustedRoots),
            };
        }
        finally
        {
            foreach (var certificate in certificates)
                certificate.Dispose();
        }
    }

    /// <summary>
    /// Whether <paramref name="leaf"/> names <paramref name="host"/> and chains to a trusted root. Revocation
    /// isn't checked, the same as .NET's own TLS client by default.
    /// </summary>
    private static bool IsTrustedFor(X509Certificate2 leaf, X509Certificate2Collection sent, string host,
        X509Certificate2Collection? trustedRoots)
    {
        // Only the subject alternative names count: a common name alone is what self-signed ones have.
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown || !leaf.MatchesHostname(host, allowCommonName: false))
            return false;

        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        chain.ChainPolicy.ExtraStore.AddRange(sent);
        chain.ChainPolicy.UrlRetrievalTimeout = DownloadTimeout;
        if (trustedRoots is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(trustedRoots);
        }

        try
        {
            return chain.Build(leaf);
        }
        finally
        {
            foreach (var element in chain.ChainElements)
                element.Certificate.Dispose();
        }
    }
}
