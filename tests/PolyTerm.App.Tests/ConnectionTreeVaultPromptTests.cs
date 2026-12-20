using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.Protocols.Serial;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// When a connect from the connection tree offers to fix a vault that couldn't supply its credential, and tries
/// again (issue #490). That MCP never offers is covered in <see cref="McpBridgeServiceConnectionFailureTests"/>.
/// </summary>
public sealed class ConnectionTreeVaultPromptTests
{
    private const string LockedMessage = "Bitwarden vault is not unlocked.";

    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>A tree with one saved connection; each connect attempt does the next of <see cref="Attempts"/>, and each vault prompt answers with the next of <see cref="Answers"/>.</summary>
    private sealed class Harness
    {
        public ConnectionProfile Profile { get; } = new() { Id = Guid.NewGuid(), Name = "web", ProtocolId = "ssh" };
        public Mock<ISessionManager> Sessions { get; } = new();
        public ConnectionTreeViewModel Tree { get; }
        public ConnectionNodeViewModel Node { get; }
        public List<VaultUnavailableException> Prompts { get; } = [];
        public Queue<Func<Task<bool>>> Answers { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<Exception?> Attempts { get; } = new();
        public List<string> Errors { get; } = [];
        // Two connects at once run on different threads once a dialog closes (issue #521), so these are atomic.
        private int _connecting;
        private int _connectCalls;
        public int Connecting => Volatile.Read(ref _connecting);
        public int ConnectCalls => Volatile.Read(ref _connectCalls);

        /// <summary>
        /// Whether a prompt asserts that nothing is connecting. Off for a test with two connects: the first one's retry is
        /// connecting while the second's dialog is offered, and the count can't say which connect it is.
        /// </summary>
        public bool NothingConnectingAtPrompt { get; set; } = true;

        public Harness(bool withPrompt = true)
        {
            var registry = new Mock<IProtocolRegistry>();
            registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);
            Tree = new ConnectionTreeViewModel(Mock.Of<IProfileStore>(), Sessions.Object, registry.Object, new FakeComPortWatcher())
            {
                BeginConnecting = _ =>
                {
                    Interlocked.Increment(ref _connecting);
                    return new Token(() => Interlocked.Decrement(ref _connecting));
                },
            };
            if (withPrompt)
            {
                Tree.FixVault = problem =>
                {
                    if (NothingConnectingAtPrompt)
                        Connecting.Should().Be(0, "nothing is connecting while the dialog is up");
                    lock (Prompts)
                        Prompts.Add(problem);
                    return Answers.Dequeue()();
                };
            }
            Tree.ErrorOccurred += (_, message) => Errors.Add(message);
            Node = new ConnectionNodeViewModel(Profile, Tree);

            Sessions.Setup(s => s.OpenAsync(Profile.Id, It.IsAny<CancellationToken>())).Returns(() =>
            {
                Interlocked.Increment(ref _connectCalls);
                return Attempts.TryDequeue(out var failure) && failure is not null
                    ? Task.FromException<IProtocolSession>(failure)
                    : Task.FromResult(Mock.Of<IProtocolSession>());
            });
        }

        public void Answer(bool fixedIt) => Answers.Enqueue(() => Task.FromResult(fixedIt));

        public Task ConnectAsync() => Node.ConnectCommand.ExecuteAsync(null);

        private sealed class Token(Action release) : IDisposable
        {
            public void Dispose() => release();
        }
    }

    private static VaultUnavailableException Vault(VaultProblem problem, string message = LockedMessage) => new(problem, message);

