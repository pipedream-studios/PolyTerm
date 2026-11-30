using AwesomeAssertions;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>What the host-key policy is told about a key SSH.NET received, and which keys are asked for first.</summary>
public sealed class SshHostKeysTests
{
    // Throwaway public keys, with what `ssh-keygen -lf` prints for each (after "SHA256:").
    private const string Ed25519Key =
        "AAAAC3NzaC1lZDI1NTE5AAAAIMEjvOSt24pDXbXnKPPqDcMKMjy3DU69sBdRjz2IzPq2";
    private const string Ed25519Sha256 = "/ucH1B9e8/tr4YudU6cjZS/PoHnUkHd8Oxp9hpsFmjI";

    private const string RsaKey =
        "AAAAB3NzaC1yc2EAAAADAQABAAABgQDB/D9YazwZGQ8LXnN5El2zlQDx53bixt/LvdsEzyWn3UlC+cjn7GUvUsngGwP1LkvRroUYdWG16H9d" +
        "fLtzcUw+48FKrReTE+Ws/VU0B8mkrfKW1HoUmJeFrRBYMCbiWjHC/wAlGtjtjL2r27Jm5AeYPbU7S1AYNcg77lxsz4iwxoFBJfuiMSqsdD2n" +
        "b4wjbrrpRBnwPUss9ie8xpDURYcR8ifFyiECz2niu6PQifDgf4dqHEVv8oPSXmJlQZPO70OysXLKfof8DATAnWmXTMeCXAsxjBL7K37ibOEW" +
        "Gmh42DyC9sv7Srmk0PMn2BBBRBsXxVGZ8kRMi0zykS7PMa+VCf59hc6A4yLIpYAXyd0tvaOzLc48g0azzGht234eCxctb9454knDzZkILQyi" +
        "c1bURobe3m0xvFqEMDJYLs3RkxYeAHfziFs77TdXQOZQVRPlNDk78bcaGQWMZktmS1JfGd9wVRJ25vApFr/X3dfuxII493G3lJhsOjOFfl5F" +
        "fzM=";
    private const string RsaSha256 = "xO7pxcy/IVnTTsBlkRBLUHNPteVxgsDxmbik4Kan/Ek";

    private static ConnectionInfo NewConnectionInfo() => new("example.test", "user", new NoneAuthenticationMethod("user"));

    /// <summary>The arguments SSH.NET raises for <paramref name="publicKey"/>, negotiated as <paramref name="algorithm"/>.</summary>
    private static HostKeyEventArgs Received(string algorithm, string publicKey) =>
        new(NewConnectionInfo().HostKeyAlgorithms[algorithm](Convert.FromBase64String(publicKey)));

    /// <summary>Issue #431: SSH.NET's <c>FingerPrint</c>, which was saved as the SHA-256, is MD5.</summary>
    [Theory]
    [InlineData("ssh-ed25519", Ed25519Key, "ssh-ed25519", Ed25519Sha256)]
    [InlineData("rsa-sha2-512", RsaKey, "ssh-rsa", RsaSha256)]
    [InlineData("rsa-sha2-256", RsaKey, "ssh-rsa", RsaSha256)]
    public void Describe_GivesTheKeysTypeAndTheFingerprintSshKeygenPrints(
        string negotiated, string publicKey, string type, string sha256)
    {
        var key = SshHostKeys.Describe(Received(negotiated, publicKey), "example.test", 2222);

        key.Algorithm.Should().Be(type);
        key.FingerprintSha256.Should().Be(sha256);
        key.KeyBytes.Should().Equal(Convert.FromBase64String(publicKey));
        (key.Host, key.Port).Should().Be(("example.test", 2222));
    }

    /// <summary>The upgrade of an old record depends on this: it's what those versions saved.</summary>
    [Fact]
    public void LegacyMd5OfTheKeyBytes_IsWhatEarlierVersionsSaved()
    {
        var received = Received("ssh-ed25519", Ed25519Key);

        var saved = Convert.ToBase64String(received.FingerPrint);

        HostKeyFingerprint.LegacyMd5(received.HostKey).Should().Be(saved);
        HostKeyFingerprint.IsLegacyMd5(saved).Should().BeTrue();
        HostKeyFingerprint.IsLegacyMd5(received.FingerPrintSHA256).Should().BeFalse();
    }

    [Theory]
    [InlineData("rsa-sha2-256", "ssh-rsa")]
    [InlineData("rsa-sha2-512-cert-v01@openssh.com", "ssh-rsa")]
    [InlineData("ssh-rsa-cert-v01@openssh.com", "ssh-rsa")]
    [InlineData("ssh-ed25519-cert-v01@openssh.com", "ssh-ed25519")]
    [InlineData("ecdsa-sha2-nistp256", "ecdsa-sha2-nistp256")]
    public void SshKeyType_IgnoresTheSignatureAndTheCertificate(string algorithm, string type) =>
        HostKeyInfo.SshKeyType(algorithm).Should().Be(type);

    [Fact]
    public void PreferTrusted_PutsEveryNameForATrustedTypeFirst_KeepingTheirOrder()
    {
        var offered = NewConnectionInfo().HostKeyAlgorithms;
        var all = offered.Keys.ToList();
        string[] rsa = [.. all.Where(n => n.Contains("rsa", StringComparison.Ordinal))];

        // As an earlier version recorded it.
        SshHostKeys.PreferTrusted(offered, ["rsa-sha2-256"]);

        offered.Keys.Should().Equal([.. rsa, .. all.Except(rsa)]);
        rsa.Should().Contain(["rsa-sha2-512", "rsa-sha2-256", "ssh-rsa", "rsa-sha2-512-cert-v01@openssh.com"]);
    }

    [Fact]
    public void PreferTrusted_WithNothingSshOnRecord_ChangesNothing()
    {
        var offered = NewConnectionInfo().HostKeyAlgorithms;
        var all = offered.Keys.ToList();

        SshHostKeys.PreferTrusted(offered, [HostKeyInfo.TlsCertificateAlgorithm]);

        offered.Keys.Should().Equal(all);
    }
}
