using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using PolyTerm.Engine;
using Renci.SshNet;
using Renci.SshNet.Common;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Which auth methods <see cref="SshSession.BuildAuthMethods"/> offers for a resolved credential. Pure logic,
/// so these need no real sshd and run on every platform.
/// </summary>
public sealed class BuildAuthMethodsTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("polyterm-auth-methods").FullName;

    /// <summary>A throwaway, passphrase-less Ed25519 key in OpenSSH format, the shape Bitwarden stores SSH Key items in. Used for nothing else.</summary>
    internal const string TestEd25519Key = """
        -----BEGIN OPENSSH PRIVATE KEY-----
        b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW
        QyNTUxOQAAACBcuuYFMeOWWNHGHEh6Vw3iYSqF9USjEQ6XtdE1HM8b9AAAAIgHGPqQBxj6
        kAAAAAtzc2gtZWQyNTUxOQAAACBcuuYFMeOWWNHGHEh6Vw3iYSqF9USjEQ6XtdE1HM8b9A
        AAAEAVwQV8eM1eVq+mA+u96QpCRNH/kcw83Yg8xOuZJsGoEFy65gUx45ZY0cYcSHpXDeJh
        KoX1RKMRDpe10TUczxv0AAAAAAECAwQF
        -----END OPENSSH PRIVATE KEY-----

        """;

    /// <summary>A throwaway Ed25519 key encrypted with <see cref="EncryptedKeyPassphrase"/>. Used for nothing else.</summary>
    private const string EncryptedKeyPassphrase = "test-passphrase";
    internal const string TestEncryptedEd25519Key = """
        -----BEGIN OPENSSH PRIVATE KEY-----
        b3BlbnNzaC1rZXktdjEAAAAACmFlczI1Ni1jdHIAAAAGYmNyeXB0AAAAGAAAABBAUaMbWW
        WVloizrryhblP9AAAAGAAAAAEAAAAzAAAAC3NzaC1lZDI1NTE5AAAAIIWzvXyonomc1f/k
        nn991w5zFhD+lsuC2R9BnBGcUdFKAAAAkJ/M8+nml0IgxTja8OpBrHgEe2H2vb+ZuSsyfF
        JAQYy6z2I4J4RxGluisWxgYpjh93MRbXa5nEUuPE/bAPHJvygNsMwzxfwGpQyvgH51pPPn
        ZV8WmGQ+zJf7B8aOl0dowhUSa9k/Nb5SEcgSdEHao8fcOg4gSkFUiOdViFPUA9zze2chWn
        lAIoncOl+inSp7eQ==
        -----END OPENSSH PRIVATE KEY-----

        """;

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    private Dictionary<string, JsonElement> SettingsWithKeyFile(string fileName, string content)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, content);
        return new Dictionary<string, JsonElement>
        {
            ["privateKeyPath"] = JsonSerializer.SerializeToElement(path),
        };
    }

    /// <summary>Issue #283: a Bitwarden SSH Key item resolves to a private key and no password, so only public-key auth is offered.</summary>
    [Fact]
    public void PrivateKeyOnlyCredential_OffersOnlyPublicKeyAuth()
    {
        using var credential = new CredentialMaterial { PrivateKey = Encoding.UTF8.GetBytes(TestEd25519Key) };

        var methods = SshSession.BuildAuthMethods("deploy", credential, new Dictionary<string, JsonElement>()).ToList();

        methods.Should().ContainSingle().Which.Should().BeOfType<PrivateKeyAuthenticationMethod>()
            .Which.Username.Should().Be("deploy");
    }

    [Fact]
    public void PasswordOnlyCredential_OffersPasswordAndKeyboardInteractive_ButNoPublicKey()
    {
        using var credential = new CredentialMaterial { Username = "root", Secret = Encoding.UTF8.GetBytes("pw") };

        var methods = SshSession.BuildAuthMethods("root", credential, new Dictionary<string, JsonElement>()).ToList();

        methods.Select(m => m.GetType()).Should().Equal(typeof(PasswordAuthenticationMethod), typeof(KeyboardInteractiveAuthenticationMethod));
    }

    [Fact]
    public void KeyFileAndPassword_OffersPublicKeyAndPasswordAuth()
    {
        var settings = SettingsWithKeyFile("id_ed25519", TestEd25519Key);
        using var credential = new CredentialMaterial { Username = "alice", Secret = Encoding.UTF8.GetBytes("account-password") };

        var methods = SshSession.BuildAuthMethods("alice", credential, settings).ToList();

        methods.Select(m => m.GetType()).Should().Equal(
            typeof(PrivateKeyAuthenticationMethod),
            typeof(PasswordAuthenticationMethod),
            typeof(KeyboardInteractiveAuthenticationMethod));
    }

    [Fact]
    public void EncryptedKeyFile_WithDifferentSecret_SkipsKeyAndOffersPasswordAuth()
    {
        var settings = SettingsWithKeyFile("id_ed25519_enc", TestEncryptedEd25519Key);
        using var credential = new CredentialMaterial { Username = "alice", Secret = Encoding.UTF8.GetBytes("account-password") };

        var methods = SshSession.BuildAuthMethods("alice", credential, settings).ToList();

        methods.Select(m => m.GetType()).Should().Equal(
            typeof(PasswordAuthenticationMethod),
            typeof(KeyboardInteractiveAuthenticationMethod));
    }

    [Fact]
    public void EncryptedKeyFile_WithMatchingPassphrase_OffersPublicKeyAndPasswordAuth()
    {
        var settings = SettingsWithKeyFile("id_ed25519_enc_ok", TestEncryptedEd25519Key);
        using var credential = new CredentialMaterial { Username = "alice", Secret = Encoding.UTF8.GetBytes(EncryptedKeyPassphrase) };

        var methods = SshSession.BuildAuthMethods("alice", credential, settings).ToList();

        methods.Select(m => m.GetType()).Should().Equal(
            typeof(PrivateKeyAuthenticationMethod),
            typeof(PasswordAuthenticationMethod),
            typeof(KeyboardInteractiveAuthenticationMethod));
    }

    [Fact]
    public void EncryptedKeyFile_WithNoSecret_SaysItNeedsAPassphrase()
    {
        var settings = SettingsWithKeyFile("id_ed25519_enc_nopass", TestEncryptedEd25519Key);

        var act = () => SshSession.BuildAuthMethods("alice", cred: null, settings);

        act.Should().Throw<SshConnectException>().WithMessage("*id_ed25519_enc_nopass needs a passphrase*")
            .WithInnerException<SshPassPhraseNullOrEmptyException>();
    }

    private Dictionary<string, JsonElement> SettingsWithMissingKeyFile() =>
        new() { ["privateKeyPath"] = JsonSerializer.SerializeToElement(Path.Combine(_tempDir, "no-such-key")) };

    /// <summary>Issue #194: it used to be skipped without a word.</summary>
    [Fact]
    public void MissingKeyFile_WithNothingElseSet_IsReported()
    {
        var act = () => SshSession.BuildAuthMethods("alice", cred: null, SettingsWithMissingKeyFile());

        act.Should().Throw<FileNotFoundException>().WithMessage("Key file not found: *no-such-key");
    }

    /// <summary>Decided on issue #194: a connection whose password works keeps working if its key file goes away.</summary>
    [Fact]
    public void MissingKeyFile_WithAPassword_OffersThePassword()
    {
        using var credential = new CredentialMaterial { Username = "alice", Secret = Encoding.UTF8.GetBytes("account-password") };

        var methods = SshSession.BuildAuthMethods("alice", credential, SettingsWithMissingKeyFile());

        methods.Select(m => m.GetType()).Should().Equal(
            typeof(PasswordAuthenticationMethod),
            typeof(KeyboardInteractiveAuthenticationMethod));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankKeyPath_CountsAsNotSet(string path) =>
        SshSession.BuildAuthMethods("alice", cred: null, new() { ["privateKeyPath"] = JsonSerializer.SerializeToElement(path) })
            .Should().BeEmpty();
}
