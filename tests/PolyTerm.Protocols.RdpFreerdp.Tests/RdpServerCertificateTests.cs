using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// Reading a server's certificate, and when the trust store vouches for it (issue #350). The tests make
/// their own CA and trust it in place of the OS's roots. Needs no shim.
/// </summary>
public sealed class RdpServerCertificateTests : IDisposable
{
    private const string Host = "rdp.example.test";
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    private static readonly DateTimeOffset Yesterday = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset Tomorrow = DateTimeOffset.UtcNow.AddDays(1);

    private readonly List<IDisposable> _disposables = [];
    private readonly X509Certificate2 _root;

    public RdpServerCertificateTests() => _root = CreateAuthority("CN=PolyTerm test root", issuer: null);

    public void Dispose()
    {
        foreach (var disposable in _disposables)
            disposable.Dispose();
    }

    [Fact]
    public void TheServersOwnCertificate_IsTheOneFingerprinted()
    {
        using var leaf = CreateServer(_root, Host);

        // As FreeRDP sends it: the certificate, then the chain, which repeats it.
        var key = Read(Host, leaf, leaf, _root);

        key.Host.Should().Be(Host);
        key.Port.Should().Be(3389);
        key.Algorithm.Should().Be(HostKeyInfo.TlsCertificateAlgorithm);
        key.FingerprintSha256.Should().Be(Convert.ToBase64String(SHA256.HashData(leaf.RawData)));
        key.KeyBytes.Should().Equal(leaf.RawData);
    }

    [Fact]
    public void FromATrustedAuthority_ForThisHost_IsSystemTrusted()
    {
        using var leaf = CreateServer(_root, Host);

        Read(Host, leaf).IsSystemTrusted.Should().BeTrue();
    }

    [Fact]
    public void AnIpAddressTheCertificateNames_IsSystemTrusted()
    {
        using var leaf = CreateServer(_root, "192.0.2.10");

        Read("192.0.2.10", leaf).IsSystemTrusted.Should().BeTrue();
    }

    [Fact]
    public void AnIntermediateTheServerSends_CompletesTheChain()
    {
        using var intermediate = CreateAuthority("CN=PolyTerm test intermediate", _root);
        using var leaf = CreateServer(intermediate, Host);

        Read(Host, leaf, leaf, intermediate).IsSystemTrusted.Should().BeTrue();
    }

    [Fact]
    public void ForAnotherHost_IsNot()
    {
        using var leaf = CreateServer(_root, "other.example.test");

        Read(Host, leaf).IsSystemTrusted.Should().BeFalse();
    }

    [Fact]
    public void NamingTheHostOnlyInItsCommonName_IsNot()
    {
        using var leaf = CreateServer(_root, Host, alternativeName: false);

        Read(Host, leaf).IsSystemTrusted.Should().BeFalse();
    }

    [Fact]
    public void Expired_IsNot()
    {
        using var leaf = CreateServer(_root, Host, notAfter: DateTimeOffset.UtcNow.AddHours(-1));

        Read(Host, leaf).IsSystemTrusted.Should().BeFalse();
    }

    [Fact]
    public void MeantForSomethingElse_IsNot()
    {
        using var leaf = CreateServer(_root, Host, usage: ClientAuthentication);

        Read(Host, leaf).IsSystemTrusted.Should().BeFalse();
    }

    [Fact]
    public void FromAnAuthorityTheOsDoesNotKnow_IsNot()
    {
        using var leaf = CreateServer(_root, Host);

        // The OS's own roots this time, which don't include the test's.
        var key = RdpServerCertificate.Read(Pem(leaf, _root), Host, 3389);

        key.IsSystemTrusted.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a certificate")]
    public void SomethingThatIsNotACertificate_Throws(string text)
    {
        var read = () => RdpServerCertificate.Read(Encoding.ASCII.GetBytes(text), Host, 3389);

        read.Should().Throw<CryptographicException>();
    }

    private HostKeyInfo Read(string host, X509Certificate2 leaf, params X509Certificate2[] chain) =>
        RdpServerCertificate.Read(Pem(chain.Length == 0 ? [leaf] : [leaf, .. chain]), host, 3389,
            new X509Certificate2Collection(_root));

    private static byte[] Pem(params X509Certificate2[] certificates) =>
        // FreeRDP's text ends with a NUL.
        Encoding.ASCII.GetBytes(string.Join("\n", certificates.Select(c => c.ExportCertificatePem())) + "\n\0");

    private X509Certificate2 CreateAuthority(string name, X509Certificate2? issuer)
    {
        var key = Keep(RSA.Create(2048));
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        if (issuer is null)
            return Keep(request.CreateSelfSigned(Yesterday.AddDays(-1), Tomorrow.AddDays(1)));

        using var certificate = request.Create(issuer, Yesterday, Tomorrow, RandomNumberGenerator.GetBytes(8));
        return Keep(certificate.CopyWithPrivateKey(key));
    }

    private X509Certificate2 CreateServer(X509Certificate2 issuer, string host, bool alternativeName = true,
        string usage = ServerAuthentication, DateTimeOffset? notAfter = null)
    {
        var key = Keep(RSA.Create(2048));
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        if (alternativeName)
        {
            var names = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(host, out var address))
                names.AddIpAddress(address);
            else
                names.AddDnsName(host);
            request.CertificateExtensions.Add(names.Build());
        }

        return request.Create(issuer, Yesterday, notAfter ?? Tomorrow, RandomNumberGenerator.GetBytes(8));
    }

    private T Keep<T>(T disposable)
        where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }
}
