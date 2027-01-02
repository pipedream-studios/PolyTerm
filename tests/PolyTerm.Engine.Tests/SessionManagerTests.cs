using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace PolyTerm.Engine.Tests;

public sealed class SessionManagerTests
{
    /// <summary>
    /// SessionManager.ResolveJumpChainAsync is private, so this exercises it indirectly through the
    /// public OpenAsync contract — the thing that actually matters is that a cyclic jump-host chain
    /// is rejected with a clear error rather than an infinite loop / stack overflow, not the private
    /// method's own internals.
    /// </summary>
    [Fact]
    public async Task OpenAsync_ThrowsOnCyclicJumpHostChain()
    {
        var profileAId = Guid.NewGuid();
        var profileBId = Guid.NewGuid();

        var profileA = new ConnectionProfile { Id = profileAId, Name = "A", ProtocolId = "ssh" };
        profileA.Settings.SetJumpHostProfileId(profileBId);

        var profileB = new ConnectionProfile { Id = profileBId, Name = "B", ProtocolId = "ssh" };
        profileB.Settings.SetJumpHostProfileId(profileAId);

        var profileStore = new Mock<IProfileStore>();
        profileStore.Setup(s => s.ResolveAsync(profileAId, It.IsAny<CancellationToken>())).ReturnsAsync(profileA);
        profileStore.Setup(s => s.ResolveAsync(profileBId, It.IsAny<CancellationToken>())).ReturnsAsync(profileB);

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find("ssh")).Returns(Mock.Of<IProtocolDescriptor>());

        var manager = new SessionManager(
            registry.Object,
            profileStore.Object,
            Array.Empty<ICredentialProvider>(),
            Mock.Of<IHostKeyPolicy>(),
            NullLogger<SessionManager>.Instance);

        var act = () => manager.OpenAsync(profileAId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cycle*");
    }

