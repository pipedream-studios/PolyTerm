using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Protocols.Serial;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Saving a login typed into the login dialog (issue #413).</summary>
public sealed class ConnectionTreeSaveLoginTests
{
    private const string Password = "not-a-real-password";

    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>
    /// A tree with one saved connection whose first connect asks for a login. The store hands out a new copy on
    /// each read, as the real one does.
    /// </summary>
    private sealed class Harness
    {
        private readonly Guid _id = Guid.NewGuid();

        /// <summary>The connection's stored credential.</summary>
        public CredentialReference? Credential { get; set; }

        /// <summary>A credential the connection inherits from a folder: only a resolved read has it.</summary>
        public CredentialReference? InheritedCredential { get; set; }

        /// <summary>The connection's stored folder-inheritance flags.</summary>
        public InheritanceMask Inherit { get; set; } = InheritanceMask.None;

        public Dictionary<string, string> Settings { get; } = new() { ["username"] = "bob", ["domain"] = "CORP", ["mcpPolicy"] = "Allow" };
        public Mock<IProfileStore> Store { get; } = new();
        public Mock<ISessionManager> Sessions { get; } = new();
        public Mock<ICredentialWriter> Writer { get; } = new();
        public List<ConnectionProfile> Saved { get; } = [];
        public List<LoginPromptRequest> Prompts { get; } = [];
        public Queue<LoginPromptResult?> Answers { get; } = new();
        public List<string> Errors { get; } = [];

        /// <summary>The order things happened in: connects and writes.</summary>
        public List<string> Log { get; } = [];

        public Harness()
        {
            Store.Setup(s => s.GetByIdAsync(_id, It.IsAny<CancellationToken>())).ReturnsAsync(() => Stored());
            Store.Setup(s => s.ResolveAsync(_id, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                var resolved = Stored();
                resolved.Host ??= "from-the-folder";
                resolved.Credential ??= InheritedCredential;
                return resolved;
            });
            Store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [Stored()]);
            Store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
                .Returns<ConnectionProfile, CancellationToken>((p, _) =>
                {
                    Saved.Add(p);
                    return Task.FromResult(p);
                });
            Sessions.Setup(s => s.OpenAsync(_id, It.IsAny<CancellationToken>()))
                .ThrowsAsync(new CredentialFailureException(CredentialFailure.Rejected));
            Writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, string, CancellationToken>((key, username, _, _) =>
                {
                    Log.Add("write");
                    return Task.FromResult(new CredentialReference("os-keychain", $"{key}|{username}"));
                });
        }

        public string Key => $"PolyTerm/{_id}";

        private ConnectionProfile Stored() => new()
        {
            Id         = _id,
            Name       = "win",
            ProtocolId = "rdp",
            Credential = Credential,
            Inherit    = Inherit,
            Settings   = Settings.ToDictionary(s => s.Key, s => JsonSerializer.SerializeToElement(s.Value)),
        };

        public LoginPromptResult Answer(string username = "alice", string? domain = null, bool save = true,
                                        Exception? failure = null, Action? whileConnecting = null)
        {
            var login = new TypedLogin { Username = username, Password = Password, Domain = domain };
            var answer = new LoginPromptResult(login, save);
            Answers.Enqueue(answer);
            Sessions.Setup(s => s.OpenWithLoginAsync(_id, login, It.IsAny<CancellationToken>())).Returns(() =>
            {
                Log.Add("connect " + username);
                whileConnecting?.Invoke();
                return failure is null ? Task.FromResult(Mock.Of<IProtocolSession>()) : Task.FromException<IProtocolSession>(failure);
            });
            return answer;
        }

        public Task ConnectAsync(bool withWriter = true)
        {
            var registry = new Mock<IProtocolRegistry>();
            var tree = new ConnectionTreeViewModel(Store.Object, Sessions.Object, registry.Object, new FakeComPortWatcher(),
                withWriter ? Writer.Object : null)
            {
                AskForLogin = request =>
                {
                    Prompts.Add(request);
                    return Task.FromResult(Answers.Dequeue());
                },
            };
            tree.ErrorOccurred += (_, message) => Errors.Add(message);
            return new ConnectionNodeViewModel(Stored(), tree).ConnectCommand.ExecuteAsync(null);
        }

        public void VerifyNothingSaved()
        {
            Writer.Verify(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Saved.Should().BeEmpty();
        }
    }

    private static string? Setting(ConnectionProfile profile, string key) =>
        profile.Settings.TryGetValue(key, out var value) ? value.GetString() : null;

    [Theory]
    [InlineData(null, true)]
    [InlineData("os-keychain", true)]
    [InlineData("bitwarden", false)]
    [InlineData("keepass", false)]
    public async Task SavingIsOffered_UnlessTheCredentialIsFromAVault(string? providerId, bool offered)
    {
        var h = new Harness { Credential = providerId is null ? null : new CredentialReference(providerId, "item") };
        h.Answers.Enqueue(null);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.CanSave.Should().Be(offered);
        h.Prompts[0].Save.Should().BeFalse("saving is off unless the user chooses it");
    }

    [Fact]
    public async Task SavingIsNotOffered_ForAVaultCredentialInheritedFromAFolder()
    {
        var h = new Harness { InheritedCredential = new CredentialReference("bitwarden", "item") };
        h.Answers.Enqueue(null);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.CanSave.Should().BeFalse();
    }

    [Fact]
    public async Task SavingIsNotOffered_WithNothingToWriteWith()
    {
        var h = new Harness();
        h.Answers.Enqueue(null);

        await h.ConnectAsync(withWriter: false);

        h.Prompts.Should().ContainSingle().Which.CanSave.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("os-keychain")]
    public async Task ATickedLogin_IsSavedToTheConnection_OnceItHasConnected(string? providerId)
    {
        var h = new Harness { Credential = providerId is null ? null : new CredentialReference(providerId, "old|bob") };
        h.Answer("alice", "NEWDOMAIN");

        await h.ConnectAsync();

        h.Log.Should().Equal("connect alice", "write");
        h.Writer.Verify(w => w.WriteAsync(h.Key, "alice", Password, It.IsAny<CancellationToken>()), Times.Once);
        var saved = h.Saved.Should().ContainSingle().Subject;
        saved.Credential.Should().Be(new CredentialReference("os-keychain", $"{h.Key}|alice"));
        Setting(saved, "username").Should().Be("alice", "the username setting wins over the credential's");
        Setting(saved, "domain").Should().Be("NEWDOMAIN");
        Setting(saved, "mcpPolicy").Should().Be("Allow", "other settings are left alone");
        saved.Host.Should().BeNull("a value inherited from a folder isn't copied into the connection");
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ABlankDomain_RemovesTheSavedOne()
    {
        var h = new Harness();
        h.Answer(domain: null);

        await h.ConnectAsync();

        h.Saved.Should().ContainSingle().Which.Settings.Should().NotContainKey("domain");
    }

    [Fact]
    public async Task AnUntickedLogin_IsNotSaved()
    {
        var h = new Harness();
        h.Answer(save: false);

        await h.ConnectAsync();

        h.Log.Should().Equal("connect alice");
        h.VerifyNothingSaved();
    }

    [Fact]
    public async Task ARejectedLogin_IsNotSaved_AndTheTickIsKeptForTheNextAttempt()
    {
        var h = new Harness();
        h.Answer("carol", failure: new CredentialFailureException(CredentialFailure.Rejected));
        h.Answer("alice");

        await h.ConnectAsync();

        h.Prompts.Select(p => p.Save).Should().Equal(false, true);
        h.Log.Should().Equal("connect carol", "connect alice", "write");
        Setting(h.Saved.Should().ContainSingle().Subject, "username").Should().Be("alice");
    }

    [Fact]
    public async Task UntickingOnALaterAttempt_SavesNothing()
    {
        var h = new Harness();
        h.Answer("carol", failure: new CredentialFailureException(CredentialFailure.Rejected));
        h.Answer("alice", save: false);

        await h.ConnectAsync();

        h.VerifyNothingSaved();
    }

    [Fact]
    public async Task CancellingAfterATickedAttempt_SavesNothing()
    {
        var h = new Harness();
        h.Answer(failure: new CredentialFailureException(CredentialFailure.Rejected));
        h.Answers.Enqueue(null);

        await h.ConnectAsync();

        h.VerifyNothingSaved();
    }

    [Fact]
    public async Task ATickedAttemptThatFailsForAnotherReason_SavesNothing()
    {
        var h = new Harness();
        h.Answer(failure: new TimeoutException("Didn't finish"));

        await h.ConnectAsync();

        h.Errors.Should().Equal("Didn't finish");
        h.VerifyNothingSaved();
    }

    [Fact]
    public async Task AFailedKeychainWrite_LeavesTheConnectionAsItWas_AndSaysSo()
    {
        var h = new Harness();
        h.Answer();
        h.Writer.Setup(w => w.WriteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("user denied keychain access"));

        await h.ConnectAsync();

        h.Errors.Should().Equal("Connected to win, but couldn't save the login: user denied keychain access");
        h.Saved.Should().BeEmpty();
    }

    [Fact]
    public async Task AConnectionGivenAVaultCredentialWhileConnecting_KeepsIt()
    {
        var h = new Harness();
        h.Answer(whileConnecting: () => h.Credential = new CredentialReference("bitwarden", "item"));

        await h.ConnectAsync();

        h.Errors.Should().Equal("Connected to win, but couldn't save the login: The connection now uses a vault entry.");
        h.VerifyNothingSaved();
    }

    [Fact]
    public async Task SavingAPasswordOnlyLogin_SavesCredentialWithoutTouchingUsernameOrDomainSettings()
    {
        var h = new Harness();
        h.Settings.Clear();
        h.Settings["shareClipboard"] = "true";
        h.Sessions.Setup(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CredentialFailureException(CredentialFailure.Missing, passwordOnly: true));
        h.Answer(username: "", domain: null, save: true);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.PasswordOnly.Should().BeTrue();
        h.Writer.Verify(w => w.WriteAsync(h.Key, "", Password, It.IsAny<CancellationToken>()), Times.Once);
        var saved = h.Saved.Should().ContainSingle().Subject;
        saved.Credential.Should().Be(new CredentialReference("os-keychain", $"{h.Key}|"));
        saved.Settings.Should().NotContainKey("username");
        saved.Settings.Should().NotContainKey("domain");
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task SavingATypedLogin_KeepsAnyExistingPrivateKeyPath()
    {
        var h = new Harness();
        h.Settings["privateKeyPath"] = "/keys/id_ed25519";
        h.Answer("alice");

        await h.ConnectAsync();

        var saved = h.Saved.Should().ContainSingle().Subject;
        Setting(saved, "privateKeyPath").Should().Be("/keys/id_ed25519",
            "saving a password must not silently remove the connection's key file setting");
        Setting(saved, "mcpPolicy").Should().Be("Allow", "other settings are left alone");
        h.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task TypedLogin_WhenServerRequiresBothKeyAndPassword_ConnectsAndKeepsKeyPath()
    {
        const string keyPath = "/keys/id_ed25519";
        using var app = new RealStoreApp(requiredKeyPath: keyPath);
        var profile = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "dual-auth",
            ProtocolId = "fake",
            Host       = "ssh.example",
            Settings   = { ["privateKeyPath"] = JsonSerializer.SerializeToElement(keyPath) },
        }, TestContext.Current.CancellationToken);

        var asked = 0;
        app.Tree.AskForLogin = _ =>
        {
            asked++;
            var save = asked == 2;
            return Task.FromResult<LoginPromptResult?>(
                new LoginPromptResult(new TypedLogin { Username = "alice", Password = Password }, Save: save));
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, message) => errors.Add(message);

        await app.ConnectTheOnlyNodeAsync(); // typed login without saving: must keep privateKeyPath
        await app.ConnectTheOnlyNodeAsync(); // typed login with Save: must keep privateKeyPath
        await app.ConnectTheOnlyNodeAsync(); // saved login: connects without prompting, still with privateKeyPath

        errors.Should().BeEmpty();
        asked.Should().Be(2);
        app.Connected.Should().Equal("alice", "alice", "alice");
        var stored = await app.Store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);
        Setting(stored!, "privateKeyPath").Should().Be(keyPath);
    }

    [Fact]
    public async Task SavingALogin_ClearsCredentialAndSettingsInheritance_WhileKeepingHostAndPortInheritance()
    {
        var h = new Harness { Inherit = InheritanceMask.All };
        h.Settings.Clear();
        h.Answer("alice", "CORP");

        await h.ConnectAsync();

        var saved = h.Saved.Should().ContainSingle().Subject;
        saved.Inherit.Should().Be(InheritanceMask.Host | InheritanceMask.Port,
            "saving a per-connection credential and username clears those inheritance flags while preserving Host and Port inheritance");
        saved.Credential.Should().Be(new CredentialReference("os-keychain", $"{h.Key}|alice"));
        Setting(saved, ProfileInheritance.UsernameSettingKey).Should().Be("alice");
        saved.Host.Should().BeNull();
        saved.Port.Should().BeNull();
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task SavingAPasswordOnlyLogin_ClearsCredentialInheritance_WithoutClearingSettingsInheritance()
    {
        var h = new Harness { Inherit = InheritanceMask.All };
        h.Settings.Clear();
        h.Sessions.Setup(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CredentialFailureException(CredentialFailure.Missing, passwordOnly: true));
        h.Answer(username: "", domain: null, save: true);

        await h.ConnectAsync();

        var saved = h.Saved.Should().ContainSingle().Subject;
        saved.Inherit.Should().Be(InheritanceMask.Host | InheritanceMask.Port | InheritanceMask.Settings,
            "password-only logins do not save a username, so InheritanceMask.Settings stays intact");
        saved.Credential.Should().Be(new CredentialReference("os-keychain", $"{h.Key}|"));
        saved.Settings.Should().NotContainKey(ProfileInheritance.UsernameSettingKey);
        h.Errors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task SavingALogin_OnAProfileInheritingFromAFolder_ConnectsNextTimeWithSavedLoginAndInheritedHost()
    {
        using var app = new RealStoreApp();
        var folder = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name     = "Prod",
            IsFolder = true,
            Host     = "prod.example",
            Port     = 2222,
            Settings = { [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("folder-user") },
        }, TestContext.Current.CancellationToken);
        var profile = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "web-1",
            ProtocolId = "fake",
            ParentId   = folder.Id,
            Inherit    = InheritanceMask.All,
        }, TestContext.Current.CancellationToken);

        var asked = 0;
        app.Tree.AskForLogin = request =>
        {
            asked++;
            request.CanSave.Should().BeTrue();
            return Task.FromResult<LoginPromptResult?>(
                new LoginPromptResult(new TypedLogin { Username = "alice", Password = Password }, Save: true));
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, message) => errors.Add(message);

        await app.ConnectNodeAsync(profile.Id);
        await app.ConnectNodeAsync(profile.Id);

        errors.Should().BeEmpty();
        asked.Should().Be(1);
        app.Connected.Should().Equal("alice", "alice");
        app.ConnectedEndpoints.Should().Equal(("prod.example", 2222), ("prod.example", 2222));

        var stored = await app.Store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);
        stored!.Inherit.Should().Be(InheritanceMask.Host | InheritanceMask.Port);
        stored.Host.Should().BeNull();
        stored.Port.Should().BeNull();
        stored.Credential!.Value.ProviderId.Should().Be("os-keychain");
        Setting(stored, ProfileInheritance.UsernameSettingKey).Should().Be("alice");
    }

    [AvaloniaFact]
    public async Task ASavedLogin_ConnectsNextTimeWithoutAsking()
    {
        using var app = new RealStoreApp();
        var profile = await app.Store.SaveAsync(new ConnectionProfile { Name = "win", ProtocolId = "fake", Host = "win.example" },
            TestContext.Current.CancellationToken);
        var asked = 0;
        app.Tree.AskForLogin = request =>
        {
            asked++;
            request.CanSave.Should().BeTrue("the app's own services give the tree a credential writer");
            return Task.FromResult<LoginPromptResult?>(
                new LoginPromptResult(new TypedLogin { Username = "alice", Password = Password }, Save: true));
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, message) => errors.Add(message);

        await app.ConnectTheOnlyNodeAsync();
        await app.ConnectTheOnlyNodeAsync();

        errors.Should().BeEmpty();
        asked.Should().Be(1);
        app.Connected.Should().Equal("alice", "alice");
        var stored = await app.Store.GetByIdAsync(profile.Id, TestContext.Current.CancellationToken);
        stored!.Credential!.Value.ProviderId.Should().Be("os-keychain");
        app.Tree.RootNodes.Single().Profile.Credential.Should().Be(stored.Credential, "Edit Connection opens the node's profile");
    }

    /// <summary>
    /// The app's real profile store, session manager and service wiring, with a protocol that only accepts one
    /// login and an in-memory stand-in for the OS keychain.
    /// </summary>
    private sealed class RealStoreApp : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("polyterm-save-login").FullName;
        private readonly ServiceProvider _services;

        /// <summary>The username of each session that connected.</summary>
        public List<string> Connected { get; } = [];

        /// <summary>The resolved host and port of each session that connected.</summary>
        public List<(string? Host, int? Port)> ConnectedEndpoints { get; } = [];

        public IProfileStore Store => _services.GetRequiredService<IProfileStore>();
        public ConnectionTreeViewModel Tree { get; }

        public RealStoreApp(string? requiredKeyPath = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(_directory, "PolyTerm.db") });
            var keychain = new FakeKeychain();
            services.RemoveAll<ICredentialProvider>();
            services.RemoveAll<ICredentialWriter>();
            services.AddSingleton<ICredentialProvider>(keychain);
            services.AddSingleton<ICredentialWriter>(keychain);
            services.AddSingleton(Descriptor(requiredKeyPath));
            services.AddSingleton<IComPortWatcher>(new FakeComPortWatcher());
            services.AddTransient<ConnectionTreeViewModel>();
            _services = services.BuildServiceProvider();
            Tree = _services.GetRequiredService<ConnectionTreeViewModel>();
        }

        /// <summary>Loads the tree if it hasn't been, then connects the way double-clicking its node does.</summary>
        public async Task ConnectTheOnlyNodeAsync()
        {
            if (Tree.RootNodes.Count == 0) await Tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            await Tree.RootNodes.Single().ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
        }

        /// <summary>Loads the tree if it hasn't been, finds the node with <paramref name="profileId"/>, and connects it.</summary>
        public async Task ConnectNodeAsync(Guid profileId)
        {
            if (Tree.RootNodes.Count == 0) await Tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            var node = FindNode(Tree.RootNodes, profileId)
                ?? throw new InvalidOperationException($"Node {profileId} not found in tree.");
            await node.ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
        }

        private static ConnectionNodeViewModel? FindNode(IEnumerable<ConnectionNodeViewModel> nodes, Guid profileId)
        {
            foreach (var node in nodes)
            {
                if (node.Profile.Id == profileId) return node;
                if (FindNode(node.Children, profileId) is { } child) return child;
            }
            return null;
        }

        private IProtocolDescriptor Descriptor(string? requiredKeyPath)
        {
            var descriptor = new Mock<IProtocolDescriptor>();
            descriptor.Setup(d => d.Id).Returns("fake");
            descriptor.Setup(d => d.DisplayName).Returns("Fake");
            descriptor.Setup(d => d.Icon).Returns("F");
            descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>())).Returns<SessionContext>(context =>
            {
                var session = new Mock<IProtocolSession>();
                session.Setup(s => s.SessionId).Returns(Guid.NewGuid());
                session.Setup(s => s.ConnectAsync(It.IsAny<CancellationToken>())).Returns(() =>
                {
                    var username = UsernameResolver.Resolve(context.Profile.Settings, context.Credential);
                    var keyPath = context.Profile.Settings.TryGetValue("privateKeyPath", out var kp) ? kp.GetString() : null;
                    if (requiredKeyPath is not null && keyPath != requiredKeyPath)
                        return Task.FromException(new CredentialFailureException(CredentialFailure.Rejected));
                    if (username != "alice" || context.Credential?.Secret is not { } secret
                        || System.Text.Encoding.UTF8.GetString(secret) != Password)
                        return Task.FromException(new CredentialFailureException(
                            requiredKeyPath is not null ? CredentialFailure.Rejected : CredentialFailure.Missing));
                    Connected.Add(username);
                    ConnectedEndpoints.Add((context.Profile.Host, context.Profile.Port));
                    return Task.CompletedTask;
                });
                return session.Object;
            });
            return descriptor.Object;
        }

        public void Dispose()
        {
            _services.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(_directory, recursive: true);
        }

        private sealed class FakeKeychain : ICredentialProvider, ICredentialWriter
        {
            private readonly Dictionary<string, string> _passwords = [];

            public string ProviderId => "os-keychain";
            public string DisplayName => "OS Keychain";
            public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

            public Task<IReadOnlyList<CredentialSummary>> BrowseAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<CredentialSummary>>([]);

            public Task<CredentialReference> WriteAsync(string key, string username, string password, CancellationToken ct = default)
            {
                _passwords[key] = password;
                return Task.FromResult(new CredentialReference(ProviderId, $"{key}|{username}"));
            }

            public Task DeleteAsync(string key, CancellationToken ct = default)
            {
                _passwords.Remove(key);
                return Task.CompletedTask;
            }

            public Task<CredentialMaterial> ResolveAsync(CredentialReference reference, CancellationToken ct = default)
            {
                var parts = reference.ItemRef.Split('|', 2);
                return Task.FromResult(new CredentialMaterial
                {
                    Username = parts[1],
                    Secret = System.Text.Encoding.UTF8.GetBytes(_passwords[parts[0]]),
                });
            }
        }
    }
}