    [Theory]
    [InlineData(VaultProblem.Locked)]
    [InlineData(VaultProblem.LoggedOut)]
    [InlineData(VaultProblem.NotPaired)]
    [InlineData(VaultProblem.PairingRejected)]
    [InlineData(VaultProblem.NotRunning)]
    public async Task VaultProblem_IsOffered_AndTheConnectIsTriedAgain(VaultProblem problem)
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(problem));
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle().Which.Problem.Should().Be(problem);
        h.ConnectCalls.Should().Be(2);
        h.Errors.Should().BeEmpty();
        h.Connecting.Should().Be(0);
    }

    [Fact]
    public async Task Cancelling_FailsTheConnect_WithTheVaultsError_AsBefore()
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));
        h.Answer(fixedIt: false);

        await h.ConnectAsync();

        h.Errors.Should().Equal(LockedMessage);
        h.ConnectCalls.Should().Be(1, "nothing is tried after a cancel");
    }

    [Fact]
    public async Task SameProblemAgain_IsNotOfferedTwice_AndFailsTheConnect()
    {
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Should().ContainSingle();
        h.ConnectCalls.Should().Be(2);
        h.Errors.Should().Equal(LockedMessage);
    }

    [Fact]
    public async Task ADifferentProblemOnTheRetry_IsOfferedToo()
    {
        // KeePass started, but its database is still locked.
        var h = new Harness();
        h.Attempts.Enqueue(Vault(VaultProblem.NotRunning, "not running"));
        h.Attempts.Enqueue(Vault(VaultProblem.Locked, "locked"));
        h.Answer(fixedIt: true);
        h.Answer(fixedIt: true);

        await h.ConnectAsync();

        h.Prompts.Select(p => p.Problem).Should().Equal(VaultProblem.NotRunning, VaultProblem.Locked);
        h.ConnectCalls.Should().Be(3);
        h.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task WithoutAPrompt_TheVaultsErrorShows_AsBefore()
    {
        var h = new Harness(withPrompt: false);
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));

        await h.ConnectAsync();

        h.Errors.Should().Equal(LockedMessage);
        h.ConnectCalls.Should().Be(1);
    }

    [Fact]
    public async Task OtherFailures_AreNotOffered()
    {
        var h = new Harness();
        h.Attempts.Enqueue(new InvalidOperationException("Bitwarden item 'x' not found."));

        await h.ConnectAsync();

        h.Prompts.Should().BeEmpty();
        h.Errors.Should().Equal("Bitwarden item 'x' not found.");
    }

    [Fact]
    public async Task ConnectsFailingTogether_AreOfferedOneAtATime()
    {
        // When the first dialog closes, the first connect retries on the test's thread while the second, let in by the
        // queue, offers its dialog on a pool thread. They overlap, so "nothing is connecting" can't hold (issue #521).
        var h = new Harness { NothingConnectingAtPrompt = false };
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));
        h.Attempts.Enqueue(Vault(VaultProblem.Locked));
        var firstDialog = new TaskCompletionSource<bool>();
        h.Answers.Enqueue(() => firstDialog.Task);
        h.Answer(fixedIt: true); // The second prompt: the vault was unlocked by the first.

        // Both connects fail and reach the prompt synchronously: the fake fails at once and nothing else awaits.
        var first = h.ConnectAsync();
        var second = new ConnectionNodeViewModel(h.Profile, h.Tree).ConnectCommand.ExecuteAsync(null);

        h.Prompts.Should().ContainSingle("the second waits for the first dialog to close");
        firstDialog.SetResult(true);
        await Task.WhenAll(first, second);

        h.Prompts.Should().HaveCount(2);
        h.Errors.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("bitwarden", VaultProblem.Locked)]
    [InlineData("bitwarden", VaultProblem.LoggedOut)]
    [InlineData("bitwarden", VaultProblem.NotRunning)]
    [InlineData("keepass", VaultProblem.Locked)]
    [InlineData("keepass", VaultProblem.NotRunning)]
    [InlineData("keepass", VaultProblem.NotPaired)]
    [InlineData("keepass", VaultProblem.PairingRejected)]
    public async Task InheritedVaultCredential_TriggersFixVault_AndRetriesWithResolvedValues(string providerId, VaultProblem problem)
    {
        using var app = new InheritedVaultApp(providerId, problem);
        var root = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "Root",
            IsFolder   = true,
            Host       = "root.example",
            Credential = new CredentialReference(providerId, "vault-item-1"),
        }, TestContext.Current.CancellationToken);
        var sub = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name     = "Sub",
            IsFolder = true,
            ParentId = root.Id,
            Port     = 2222,
            Settings = { [ProfileInheritance.UsernameSettingKey] = JsonSerializer.SerializeToElement("sub-user") },
        }, TestContext.Current.CancellationToken);
        var child = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "app-1",
            ProtocolId = "fake",
            ParentId   = sub.Id,
            Inherit    = InheritanceMask.All,
        }, TestContext.Current.CancellationToken);

        var offered = new List<VaultProblem>();
        app.Tree.FixVault = ex =>
        {
            offered.Add(ex.Problem);
            app.Vault.Unlock();
            return Task.FromResult(true);
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, msg) => errors.Add(msg);

        await app.ConnectNodeAsync(child.Id);

        offered.Should().Equal(problem);
        errors.Should().BeEmpty();
        var connected = app.Connected.Should().ContainSingle().Subject;
        connected.Host.Should().Be("root.example");
        connected.Port.Should().Be(2222);
        connected.Username.Should().Be("sub-user");
        connected.Secret.Should().Be("vault-secret");
    }

    [AvaloniaFact]
    public async Task InheritedVaultCredential_WhenFixVaultCancelled_FailsWithVaultError()
    {
        using var app = new InheritedVaultApp("bitwarden", VaultProblem.Locked);
        var folder = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "Prod",
            IsFolder   = true,
            Host       = "prod.example",
            Credential = new CredentialReference("bitwarden", "vault-item-1"),
        }, TestContext.Current.CancellationToken);
        var child = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "web-1",
            ProtocolId = "fake",
            ParentId   = folder.Id,
            Inherit    = InheritanceMask.Host | InheritanceMask.Credential,
        }, TestContext.Current.CancellationToken);

        var offered = new List<VaultProblem>();
        app.Tree.FixVault = ex =>
        {
            offered.Add(ex.Problem);
            return Task.FromResult(false);
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, msg) => errors.Add(msg);

        await app.ConnectNodeAsync(child.Id);

        offered.Should().Equal(VaultProblem.Locked);
        errors.Should().Equal(LockedMessage);
        app.Connected.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task FolderVaultCredential_WithoutCredentialInheritanceFlag_DoesNotTriggerFixVault()
    {
        using var app = new InheritedVaultApp("bitwarden", VaultProblem.Locked);
        var folder = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "Prod",
            IsFolder   = true,
            Host       = "prod.example",
            Credential = new CredentialReference("bitwarden", "vault-item-1"),
        }, TestContext.Current.CancellationToken);
        var child = await app.Store.SaveAsync(new ConnectionProfile
        {
            Name       = "web-1",
            ProtocolId = "fake",
            ParentId   = folder.Id,
            Inherit    = InheritanceMask.Host,
        }, TestContext.Current.CancellationToken);

        var offered = new List<VaultProblem>();
        app.Tree.FixVault = ex =>
        {
            offered.Add(ex.Problem);
            return Task.FromResult(true);
        };
        var errors = new List<string>();
        app.Tree.ErrorOccurred += (_, msg) => errors.Add(msg);

        await app.ConnectNodeAsync(child.Id);

        offered.Should().BeEmpty();
        errors.Should().BeEmpty();
        var connected = app.Connected.Should().ContainSingle().Subject;
        connected.Host.Should().Be("prod.example");
        connected.Secret.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task BitwardenServerDown_OffersRetry_AndConnectsOnceServerIsBack()
    {
        using var server = new FakeVaultwardenServer();
        var key = server.AddAccount("me@example.com", "test-master-password");
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "item-1", "type": 1, "name": "{{FakeVaultwardenServer.Encrypt("prod", key)}}",
                  "login": { "username": "{{FakeVaultwardenServer.Encrypt("admin", key)}}", "password": "{{FakeVaultwardenServer.Encrypt("top-secret", key)}}" } }
              ]
            }
            """;

        var directory = Directory.CreateTempSubdirectory("polyterm-bitwarden-retry").FullName;
        var connected = new List<ConnectedSnapshot>();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(directory, "PolyTerm.db") });
            services.AddPolyTermBitwarden(new BitwardenProviderOptions { BaseUrl = server.BaseUrl });
            services.AddSingleton(BuildFakeDescriptor(connected));
            services.AddSingleton<IComPortWatcher>(new FakeComPortWatcher());
            services.AddTransient<ConnectionTreeViewModel>();
            await using var provider = services.BuildServiceProvider();

            var client = provider.GetRequiredService<BitwardenApiClient>();
            (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
                .Success.Should().BeTrue();

            var store = provider.GetRequiredService<IProfileStore>();
            var profile = await store.SaveAsync(new ConnectionProfile
            {
                Name       = "web-1",
                ProtocolId = "fake",
                Host       = "web.example",
                Credential = new CredentialReference(BitwardenVault.VaultId, "item-1"),
            }, TestContext.Current.CancellationToken);

            using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => "me@example.com"));
            var vault = monitor.Active!;
            var tree = provider.GetRequiredService<ConnectionTreeViewModel>();
            var prompts = new List<string>();
            tree.FixVault = problem => vault.FixAsync(problem,
                _ => throw new InvalidOperationException("No vault action was expected."),
                message =>
                {
                    prompts.Add(message);
                    server.SyncStatusCode = 200;
                    return Task.FromResult(true);
                });
            var errors = new List<string>();
            tree.ErrorOccurred += (_, msg) => errors.Add(msg);

            // Fail /api/sync only (revision-date stays 200) to confirm the prompt still appears without hitting revision-date.
            server.SyncStatusCode = 503;

            await tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            await tree.RootNodes.Single(n => n.Profile.Id == profile.Id).ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            prompts.Should().ContainSingle().Which.Should().Contain(server.BaseUrl).And.Contain("Retry");
            server.RevisionDateCallCount.Should().Be(0);
            errors.Should().BeEmpty();
            monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");
            var session = connected.Should().ContainSingle().Subject;
            session.Username.Should().Be("admin");
            session.Secret.Should().Be("top-secret");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task BitwardenServerDown_CancelThenServerBack_NextConnectClearsUnreachableStatus()
    {
        using var server = new FakeVaultwardenServer();
        var key = server.AddAccount("me@example.com", "test-master-password");
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "item-1", "type": 1, "name": "{{FakeVaultwardenServer.Encrypt("prod", key)}}",
                  "login": { "username": "{{FakeVaultwardenServer.Encrypt("admin", key)}}", "password": "{{FakeVaultwardenServer.Encrypt("top-secret", key)}}" } }
              ]
            }
            """;

        var directory = Directory.CreateTempSubdirectory("polyterm-bitwarden-recover").FullName;
        var connected = new List<ConnectedSnapshot>();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(directory, "PolyTerm.db") });
            services.AddPolyTermBitwarden(new BitwardenProviderOptions { BaseUrl = server.BaseUrl });
            services.AddSingleton(BuildFakeDescriptor(connected));
            services.AddSingleton<IComPortWatcher>(new FakeComPortWatcher());
            services.AddTransient<ConnectionTreeViewModel>();
            await using var provider = services.BuildServiceProvider();

            var client = provider.GetRequiredService<BitwardenApiClient>();
            (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
                .Success.Should().BeTrue();

            var store = provider.GetRequiredService<IProfileStore>();
            var profile = await store.SaveAsync(new ConnectionProfile
            {
                Name       = "web-1",
                ProtocolId = "fake",
                Host       = "web.example",
                Credential = new CredentialReference(BitwardenVault.VaultId, "item-1"),
            }, TestContext.Current.CancellationToken);

            using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => "me@example.com"));
            var vault = monitor.Active!;
            var tree = provider.GetRequiredService<ConnectionTreeViewModel>();
            var prompts = new List<string>();
            tree.FixVault = problem => vault.FixAsync(problem,
                _ => throw new InvalidOperationException("No vault action was expected."),
                message => { prompts.Add(message); return Task.FromResult(false); });
            var errors = new List<string>();
            tree.ErrorOccurred += (_, msg) => errors.Add(msg);

            await tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            var node = tree.RootNodes.Single(n => n.Profile.Id == profile.Id);

            // Connect while the server is down, then Cancel: status becomes Unreachable.
            server.SyncStatusCode = 503;
            await node.ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            prompts.Should().ContainSingle();
            errors.Should().ContainSingle();
            monitor.Status!.Text.Should().Be("Bitwarden: Unreachable");
            monitor.Status.IsDanger.Should().BeTrue();
            monitor.ProviderStatus!.Text.Should().Be("Bitwarden: Unreachable");

            // Bring the server back and connect again without calling Refresh Status: connects with no prompt and clears Unreachable.
            server.SyncStatusCode = 200;
            await node.ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            prompts.Should().ContainSingle("no prompt once the server is back");
            connected.Should().ContainSingle();
            monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");
            monitor.Status.IsSuccess.Should().BeTrue();
            monitor.ProviderStatus!.Text.Should().Be("Bitwarden: Unlocked");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task BitwardenStaleOutageFailure_AfterNewerConnectSucceeded_RetriesSilentlyAndKeepsUnlockedStatus()
    {
        using var server = new FakeVaultwardenServer();
        var key = server.AddAccount("me@example.com", "test-master-password");
        server.SyncResponseBody = $$"""
            {
              "profile": { "organizations": [] },
              "ciphers": [
                { "id": "item-1", "type": 1, "name": "{{FakeVaultwardenServer.Encrypt("prod", key)}}",
                  "login": { "username": "{{FakeVaultwardenServer.Encrypt("admin", key)}}", "password": "{{FakeVaultwardenServer.Encrypt("top-secret", key)}}" } }
              ]
            }
            """;

        var directory = Directory.CreateTempSubdirectory("polyterm-bitwarden-stale").FullName;
        var connected = new List<ConnectedSnapshot>();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(directory, "PolyTerm.db") });
            services.AddPolyTermBitwarden(new BitwardenProviderOptions { BaseUrl = server.BaseUrl });
            services.AddSingleton(BuildFakeDescriptor(connected));
            services.AddSingleton<IComPortWatcher>(new FakeComPortWatcher());
            services.AddTransient<ConnectionTreeViewModel>();
            await using var provider = services.BuildServiceProvider();

            var client = provider.GetRequiredService<BitwardenApiClient>();
            (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
                .Success.Should().BeTrue();

            var store = provider.GetRequiredService<IProfileStore>();
            var firstProfile = await store.SaveAsync(new ConnectionProfile
            {
                Name       = "web-1",
                ProtocolId = "fake",
                Host       = "web1.example",
                Credential = new CredentialReference(BitwardenVault.VaultId, "item-1"),
            }, TestContext.Current.CancellationToken);
            var secondProfile = await store.SaveAsync(new ConnectionProfile
            {
                Name       = "web-2",
                ProtocolId = "fake",
                Host       = "web2.example",
                Credential = new CredentialReference(BitwardenVault.VaultId, "item-1"),
            }, TestContext.Current.CancellationToken);

            using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => "me@example.com"));
            var vault = monitor.Active!;
            var tree = provider.GetRequiredService<ConnectionTreeViewModel>();
            var prompts = new List<string>();
            tree.FixVault = problem => vault.FixAsync(problem,
                _ => throw new InvalidOperationException("No vault action was expected."),
                message => { prompts.Add(message); return Task.FromResult(false); });
            var errors = new List<string>();
            tree.ErrorOccurred += (_, msg) => errors.Add(msg);

            await tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            var firstNode = tree.RootNodes.Single(n => n.Profile.Id == firstProfile.Id);
            var secondNode = tree.RootNodes.Single(n => n.Profile.Id == secondProfile.Id);

            // Start the first connect while the server hangs and will eventually fail with 503.
            var releaseStale = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.SyncStatusCode = 503;
            server.HoldSyncUntil = releaseStale.Task;
            var firstConnect = firstNode.ConnectCommand.ExecuteAsync(null);
            await server.SyncRequested.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Bring the server back and succeed on a second connect.
            server.HoldSyncUntil = null;
            server.SyncStatusCode = 200;
            await secondNode.ConnectCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();
            connected.Should().ContainSingle().Which.Host.Should().Be("web2.example");

            // Now the stale first connect's request fails: status stays Unlocked, no Retry prompt appears, and it retries silently.
            releaseStale.SetResult();
            await firstConnect;
            Dispatcher.UIThread.RunJobs();

            prompts.Should().BeEmpty();
            errors.Should().BeEmpty();
            connected.Select(c => c.Host).Should().BeEquivalentTo(["web1.example", "web2.example"]);
            monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");
            monitor.Status.IsSuccess.Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static IProtocolDescriptor BuildFakeDescriptor(List<ConnectedSnapshot> connected)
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
                var secret = context.Credential?.Secret is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes) : null;
                connected.Add(new ConnectedSnapshot(context.Profile.Host, context.Profile.Port, username, secret));
                return Task.CompletedTask;
            });
            return session.Object;
        });
        return descriptor.Object;
    }

    private sealed record ConnectedSnapshot(string? Host, int? Port, string? Username, string? Secret);

    /// <summary>
    /// Real <see cref="IProfileStore"/> and <see cref="ISessionManager"/> wired to <see cref="ConnectionTreeViewModel"/>
    /// with a lockable fake vault provider, verifying that folder-inherited vault credentials trigger
    /// <see cref="VaultUnavailableException"/> and <see cref="ConnectionTreeViewModel.FixVault"/> end to end (issue #591).
    /// </summary>
    private sealed class InheritedVaultApp : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("polyterm-inherited-vault").FullName;
        private readonly ServiceProvider _services;

        public IProfileStore Store => _services.GetRequiredService<IProfileStore>();
        public ConnectionTreeViewModel Tree { get; }
        public FakeVaultProvider Vault { get; }
        public List<ConnectedSnapshot> Connected { get; } = [];

        public InheritedVaultApp(string providerId, VaultProblem problem)
        {
            Vault = new FakeVaultProvider(providerId, problem);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddPolyTermEngine(new EngineOptions { DatabasePath = Path.Combine(_directory, "PolyTerm.db") });
            services.RemoveAll<ICredentialProvider>();
            services.AddSingleton<ICredentialProvider>(Vault);
            services.AddSingleton(BuildDescriptor());
            services.AddSingleton<IComPortWatcher>(new FakeComPortWatcher());
            services.AddTransient<ConnectionTreeViewModel>();
            _services = services.BuildServiceProvider();
            Tree = _services.GetRequiredService<ConnectionTreeViewModel>();
        }

        public async Task ConnectNodeAsync(Guid profileId)
        {
            await Tree.LoadAsync();
            Dispatcher.UIThread.RunJobs();
            var node = FindNode(Tree.RootNodes, profileId)
                ?? throw new InvalidOperationException($"Node {profileId} not found.");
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

        private IProtocolDescriptor BuildDescriptor()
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
                    var secret = context.Credential?.Secret is { Length: > 0 } bytes ? Encoding.UTF8.GetString(bytes) : null;
                    Connected.Add(new ConnectedSnapshot(context.Profile.Host, context.Profile.Port, username, secret));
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

        internal sealed class FakeVaultProvider(string providerId, VaultProblem problem) : ICredentialProvider
        {
            private bool _unlocked;

            public string ProviderId => providerId;
            public string DisplayName => providerId;

            public void Unlock() => _unlocked = true;

            public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(_unlocked);

            public Task<IReadOnlyList<CredentialSummary>> BrowseAsync(CancellationToken ct = default) =>
                Task.FromResult<IReadOnlyList<CredentialSummary>>([]);

            public Task<CredentialMaterial> ResolveAsync(CredentialReference reference, CancellationToken ct = default)
            {
                if (!_unlocked)
                    throw new VaultUnavailableException(problem, LockedMessage);

                return Task.FromResult(new CredentialMaterial
                {
                    Username = "vault-user",
                    Secret   = Encoding.UTF8.GetBytes("vault-secret"),
                });
            }
        }
    }
}
