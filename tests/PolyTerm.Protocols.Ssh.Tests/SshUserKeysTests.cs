using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Renci.SshNet;
using Renci.SshNet.Security;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// The keys offered when a connection has no login set (issue #194), from a fake agent and a folder standing in for
/// <c>~/.ssh</c>. The last few sign in to a real server and only run on Windows (<see cref="FakeSshServer"/>).
/// </summary>
public sealed class SshUserKeysTests : IDisposable
{
    private readonly string _keyDirectory = Directory.CreateTempSubdirectory("polyterm-user-keys").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try { Directory.Delete(_keyDirectory, recursive: true); }
        catch { }
    }

    private static string NewRsaPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportRSAPrivateKeyPem();
    }

    private static string NewEcdsaPem()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return ecdsa.ExportECPrivateKeyPem();
    }

    private static PrivateKeyFile Key(string pem) => new(new MemoryStream(Encoding.ASCII.GetBytes(pem)));

    private void WriteKeyFile(string name, string content) => File.WriteAllText(Path.Combine(_keyDirectory, name), content);

    private Task<SshUserKeys.Offer> FindAsync(SshAgentClient? agent) =>
        new SshUserKeys(agent, _keyDirectory).FindAsync(NullLogger.Instance, Ct);

    private static List<HostAlgorithm> Algorithms(SshUserKeys.Offer offer) =>
        [.. offer.Sources.SelectMany(s => s.HostKeyAlgorithms)];

    [Theory]
    [InlineData("/run/user/1000/agent", false, "/run/user/1000/agent")]
    [InlineData("", false, null)]
    [InlineData(null, false, null)]
    [InlineData(null, true, "openssh-ssh-agent")]
    [InlineData("/tmp/ssh-XXXX/agent.123", true, "openssh-ssh-agent")] // Git Bash
    [InlineData(@"\\.\pipe\my-agent", true, "my-agent")]
    [InlineData("//./pipe/my-agent", true, "my-agent")]
    public void AgentEndpoint_IsTheOneSshWouldUse(string? authSock, bool isWindows, string? expected) =>
        SshAgentClient.EndpointFor(authSock, isWindows).Should().Be(expected);

    [Fact]
    public async Task AgentKeysComeFirst_ThenDefaultFiles_WithoutRepeats()
    {
        var inBoth = NewEcdsaPem();
        var agentOnly = NewEcdsaPem();
        await using var agent = new FakeSshAgent(Key(agentOnly), Key(inBoth));
        WriteKeyFile("id_ecdsa", inBoth);
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEd25519Key);
        WriteKeyFile("some_other_key", NewEcdsaPem());

        var offer = await FindAsync(agent.Client);

        offer.KeyCount.Should().Be(3);
        Algorithms(offer).Select(a => Convert.ToBase64String(a.Data)).Should().Equal(
            new[] { agentOnly, inBoth, BuildAuthMethodsTests.TestEd25519Key }
                .Select(k => Convert.ToBase64String(Key(k).HostKeyAlgorithms.First().Data)));
    }

    /// <summary>OpenSSH hangs up after six refused attempts, so an RSA key's other algorithms wait until every key has had a turn.</summary>
    [Fact]
    public async Task EveryKeyGetsATurn_BeforeRsaKeysTryTheirOlderAlgorithms()
    {
        await using var agent = new FakeSshAgent(Key(NewRsaPem()), Key(NewEcdsaPem()));
        WriteKeyFile("id_rsa", NewRsaPem());

        Algorithms(await FindAsync(agent.Client)).Select(a => a.Name).Should().Equal(
            "rsa-sha2-512", "ecdsa-sha2-nistp256", "rsa-sha2-512",
            "rsa-sha2-256", "rsa-sha2-256",
            "ssh-rsa", "ssh-rsa");
    }

    [Theory]
    [InlineData("rsa-sha2-512", 4u)]
    [InlineData("rsa-sha2-256", 2u)]
    [InlineData("ssh-rsa", 0u)]
    public async Task AgentIsAskedForTheHashTheAlgorithmNeeds(string algorithm, uint expectedFlags)
    {
        await using var agent = new FakeSshAgent(Key(NewRsaPem()));

        var signature = Algorithms(await FindAsync(agent.Client)).Single(a => a.Name == algorithm).Sign([1, 2, 3]);

        agent.LastFlags.Should().Be(expectedFlags);
        Encoding.ASCII.GetString(signature, 4, algorithm.Length).Should().Be(algorithm);
    }

    [Fact]
    public async Task LockedAndDamagedKeyFiles_AreLeftOut()
    {
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEncryptedEd25519Key);
        WriteKeyFile("id_ecdsa", "not a key");
        WriteKeyFile("id_rsa", NewRsaPem());

        var offer = await FindAsync(agent: null);

        offer.KeyCount.Should().Be(1);
        offer.LockedFiles.Should().Equal(Path.Combine(_keyDirectory, "id_ed25519"));
    }

    /// <summary>The usual set-up: the file has a passphrase, and the agent holds the key unlocked.</summary>
    [Fact]
    public async Task LockedKeyFile_WhoseKeyTheAgentHolds_IsNotReportedAsLocked()
    {
        var ed25519 = new PrivateKeyFile(
            new MemoryStream(Encoding.ASCII.GetBytes(BuildAuthMethodsTests.TestEncryptedEd25519Key)), BuildAuthMethodsTests.EncryptedKeyPassphrase);
        using var rsa = RSA.Create(2048);
        var rsaKey = Key(rsa.ExportRSAPrivateKeyPem());
        await using var agent = new FakeSshAgent(ed25519, rsaKey);
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEncryptedEd25519Key); // has its public key in the clear
        WriteKeyFile("id_rsa", rsa.ExportEncryptedPkcs8PrivateKeyPem("x", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        WriteKeyFile("id_rsa.pub", $"ssh-rsa {Convert.ToBase64String(rsaKey.HostKeyAlgorithms.First().Data)} me@here\n");

        (await FindAsync(agent.Client)).LockedFiles.Should().BeEmpty();
    }

    /// <summary>The agent's keys were refused before the user was asked, so they mustn't use up the server's patience again.</summary>
    [Fact]
    public async Task KeyFileTheUserUnlocked_ComesFirst()
    {
        await using var agent = new FakeSshAgent(Key(NewEcdsaPem()));
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEncryptedEd25519Key);
        var typed = new TypedKeyPassphrases();
        typed.Set(Path.Combine(_keyDirectory, "id_ed25519"), BuildAuthMethodsTests.EncryptedKeyPassphrase);

        var offer = await new SshUserKeys(agent.Client, _keyDirectory).FindAsync(NullLogger.Instance, Ct, typed);

        Algorithms(offer).Select(a => a.Name).Should().Equal("ssh-ed25519", "ecdsa-sha2-nistp256");
        offer.LockedFiles.Should().BeEmpty();
    }

    [Fact]
    public async Task SkippedKeyFile_IsNotLeftToAskAbout()
    {
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEncryptedEd25519Key);
        var typed = new TypedKeyPassphrases();
        typed.Set(Path.Combine(_keyDirectory, "id_ed25519"), null);

        var offer = await new SshUserKeys(agent: null, _keyDirectory).FindAsync(NullLogger.Instance, Ct, typed);

        offer.LockedFiles.Should().BeEmpty();
        offer.SkippedFiles.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyALockedKeyFile_AsksForItsPassphrase(bool onJumpHost)
    {
        WriteKeyFile("id_ed25519", BuildAuthMethodsTests.TestEncryptedEd25519Key);
        // Refused before anything is connected to, so no server is needed.
        var profile = new ConnectionProfile { Name = "locked", ProtocolId = "ssh", Host = "127.0.0.1", Port = 1 };
        await using var session = new SshSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = profile,
            Credential = onJumpHost ? new CredentialMaterial { Secret = "not-a-real-password"u8.ToArray() } : null,
            HostKeyPolicy = new TrustingPolicy(),
            JumpChain = onJumpHost ? [new JumpHopContext { Profile = profile, Credential = null }] : [],
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance)
        {
            UserKeys = new SshUserKeys(agent: null, _keyDirectory),
        };

        var ex = (await FluentActions.Awaiting(() => session.ConnectAsync(Ct)).Should().ThrowAsync<KeyPassphraseNeededException>()).Which;

        var path = Path.Combine(_keyDirectory, "id_ed25519");
        ex.KeyPath.Should().Be(path);
        ex.Reason.Should().Be($"{(onJumpHost ? "Jump host '127.0.0.1': " : "")}{path} needs a passphrase.");
    }

    [Fact]
    public async Task KeysTheServerWontTake_WithALockedOneLeft_AskForItsPassphrase_ThenItSignsIn()
    {
        await using var server = await FakeSshServer.StartAsync(Ct);
        await using var agent = new FakeSshAgent([.. Enumerable.Range(0, 7).Select(_ => Key(NewEcdsaPem()))]); // enough for it to hang up
        var path = Path.Combine(_keyDirectory, "id_ed25519");
        File.Copy(server.ClientPrivateKeyPath, path);
        await RunOpenSshAsync("ssh-keygen.exe", $"-q -p -P \"\" -N a-passphrase -f \"{path}\"");

        await using (var first = SessionWithNoLogin(server, agent))
        {
            var ex = (await FluentActions.Awaiting(() => first.ConnectAsync(Ct)).Should().ThrowAsync<KeyPassphraseNeededException>()).Which;
            ex.KeyPath.Should().Be(path);
            ex.Reason.Should().StartWith("The server didn't accept your other SSH keys.");
        }

        var typed = new TypedKeyPassphrases();
        typed.Set(path, "a-passphrase");
        await using var second = SessionWithNoLogin(server, agent, jumpHost: server, typed: typed);
        await second.ConnectAsync(Ct);

        second.State.Should().Be(SessionState.Connected);
    }

    [Fact]
    public async Task NoAgentAndNoKeyFolder_FindsNothing()
    {
        var keys = new SshUserKeys(new SshAgentClient(OperatingSystem.IsWindows() ? "polyterm-no-such-agent" : "/tmp/polyterm-no-such-agent"),
            Path.Combine(_keyDirectory, "missing"));

        (await keys.FindAsync(NullLogger.Instance, Ct)).Sources.Should().BeEmpty();
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 1, 5 })]                               // a refusal
    [InlineData(new byte[] { 0, 0, 0, 0 })]                                  // empty
    [InlineData(new byte[] { 0x7f, 0xff, 0xff, 0xff })]                      // far too long
    [InlineData(new byte[] { 0, 0, 0, 5, 12, 0, 0, 0, 9 })]                  // nine keys, none sent
    [InlineData(new byte[] { 0, 0, 0, 9, 12, 0, 0, 0, 1, 255, 255, 255, 255 })] // a key longer than the answer
    [InlineData(new byte[] { 0, 0 })]                                        // cut off
    public async Task AgentThatAnswersNonsense_IsIgnored(byte[] answer)
    {
        await using var agent = new FakeSshAgent { RawAnswer = answer };
        WriteKeyFile("id_ecdsa", NewEcdsaPem());

        (await FindAsync(agent.Client)).KeyCount.Should().Be(1, "the key file is still there to use");
    }

    /// <summary>An exception would end the login. A signature the server turns down lets the next key have its turn.</summary>
    [Fact]
    public async Task AgentThatRefusesToSign_GivesAnEmptySignature()
    {
        await using var agent = new FakeSshAgent(Key(NewEcdsaPem())) { RefuseToSign = true };

        var signature = Algorithms(await FindAsync(agent.Client)).Single().Sign([1]);

        signature.Should().Equal([0, 0, 0, 19, .. "ecdsa-sha2-nistp256"u8, 0, 0, 0, 0]);
    }

    [Fact]
    public async Task CancellingTheConnect_StopsWaitingForTheAgent()
    {
        await using var agent = new FakeSshAgent(Key(NewEcdsaPem())) { NeverSign = true };
        using var cts = new CancellationTokenSource();
        var offer = await new SshUserKeys(agent.Client, _keyDirectory).FindAsync(NullLogger.Instance, cts.Token);

        cts.CancelAfter(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();
        var sign = () => Algorithms(offer).Single().Sign([1]);

        sign.Should().Throw<OperationCanceledException>();
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "the agent's own limit is two minutes");
    }

    [Fact]
    public void ExpandHome_ExpandsOnlyALeadingTilde()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        SshUserKeys.ExpandHome("~/.ssh/id_ed25519").Should().Be(Path.Combine(home, ".ssh/id_ed25519"));
        SshUserKeys.ExpandHome("~").Should().Be(home);
        SshUserKeys.ExpandHome("/keys/~/id").Should().Be("/keys/~/id");
        SshUserKeys.ExpandHome("~someone/id").Should().Be("~someone/id");
    }

    private sealed class TrustingPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    private SshSession SessionWithNoLogin(
        FakeSshServer server, FakeSshAgent agent, FakeSshServer? jumpHost = null, TypedKeyPassphrases? typed = null)
    {
        static ConnectionProfile ProfileFor(FakeSshServer s) =>
            new() { Name = "own-keys", ProtocolId = "ssh", Host = "127.0.0.1", Port = s.Port };

        return new SshSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = ProfileFor(server),
            KeyPassphrases = typed,
            HostKeyPolicy = new TrustingPolicy(),
            JumpChain = jumpHost is null ? [] : [new JumpHopContext { Profile = ProfileFor(jumpHost), Credential = null }],
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance)
        {
            UserKeys = new SshUserKeys(agent.Client, _keyDirectory),
        };
    }

    [Fact]
    public async Task NoLoginSet_SignsInWithTheAgent_ToTheJumpHostAndTheTarget()
    {
        await using var server = await FakeSshServer.StartAsync(Ct);
        await using var agent = new FakeSshAgent(Key(NewEcdsaPem()), new PrivateKeyFile(server.ClientPrivateKeyPath));
        await using var session = SessionWithNoLogin(server, agent, jumpHost: server);

        await session.ConnectAsync(Ct);

        session.State.Should().Be(SessionState.Connected);
        session.FileTransfer.Should().NotBeNull();
        agent.Signatures.Should().Be(3, "the jump host, the shell and SFTP each sign in");
    }

    /// <summary>
    /// The agent Windows ships, which is a service: CI turns it on. Skipped elsewhere, so a test key never goes into
    /// anyone's own agent.
    /// </summary>
    [Fact]
    public async Task NoLoginSet_SignsInWithTheWindowsAgent()
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
            Assert.Skip("Uses the Windows ssh-agent service, which only CI's Windows job turns on.");

        await using var server = await FakeSshServer.StartAsync(Ct);
        await RunSshAddAsync($"-q \"{server.ClientPrivateKeyPath}\"");
        try
        {
            await using var session = new SshSession(new SessionContext
            {
                SessionId = Guid.NewGuid(),
                Profile = new ConnectionProfile { Name = "windows-agent", ProtocolId = "ssh", Host = "127.0.0.1", Port = server.Port },
                HostKeyPolicy = new TrustingPolicy(),
            }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance)
            {
                UserKeys = new SshUserKeys(new SshAgentClient(SshAgentClient.EndpointFor(authSock: null, isWindows: true)!), _keyDirectory),
            };

            await session.ConnectAsync(Ct);

            session.State.Should().Be(SessionState.Connected);
        }
        finally
        {
            await RunSshAddAsync($"-q -d \"{server.ClientPrivateKeyPath}\"");
        }
    }

    private static Task RunSshAddAsync(string arguments) => RunOpenSshAsync("ssh-add.exe", arguments);

    private static async Task RunOpenSshAsync(string program, string arguments)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", program);
        // Redirected, so it can't write into the test host's own output (see FakeSshServer.RunKeygenAsync).
        using var process = Process.Start(new ProcessStartInfo(path, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = await process.StandardError.ReadToEndAsync(Ct);
        await output;
        await process.WaitForExitAsync(Ct);
        process.ExitCode.Should().Be(0, "{0} said: {1}", program, error);
    }

    [Theory]
    [InlineData(2, "didn't accept any of your SSH keys")]
    [InlineData(7, "hung up while PolyTerm was trying your SSH keys")] // OpenSSH allows six attempts
    public async Task KeysTheServerWontTake_AskForALogin(int keyCount, string expected)
    {
        await using var server = await FakeSshServer.StartAsync(Ct);
        await using var agent = new FakeSshAgent([.. Enumerable.Range(0, keyCount).Select(_ => Key(NewEcdsaPem()))]);
        await using var session = SessionWithNoLogin(server, agent);

        var connect = () => session.ConnectAsync(Ct);

        var ex = (await connect.Should().ThrowAsync<CredentialFailureException>()).Which;
        ex.Failure.Should().Be(CredentialFailure.Missing);
        ex.Message.Should().Contain(expected);
    }

    [Fact]
    public async Task JumpHostThatWontTakeTheKeys_IsNamed_AndDoesNotAskForALogin()
    {
        await using var server = await FakeSshServer.StartAsync(Ct);
        await using var agent = new FakeSshAgent(Key(NewEcdsaPem()));
        await using var session = SessionWithNoLogin(server, agent, jumpHost: server);

        var connect = () => session.ConnectAsync(Ct);

        await connect.Should().ThrowAsync<SshConnectException>().WithMessage("Jump host '127.0.0.1': *any of your SSH keys.");
    }
}