    /// <summary>Sanity check for the non-cyclic case, so the cycle test above is proven against real chain-walking behavior, not a mock that would reject anything.</summary>
    [Fact]
    public async Task OpenAsync_ResolvesNonCyclicJumpChain_WithoutThrowing()
    {
        var targetId = Guid.NewGuid();
        var bastionId = Guid.NewGuid();

        var target = new ConnectionProfile { Id = targetId, Name = "Target", ProtocolId = "ssh" };
        target.Settings.SetJumpHostProfileId(bastionId);

        var bastion = new ConnectionProfile { Id = bastionId, Name = "Bastion", ProtocolId = "ssh" };
        // No further jump host — chain terminates here.

        var profileStore = new Mock<IProfileStore>();
        profileStore.Setup(s => s.ResolveAsync(targetId, It.IsAny<CancellationToken>())).ReturnsAsync(target);
        profileStore.Setup(s => s.ResolveAsync(bastionId, It.IsAny<CancellationToken>())).ReturnsAsync(bastion);

        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>()))
            .Returns(() => throw new InvalidOperationException("stop-before-connect"));

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find("ssh")).Returns(descriptor.Object);

        var manager = new SessionManager(
            registry.Object,
            profileStore.Object,
            Array.Empty<ICredentialProvider>(),
            Mock.Of<IHostKeyPolicy>(),
            NullLogger<SessionManager>.Instance);

        var act = () => manager.OpenAsync(targetId);

        // Chain resolution itself must succeed (no cycle error) — the test deliberately throws from
        // CreateSession afterward so this doesn't need a real, connectable protocol session.
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("stop-before-connect");
    }

    /// <summary>The MCP audit log leaves these out (issue #831).</summary>
    [Fact]
    public async Task OpeningASession_RemembersThePasswordsItUses()
    {
        var profile = ProfileWithSavedLogin();
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        var vault = new Mock<ICredentialProvider>();
        vault.SetupGet(v => v.ProviderId).Returns("vault");
        vault.Setup(v => v.ResolveAsync(It.IsAny<CredentialReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new CredentialMaterial { Secret = "from-the-vault"u8.ToArray() });
        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>())).Throws(new InvalidOperationException("stop-before-connect"));
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns(descriptor.Object);
        var known = new KnownSecrets();
        var manager = new SessionManager(registry.Object, store.Object, [vault.Object], Mock.Of<IHostKeyPolicy>(), NullLogger<SessionManager>.Instance, knownSecrets: known);
        var passphrases = new TypedKeyPassphrases();
        passphrases.Set("/key", "for-the-key");
        passphrases.Set("/skipped", null);

        foreach (var open in new Func<Task>[]
                 {
                     () => manager.OpenAsync(profile.Id),
                     () => manager.OpenWithLoginAsync(profile.Id, new TypedLogin { Username = "jo", Password = "typed-in" }),
                     () => manager.OpenWithKeyPassphrasesAsync(profile.Id, passphrases, login: null),
                 })
            await open.Should().ThrowAsync<InvalidOperationException>().WithMessage("stop-before-connect");

        known.Find("from-the-vault, typed-in, for-the-key").Should().BeEquivalentTo([(0, 14), (16, 8), (26, 11)]);
    }

    /// <summary>A vault that isn't offered on this platform says so, rather than naming a provider ID (issue #503).</summary>
    [Theory]
    [InlineData("vault", "Vault is only available elsewhere.")]
    [InlineData("other", "No credential provider 'vault'.")]
    public async Task OpenAsync_WithNoProviderForTheCredential_GivesTheRegisteredReason(string unavailableId, string expected)
    {
        var profile = ProfileWithSavedLogin();
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find("rdp")).Returns(Mock.Of<IProtocolDescriptor>());
        var manager = new SessionManager(registry.Object, store.Object, Array.Empty<ICredentialProvider>(),
            Mock.Of<IHostKeyPolicy>(), NullLogger<SessionManager>.Instance,
            [new UnavailableCredentialProvider(unavailableId, "Vault is only available elsewhere.")]);

        var act = () => manager.OpenAsync(profile.Id);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(expected);
    }

    /// <summary>
    /// Both sessions have a terminal, so only the declared capability tells them apart (a serial
    /// console must not receive a command meant for SSH hosts, #352). Both ids are passed in, as a
    /// caller that doesn't filter would, because the engine is what enforces this.
    /// </summary>
    [Fact]
    public async Task BroadcastInputAsync_SendsOnlyToProtocolsDeclaringInputBroadcast()
    {
        var registry = new Mock<IProtocolRegistry>();
        var capableTerminal = RegisterTerminalProtocol(registry, "ssh",
            ProtocolCapabilities.Terminal | ProtocolCapabilities.InputBroadcast);
        var excludedTerminal = RegisterTerminalProtocol(registry, "serial", ProtocolCapabilities.Terminal);

        var manager = new SessionManager(
            registry.Object,
            Mock.Of<IProfileStore>(),
            Array.Empty<ICredentialProvider>(),
            Mock.Of<IHostKeyPolicy>(),
            NullLogger<SessionManager>.Instance);

        var ct = TestContext.Current.CancellationToken;
        var capable = await manager.OpenDirectAsync(new ConnectionProfile { Name = "Host", ProtocolId = "ssh" }, ct);
        var excluded = await manager.OpenDirectAsync(new ConnectionProfile { Name = "Console", ProtocolId = "serial" }, ct);
        var data = "reboot\r"u8.ToArray();

        await manager.BroadcastInputAsync(data, [capable.SessionId, excluded.SessionId], ct);

        capableTerminal.Verify(
            t => t.SendInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        excludedTerminal.Verify(
            t => t.SendInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>What <c>AcceptsBroadcast</c> says is what a broadcast does, so the app can say how many it reaches (issue #725).</summary>
    [Theory]
    [InlineData(SessionState.Connected, true)]
    [InlineData(SessionState.Reconnecting, false)]
    [InlineData(SessionState.Closing, false)]
    public async Task BroadcastInputAsync_ReachesASession_OnlyWhileItIsConnected(SessionState state, bool reached)
    {
        var registry = new Mock<IProtocolRegistry>();
        var terminal = RegisterTerminalProtocol(registry, "ssh", ProtocolCapabilities.Terminal | ProtocolCapabilities.InputBroadcast);
        var manager = new SessionManager(registry.Object, Mock.Of<IProfileStore>(), [], Mock.Of<IHostKeyPolicy>(),
            NullLogger<SessionManager>.Instance);
        var ct = TestContext.Current.CancellationToken;
        var session = await manager.OpenDirectAsync(new ConnectionProfile { Name = "Host", ProtocolId = "ssh" }, ct);
        Mock.Get(session).Setup(s => s.State).Returns(state);

        await manager.BroadcastInputAsync("id\r"u8.ToArray(), [session.SessionId], ct);

        manager.AcceptsBroadcast(session.SessionId).Should().Be(reached);
        manager.AcceptsBroadcast(Guid.NewGuid()).Should().BeFalse("there is no such session");
        terminal.Verify(t => t.SendInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()),
            reached ? Times.Once : Times.Never);
    }

    /// <summary>
    /// The profile's own username setting wins over a credential's username, so a typed login has to replace
    /// the settings as well as the credential (issue #412).
    /// </summary>
    [Theory]
    [InlineData("CORP", "CORP")]
    [InlineData(null, null)]
    public async Task OpenWithLoginAsync_ReplacesTheSavedLogin_WithoutLookingItUp(string? typedDomain, string? expectedDomain)
    {
        var profile = ProfileWithSavedLogin();
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("vault");

        SessionContext? context = null;
        string? username = null, secret = null, domain = null;
        var manager = ManagerFor(profile, provider.Object, onConnect: ctx =>
        {
            context = ctx;
            username = UsernameResolver.Resolve(ctx.Profile.Settings, ctx.Credential);
            secret = System.Text.Encoding.UTF8.GetString(ctx.Credential!.Secret!);
            domain = ctx.Profile.Settings.TryGetValue("domain", out var value) ? value.GetString() : null;
        });

        await manager.OpenWithLoginAsync(profile.Id,
            new TypedLogin { Username = "alice", Password = "not-a-real-password", Domain = typedDomain },
            TestContext.Current.CancellationToken);

        username.Should().Be("alice");
        secret.Should().Be("not-a-real-password");
        domain.Should().Be(expectedDomain);
        provider.Verify(p => p.ResolveAsync(It.IsAny<CredentialReference>(), It.IsAny<CancellationToken>()), Times.Never);
        context!.Credential!.Secret.Should().OnlyContain(b => b == 0, "the copy is cleared once the connect is over");
        context.RefreshCredentialsAsync.Should().BeNull("a typed password isn't kept for reconnecting");
        context.Profile.Settings["tabColor"].GetString().Should().Be("#FF0000", "the other settings still apply");
        context.Profile.Settings["privateKeyPath"].GetString().Should().Be("/keys/id_ed25519",
            "a typed login keeps the key path for servers that require both a key and a password");
        context.Profile.Id.Should().Be(profile.Id);

        profile.Settings["username"].GetString().Should().Be("saved-user", "nothing typed is written to the profile");
        profile.Settings["domain"].GetString().Should().Be("SAVED");
        profile.Settings["privateKeyPath"].GetString().Should().Be("/keys/id_ed25519", "the stored profile keeps its key path");
    }

    [Fact]
    public async Task OpenWithLoginAsync_ThatFails_StillClearsThePassword()
    {
        var profile = ProfileWithSavedLogin();
        byte[]? secret = null;
        var manager = ManagerFor(profile, Mock.Of<ICredentialProvider>(), onConnect: ctx =>
        {
            secret = ctx.Credential!.Secret;
            throw new CredentialFailureException(CredentialFailure.Rejected);
        });

        var act = () => manager.OpenWithLoginAsync(profile.Id,
            new TypedLogin { Username = "alice", Password = "not-a-real-password" });

        await act.Should().ThrowAsync<CredentialFailureException>();
        secret.Should().NotBeEmpty().And.OnlyContain(b => b == 0);
        manager.ActiveSessions.Should().BeEmpty();
    }

    /// <summary>Decided on issue #858: like a typed password, a typed passphrase is forgotten, so there's no reconnecting with it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenWithKeyPassphrasesAsync_HandsThemOver_ThenForgetsThem(bool withLogin)
    {
        var profile = ProfileWithSavedLogin();
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("vault");
        provider.Setup(p => p.ResolveAsync(It.IsAny<CredentialReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new CredentialMaterial { Username = "saved", Secret = "saved-secret"u8.ToArray() });
        SessionContext? context = null;
        string? seen = null, secret = null;
        var manager = ManagerFor(profile, provider.Object, onConnect: ctx =>
        {
            context = ctx;
            ctx.KeyPassphrases!.TryGet("/keys/id", out seen);
            secret = System.Text.Encoding.UTF8.GetString(ctx.Credential!.Secret!);
        });
        var passphrases = new TypedKeyPassphrases();
        passphrases.Set("/keys/id", "a-passphrase");
        var login = withLogin ? new TypedLogin { Username = "alice", Password = "typed-secret" } : null;

        await manager.OpenWithKeyPassphrasesAsync(profile.Id, passphrases, login, TestContext.Current.CancellationToken);

        seen.Should().Be("a-passphrase");
        secret.Should().Be(withLogin ? "typed-secret" : "saved-secret");
        context!.KeyPassphrases!.TryGet("/keys/id", out _).Should().BeFalse("the session keeps the context while it's open");
        context.RefreshCredentialsAsync.Should().BeNull();
        passphrases.TryGet("/keys/id", out _).Should().BeTrue("the caller may need another try");
        (context.SavedCredentialAsync is not null).Should().Be(withLogin, "only a typed login hides the saved one");
    }

    /// <summary>The MCP bridge relies on this to tell a deleted connection from a session that was never saved (#369).</summary>
    [Fact]
    public async Task SessionOpened_SaysWhetherTheSessionCameFromASavedProfile()
    {
        var profile = ProfileWithSavedLogin();
        var manager = ManagerFor(profile, Mock.Of<ICredentialProvider>(p => p.ProviderId == "vault"), onConnect: _ => { });
        var reported = new List<bool>();
        manager.SessionOpened += (_, e) => reported.Add(e.IsSaved);
        var ct = TestContext.Current.CancellationToken;

        await manager.OpenAsync(profile.Id, ct);
        await manager.OpenWithLoginAsync(profile.Id, new TypedLogin { Username = "alice", Password = "not-a-real-password" }, ct);
        await manager.OpenDirectAsync(new ConnectionProfile { Name = "quick", ProtocolId = profile.ProtocolId }, ct);
        await manager.OpenDirectWithLoginAsync(
            new ConnectionProfile { Name = "quick-auth", ProtocolId = profile.ProtocolId },
            new TypedLogin { Username = "alice", Password = "not-a-real-password" }, ct);

        reported.Should().Equal(true, true, false, false);
    }

    [Theory]
    [InlineData("alice", "CORP", "alice", "CORP")]
    [InlineData("", null, null, null)]
    public async Task OpenDirectWithLoginAsync_UsesTypedLogin_WithoutMutatingProfileOrClearingSavedStore(
        string typedUsername, string? typedDomain, string? expectedUsernameSetting, string? expectedDomain)
    {
        var profile = new ConnectionProfile
        {
            Name       = "quick",
            ProtocolId = "rdp",
            Host       = "192.0.2.11",
            Port       = 3389,
            Settings   =
            {
                ["username"] = System.Text.Json.JsonSerializer.SerializeToElement("initial"),
            },
        };

        SessionContext? context = null;
        string? secret = null, usernameSetting = null, domain = null;
        var manager = ManagerFor(profile, Mock.Of<ICredentialProvider>(), onConnect: ctx =>
        {
            context = ctx;
            secret = System.Text.Encoding.UTF8.GetString(ctx.Credential!.Secret!);
            usernameSetting = ctx.Profile.Settings.TryGetValue("username", out var u) ? u.GetString() : null;
            domain = ctx.Profile.Settings.TryGetValue("domain", out var d) ? d.GetString() : null;
        });

        await manager.OpenDirectWithLoginAsync(profile,
            new TypedLogin { Username = typedUsername, Password = "not-a-real-password", Domain = typedDomain },
            TestContext.Current.CancellationToken);

        secret.Should().Be("not-a-real-password");
        usernameSetting.Should().Be(expectedUsernameSetting);
        domain.Should().Be(expectedDomain);
        context!.Credential!.Secret.Should().OnlyContain(b => b == 0, "the copy is cleared once the connect is over");
        context.RefreshCredentialsAsync.Should().BeNull("a typed password isn't kept for reconnecting");
        profile.Settings["username"].GetString().Should().Be("initial", "the caller's profile is left unchanged");
    }

    /// <summary>
    /// A tab can stay open for a session that ended on its own (issue #351), so <c>SessionClosed</c> has to say which
    /// endings were asked for through <c>CloseAsync</c> (the user's close, an MCP close) and which weren't.
    /// </summary>
    [Fact]
    public async Task SessionClosed_SaysWhetherCloseAsyncAskedForTheEnd()
    {
        var profile = new ConnectionProfile { Name = "term", ProtocolId = "ssh" };
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);

        var opened = new List<Mock<IProtocolSession>>();
        void End(Mock<IProtocolSession> session) => session.Raise(s => s.StateChanged += null, session.Object,
            new SessionStateChangedEventArgs { Previous = SessionState.Connected, Current = SessionState.Closed });

        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>()))
            .Returns((SessionContext ctx) =>
            {
                var session = new Mock<IProtocolSession>();
                session.SetupGet(s => s.SessionId).Returns(ctx.SessionId);
                session.Setup(s => s.ConnectAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
                session.Setup(s => s.DisconnectAsync(It.IsAny<CancellationToken>()))
                    .Returns(() => { End(session); return Task.CompletedTask; });
                opened.Add(session);
                return session.Object;
            });
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find("ssh")).Returns(descriptor.Object);

        var manager = new SessionManager(registry.Object, store.Object, Array.Empty<ICredentialProvider>(),
            Mock.Of<IHostKeyPolicy>(), NullLogger<SessionManager>.Instance);
        var ended = new Dictionary<Guid, bool>();
        manager.SessionClosed += (_, e) => ended[e.Session.SessionId] = e.EndedByRequest;

        var ct = TestContext.Current.CancellationToken;
        var asked = await manager.OpenAsync(profile.Id, ct);
        var onItsOwn = await manager.OpenAsync(profile.Id, ct);

        await manager.CloseAsync(asked.SessionId, ct);
        End(opened[1]); // the remote end hangs up

        ended[asked.SessionId].Should().BeTrue("CloseAsync asked for it");
        ended[onItsOwn.SessionId].Should().BeFalse("nothing asked for it");
    }

    /// <summary>Protocols ask about host keys from threads that know nothing of who is connecting (issue #826).</summary>
    [Fact]
    public async Task AHostKeyQuestion_IsAskedInTheContextOfWhoeverOpensTheSession()
    {
        var connect = new AsyncLocal<string>();
        string? asking = null;
        var policy = new Mock<IHostKeyPolicy>();
        policy.Setup(p => p.EvaluateAsync(It.IsAny<HostKeyInfo>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                asking = connect.Value;
                return Task.FromResult(HostKeyDecision.Trust);
            });
        var key = new HostKeyInfo { Host = "h", Port = 22, Algorithm = "ssh-ed25519", FingerprintSha256 = "x", KeyBytes = [] };
        var decision = HostKeyDecision.Reject;
        var profile = new ConnectionProfile { Name = "box", ProtocolId = "ssh" };
        var manager = ManagerFor(profile, Mock.Of<ICredentialProvider>(), ctx =>
        {
            var thread = new Thread(() => decision = ctx.HostKeyPolicy.EvaluateAsync(key).GetAwaiter().GetResult());
            thread.UnsafeStart(); // without the context, like a native library's thread
            thread.Join();
        }, policy.Object);

        connect.Value = "this one";
        await manager.OpenAsync(profile.Id, TestContext.Current.CancellationToken);

        asking.Should().Be("this one");
        decision.Should().Be(HostKeyDecision.Trust);
    }

    private static ConnectionProfile ProfileWithSavedLogin() => new()
    {
        Name = "win",
        ProtocolId = "rdp",
        Credential = new CredentialReference("vault", "item"),
        Settings =
        {
            ["username"] = System.Text.Json.JsonSerializer.SerializeToElement("saved-user"),
            ["domain"] = System.Text.Json.JsonSerializer.SerializeToElement("SAVED"),
            ["privateKeyPath"] = System.Text.Json.JsonSerializer.SerializeToElement("/keys/id_ed25519"),
            ["tabColor"] = System.Text.Json.JsonSerializer.SerializeToElement("#FF0000"),
        },
    };

    /// <summary>A manager holding just <paramref name="profile"/>, whose sessions run <paramref name="onConnect"/> as they connect.</summary>
    private static SessionManager ManagerFor(
        ConnectionProfile profile, ICredentialProvider provider, Action<SessionContext> onConnect, IHostKeyPolicy? hostKeyPolicy = null)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);

        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>()))
            .Returns((SessionContext ctx) =>
            {
                var session = new Mock<IProtocolSession>();
                session.SetupGet(s => s.SessionId).Returns(ctx.SessionId);
                session.Setup(s => s.ConnectAsync(It.IsAny<CancellationToken>()))
                    .Returns(() =>
                    {
                        onConnect(ctx);
                        return Task.CompletedTask;
                    });
                return session.Object;
            });

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(profile.ProtocolId)).Returns(descriptor.Object);

        return new SessionManager(registry.Object, store.Object, [provider], hostKeyPolicy ?? Mock.Of<IHostKeyPolicy>(),
            NullLogger<SessionManager>.Instance);
    }

    /// <summary>Registers a protocol whose sessions all share the returned terminal channel.</summary>
    private static Mock<ITerminalChannel> RegisterTerminalProtocol(
        Mock<IProtocolRegistry> registry, string protocolId, ProtocolCapabilities capabilities)
    {
        var terminal = new Mock<ITerminalChannel>();

        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.Capabilities).Returns(capabilities);
        descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>()))
            .Returns((SessionContext ctx) =>
                Mock.Of<IProtocolSession>(s => s.SessionId == ctx.SessionId
                    && s.Profile == ctx.Profile
                    && s.State == SessionState.Connected
                    && s.Terminal == terminal.Object));

        registry.Setup(r => r.Find(protocolId)).Returns(descriptor.Object);
        return terminal;
    }
}
