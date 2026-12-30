using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Renci.SshNet;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Which auth methods <see cref="SshSession.ChooseWhatIsSetAsync"/> offers for a resolved credential. Nothing is
/// connected to, so these need no real sshd and run on every platform.
/// </summary>
public sealed class BuildAuthMethodsTests : IDisposable
{
    private static readonly Type[] KeyOnly = [typeof(PrivateKeyAuthenticationMethod)];
    private static readonly Type[] PasswordOnly = [typeof(PasswordAuthenticationMethod), typeof(KeyboardInteractiveAuthenticationMethod)];
    private static readonly Type[] KeyAndPassword = [.. KeyOnly, .. PasswordOnly];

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
    internal const string EncryptedKeyPassphrase = "test-passphrase";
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

    private string WriteLockedKey()
    {
        var path = Path.Combine(_tempDir, "locked");
        File.WriteAllText(path, TestEncryptedEd25519Key);
        return path;
    }

    private static Dictionary<string, JsonElement> KeyFileSetting(string path) =>
        new() { ["privateKeyPath"] = JsonSerializer.SerializeToElement(path) };

    private Dictionary<string, JsonElement> SettingsWithKeyFile(string fileName, string content)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, content);
        return KeyFileSetting(path);
    }

    private static CredentialMaterial Secret(string secret) => new() { Username = "alice", Secret = Encoding.UTF8.GetBytes(secret) };

    private static TypedKeyPassphrases Typed(string path, string? passphrase)
    {
        var typed = new TypedKeyPassphrases();
        typed.Set(path, passphrase);
        return typed;
    }

    /// <param name="saved">Set to say that <paramref name="cred"/> is a typed login, and this is the connection's own.</param>
    private async Task<SshSession.SignIn?> ChooseAsync(
        CredentialMaterial? cred, Dictionary<string, JsonElement> settings, TypedKeyPassphrases? typed = null,
        Func<CredentialMaterial?>? saved = null, SshAgentClient? agent = null) =>
        await SshSession.ChooseWhatIsSetAsync("alice", cred, settings, saved is null ? null : _ => Task.FromResult(saved()), typed,
            new SshUserKeys(agent, Path.Combine(_tempDir, "no-default-keys")), NullLogger.Instance, TestContext.Current.CancellationToken);

    private static IEnumerable<Type> Offered(SshSession.SignIn? signIn) => signIn!.Methods.Select(m => m.GetType());

    /// <summary>Issue #283: a Bitwarden SSH Key item resolves to a private key and no password, so only public-key auth is offered.</summary>
    [Fact]
    public async Task PrivateKeyOnlyCredential_OffersOnlyPublicKeyAuth()
    {
        using var credential = new CredentialMaterial { PrivateKey = Encoding.UTF8.GetBytes(TestEd25519Key) };

        var signIn = await ChooseAsync(credential, []);

        signIn!.Methods.Should().ContainSingle().Which.Should().BeOfType<PrivateKeyAuthenticationMethod>()
            .Which.Username.Should().Be("alice");
    }

    [Fact]
    public async Task PasswordOnlyCredential_OffersPasswordAndKeyboardInteractive_ButNoPublicKey() =>
        Offered(await ChooseAsync(Secret("pw"), [])).Should().Equal(PasswordOnly);

    [Fact]
    public async Task KeyFileAndPassword_OffersPublicKeyAndPasswordAuth() =>
        Offered(await ChooseAsync(Secret("account-password"), SettingsWithKeyFile("id_ed25519", TestEd25519Key)))
            .Should().Equal(KeyAndPassword);

    /// <summary>The password may be enough by itself, so the passphrase is only asked for once the server has refused it.</summary>
    [Fact]
    public async Task LockedKeyFile_WithTheAccountPassword_OffersThePassword_AndRemembersTheKey()
    {
        var path = WriteLockedKey();

        var signIn = await ChooseAsync(Secret("account-password"), KeyFileSetting(path));

        Offered(signIn).Should().Equal(PasswordOnly);
        signIn!.LockedKey.Should().Be(path);
    }

    /// <summary>Decided on issue #858: it's the passphrase, so the server never gets it.</summary>
    [Fact]
    public async Task LockedKeyFile_WithItsPassphraseSaved_OffersOnlyTheKey()
    {
        var path = WriteLockedKey();

        var signIn = await ChooseAsync(Secret(EncryptedKeyPassphrase), KeyFileSetting(path));

        Offered(signIn).Should().Equal(KeyOnly);
        signIn!.KeyFileAlone.Should().Be(path);
        signIn.LockedKey.Should().BeNull();
    }

    [Fact]
    public async Task LockedKeyFile_WithNothingElseSet_AsksForThePassphrase()
    {
        var path = WriteLockedKey();
        var act = () => ChooseAsync(cred: null, KeyFileSetting(path));

        var ex = (await act.Should().ThrowAsync<KeyPassphraseNeededException>()).Which;

        ex.KeyPath.Should().Be(path);
        ex.Reason.Should().Be($"The key file {path} needs a passphrase.");
        ex.Message.Should().Contain("SSH agent", "an AI agent or the CLI can't be asked, so the message says what to do");
    }

    [Fact]
    public async Task LockedKeyFile_WithATypedPassphrase_OffersTheKey_AndASavedPasswordToo()
    {
        var path = WriteLockedKey();
        var typed = Typed(path, EncryptedKeyPassphrase);

        Offered(await ChooseAsync(cred: null, KeyFileSetting(path), typed)).Should().Equal(KeyOnly);
        Offered(await ChooseAsync(Secret("account-password"), KeyFileSetting(path), typed)).Should().Equal(KeyAndPassword);
    }

    [Fact]
    public async Task WrongTypedPassphrase_AsksAgain()
    {
        var path = WriteLockedKey();
        var act = () => ChooseAsync(cred: null, KeyFileSetting(path), Typed(path, "wrong"));

        (await act.Should().ThrowAsync<KeyPassphraseNeededException>()).Which.Reason.Should().Be($"That passphrase didn't unlock {path}.");
    }

    [Fact]
    public async Task SkippedKeyFile_IsNotAskedForAgain()
    {
        var path = WriteLockedKey();

        var alone = await ChooseAsync(cred: null, KeyFileSetting(path), Typed(path, null));
        alone!.Methods.Should().BeEmpty();
        alone.NothingLeft.Should().Contain(path);

        var withPassword = await ChooseAsync(Secret("account-password"), KeyFileSetting(path), Typed(path, null));
        Offered(withPassword).Should().Equal(PasswordOnly);
        withPassword!.LockedKey.Should().BeNull();
    }

    /// <summary>For a server that wants both: the saved login has the passphrase, and the user has typed the account's password.</summary>
    [Fact]
    public async Task TypedLogin_StillUnlocksTheKeyWithTheSavedPassphrase()
    {
        var saved = Secret(EncryptedKeyPassphrase);

        Offered(await ChooseAsync(Secret("typed-password"), KeyFileSetting(WriteLockedKey()), saved: () => saved)).Should().Equal(KeyAndPassword);

        saved.Secret.Should().OnlyContain(b => b == 0, "it's cleared once the key is open");
    }

    /// <summary>The login dialog asks for the account's password, so that's what it is, even if the two are the same.</summary>
    [Fact]
    public async Task TypedLogin_IsSentEvenIfItWouldUnlockTheKey()
    {
        var path = WriteLockedKey();

        var signIn = await ChooseAsync(Secret(EncryptedKeyPassphrase), KeyFileSetting(path), saved: () => null);

        Offered(signIn).Should().Equal(PasswordOnly);
        signIn!.LockedKey.Should().Be(path);
    }

    [Fact]
    public async Task TypedLogin_SurvivesAVaultThatCantBeRead() =>
        Offered(await ChooseAsync(Secret("typed-password"), KeyFileSetting(WriteLockedKey()),
            saved: () => throw new VaultUnavailableException(VaultProblem.Locked, "locked"))).Should().Equal(PasswordOnly);

    [Fact]
    public async Task LockedKeyFile_WhoseKeyTheAgentHolds_UsesTheAgent()
    {
        var unlocked = new PrivateKeyFile(new MemoryStream(Encoding.ASCII.GetBytes(TestEncryptedEd25519Key)), EncryptedKeyPassphrase);
        await using var agent = new FakeSshAgent(unlocked);
        var settings = KeyFileSetting(WriteLockedKey());

        Offered(await ChooseAsync(cred: null, settings, agent: agent.Client)).Should().Equal(KeyOnly);
        Offered(await ChooseAsync(Secret("account-password"), settings, agent: agent.Client)).Should().Equal(KeyAndPassword);
    }

    /// <summary>SSH.NET doesn't say that one of these needs a passphrase: it fails to decrypt it.</summary>
    [Fact]
    public async Task LockedPkcs8KeyFile_AsksToo_AndOpens()
    {
        using var rsa = RSA.Create(2048);
        var settings = SettingsWithKeyFile("pkcs8", rsa.ExportEncryptedPkcs8PrivateKeyPem("pkcs8-passphrase",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        var path = settings["privateKeyPath"].GetString()!;

        await FluentActions.Awaiting(() => ChooseAsync(cred: null, settings)).Should().ThrowAsync<KeyPassphraseNeededException>();
        Offered(await ChooseAsync(cred: null, settings, Typed(path, "pkcs8-passphrase"))).Should().Equal(KeyOnly);
    }

    private Dictionary<string, JsonElement> SettingsWithMissingKeyFile() => KeyFileSetting(Path.Combine(_tempDir, "no-such-key"));

    /// <summary>Issue #194: it used to be skipped without a word.</summary>
    [Fact]
    public async Task MissingKeyFile_WithNothingElseSet_IsReported() =>
        await FluentActions.Awaiting(() => ChooseAsync(cred: null, SettingsWithMissingKeyFile()))
            .Should().ThrowAsync<FileNotFoundException>().WithMessage("Key file not found: *no-such-key");

    /// <summary>Decided on issue #194: a connection whose password works keeps working if its key file goes away.</summary>
    [Fact]
    public async Task MissingKeyFile_WithAPassword_OffersThePassword() =>
        Offered(await ChooseAsync(Secret("account-password"), SettingsWithMissingKeyFile())).Should().Equal(PasswordOnly);

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task BlankKeyPath_CountsAsNotSet(string path) =>
        (await ChooseAsync(cred: null, KeyFileSetting(path))).Should().BeNull();
}
