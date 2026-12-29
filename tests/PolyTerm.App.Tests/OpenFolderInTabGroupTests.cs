using System.Collections.Concurrent;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Serial;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers "Open All in Tab Group" on connection folders (issues #726, #822): direct children only, overriding saved
/// default groups for those tabs, reusing an existing group, folder-order tab placement and active-tab behaviour,
/// confirmation above 5 connections, parallel connects, prompt queueing, cancellation and combined failure summaries.
/// </summary>
public sealed class OpenFolderInTabGroupTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; set; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private sealed class Harness
    {
        public Mock<IProfileStore> Store { get; } = new();
        public Mock<ISessionManager> Sessions { get; } = new();
        public Mock<IProtocolRegistry> Registry { get; } = new();
        public FakeComPortWatcher Watcher { get; } = new();
        public ConnectPromptQueue PromptQueue { get; } = new();
        public ConnectionTreeViewModel Tree { get; }
        public MainViewModel Main { get; }

        private readonly Dictionary<Guid, ConnectionProfile> _profiles = [];
        private readonly Dictionary<Guid, Func<CancellationToken, Task<IProtocolSession>>> _openHandlers = [];
        private readonly Dictionary<Guid, Func<TypedLogin, CancellationToken, Task<IProtocolSession>>> _loginHandlers = [];

        public Harness(IEnumerable<ConnectionProfile> profiles, IReadOnlySet<string>? unavailableProtocols = null)
        {
            var list = profiles.ToList();
            foreach (var p in list) _profiles[p.Id] = p;

            Store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(list);
            Store.Setup(s => s.ResolveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid id, CancellationToken _) => _profiles[id]);

            Registry.Setup(r => r.Find(It.IsAny<string>())).Returns((string protocolId) =>
            {
                if (unavailableProtocols?.Contains(protocolId) == true)
                {
                    var d = new Mock<IProtocolDescriptor>();
                    string? reason = "Unavailable here";
                    d.Setup(x => x.IsAvailable(out reason)).Returns(false);
                    return d.Object;
                }
                return null;
            });

            Sessions.Setup(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, CancellationToken ct) =>
                    _openHandlers.TryGetValue(id, out var handler)
                        ? handler(ct)
                        : OpenSuccessAsync(_profiles[id]));

            Sessions.Setup(s => s.OpenWithLoginAsync(It.IsAny<Guid>(), It.IsAny<TypedLogin>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, TypedLogin login, CancellationToken ct) =>
                    _loginHandlers.TryGetValue(id, out var handler)
                        ? handler(login, ct)
                        : OpenSuccessAsync(_profiles[id]));

            Tree = new ConnectionTreeViewModel(Store.Object, Sessions.Object, Registry.Object, Watcher, promptQueue: PromptQueue);
            Main = new MainViewModel(Sessions.Object, Tree);
        }

        public void OnOpen(Guid profileId, Func<CancellationToken, Task<IProtocolSession>> handler) =>
            _openHandlers[profileId] = handler;

        public void OnOpenWithLogin(Guid profileId, Func<TypedLogin, CancellationToken, Task<IProtocolSession>> handler) =>
            _loginHandlers[profileId] = handler;

        public Task<IProtocolSession> OpenSuccessAsync(ConnectionProfile profile, bool externalOnly = false)
        {
            var session = new Mock<IProtocolSession>();
            session.Setup(s => s.SessionId).Returns(Guid.NewGuid());
            session.Setup(s => s.Profile).Returns(profile);
            session.Setup(s => s.State).Returns(SessionState.Connected);
            if (!externalOnly)
                session.Setup(s => s.Terminal).Returns(Mock.Of<ITerminalChannel>());

            Sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session.Object, IsSaved = true });
            return Task.FromResult(session.Object);
        }

        public async Task LoadAsync()
        {
            await Tree.LoadAsync();
            await Dispatcher.UIThread.InvokeAsync(() => { });
        }

        public static async Task SettleUiAsync() =>
            await Dispatcher.UIThread.InvokeAsync(() => { });
    }

    private static ConnectionProfile Folder(string name, Guid? parentId = null) =>
        new() { Id = Guid.NewGuid(), Name = name, IsFolder = true, ParentId = parentId };

    private static ConnectionProfile Conn(string name, Guid? parentId = null, string protocol = "ssh", string? defaultGroup = null)
    {
        var profile = new ConnectionProfile { Id = Guid.NewGuid(), Name = name, ProtocolId = protocol, ParentId = parentId };
        if (defaultGroup is not null)
            profile.Settings["tabGroup"] = JsonSerializer.SerializeToElement(defaultGroup);
        return profile;
    }

    // ── Visibility ───────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task Visibility_OnlySavedFoldersWithDirectAvailableConnectionsCanOpenAll()
    {
        var prod = Folder("Prod");
        var prodWeb = Conn("web-1", prod.Id);
        var empty = Folder("Empty");
        var parentOnly = Folder("Parent");
        var childFolder = Folder("Nested", parentOnly.Id);
        var nestedConn = Conn("nested-1", childFolder.Id);
        var unavailFolder = Folder("Windows");
        var unavailRdp = Conn("rdp-1", unavailFolder.Id, protocol: "rdp");

        var h = new Harness(
            [prod, prodWeb, empty, parentOnly, childFolder, nestedConn, unavailFolder, unavailRdp],
            unavailableProtocols: new HashSet<string> { "rdp" });
        h.Watcher.CurrentPorts = Enumerable.Range(1, 5)
            .Select(i => new DetectedComPort($"COM{i}", $"USB ({i})")).ToArray();
        await h.LoadAsync();

        var prodNode = h.Tree.RootNodes.Single(n => n.Name == "Prod");
        var emptyNode = h.Tree.RootNodes.Single(n => n.Name == "Empty");
        var parentNode = h.Tree.RootNodes.Single(n => n.Name == "Parent");
        var nestedFolderNode = parentNode.Children.Single(n => n.Name == "Nested");
        var unavailNode = h.Tree.RootNodes.Single(n => n.Name == "Windows");
        var adHocFolder = h.Tree.RootNodes.Single(n => n.IsAdHoc && n.IsFolder);

        prodNode.CanOpenAllInTabGroup.Should().BeTrue();
        prodNode.HasConnectAction.Should().BeTrue();
        prodNode.Children.Single().CanOpenAllInTabGroup.Should().BeFalse();
        prodNode.Children.Single().HasConnectAction.Should().BeTrue();

        emptyNode.CanOpenAllInTabGroup.Should().BeFalse();
        emptyNode.HasConnectAction.Should().BeFalse();

        parentNode.CanOpenAllInTabGroup.Should().BeFalse("subfolders alone do not enable Open All");
        nestedFolderNode.CanOpenAllInTabGroup.Should().BeTrue();

        unavailNode.CanOpenAllInTabGroup.Should().BeFalse("unavailable protocols cannot connect");
        adHocFolder.CanOpenAllInTabGroup.Should().BeFalse("ad-hoc detected COM ports folder is excluded");
    }

    // ── Direct children, default group override, reusing existing group ──────

    [AvaloniaFact]
    public async Task OpenAll_OpensOnlyDirectAvailableConnections_InFolderGroup_IgnoringSubfolders()
    {
        var prod = Folder("Prod");
        var sub = Folder("Sub", prod.Id);
        var web1 = Conn("web-1", prod.Id);
        var web2 = Conn("web-2", prod.Id);
        var unavail = Conn("rdp-1", prod.Id, protocol: "rdp");
        var subConn = Conn("sub-1", sub.Id);

        var h = new Harness([prod, sub, web1, web2, unavail, subConn],
            unavailableProtocols: new HashSet<string> { "rdp" });
        await h.LoadAsync();

        var prodNode = h.Tree.RootNodes.Single(n => n.Name == "Prod");
        await prodNode.OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().BeEquivalentTo(["web-1", "web-2"]);
        h.Main.Groups.All.Should().ContainSingle().Which.Name.Should().Be("Prod");
        var group = h.Main.Groups.All.Single();
        h.Main.Tabs.Should().OnlyContain(t => t.Group == group);
    }

    [AvaloniaFact]
    public async Task OpenAll_OverridesSavedDefaultTabGroup_WithoutChangingSavedConnection()
    {
        var prod = Folder("Prod");
        var web1 = Conn("web-1", prod.Id, defaultGroup: "Staging");
        var web2 = Conn("web-2", prod.Id);

        var h = new Harness([prod, web1, web2]);
        await h.LoadAsync();

        var prodNode = h.Tree.RootNodes.Single(n => n.Name == "Prod");
        await prodNode.OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Groups.All.Should().ContainSingle().Which.Name.Should().Be("Prod");
        h.Main.Groups.Find("Staging").Should().BeNull("saved default group must not be created or touched");
        h.Main.Tabs.Should().HaveCount(2).And.OnlyContain(t => t.Group!.Name == "Prod");
        web1.Settings.GetTabGroup().Should().Be("Staging", "saved default on the connection stays unchanged");
    }

    [AvaloniaFact]
    public async Task OpenAll_ReusesExistingTabGroupCaseInsensitively_KeepingItsColour()
    {
        var prod = Folder("Prod");
        var web1 = Conn("web-1", prod.Id);

        var h = new Harness([prod, web1]);
        var existing = h.Main.Groups.GetOrCreate("prod", "Red");
        await h.LoadAsync();

        await h.Tree.RootNodes.Single(n => n.Name == "Prod").OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Groups.All.Should().ContainSingle().Which.Should().BeSameAs(existing);
        existing.Color.Should().Be("Red");
        h.Main.Tabs.Should().ContainSingle().Which.Group.Should().BeSameAs(existing);
    }

    [AvaloniaFact]
    public async Task OpenAll_GroupRenamedMidBatch_RemainingTabsJoinTheRenamedGroup()
    {
        var prod = Folder("Prod");
        var fast = Conn("a-fast", prod.Id);
        var slow = Conn("b-slow", prod.Id);

        var fastOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, fast, slow]);
        h.OnOpen(fast.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(fast);
            fastOpened.SetResult();
            return s;
        });
        h.OnOpen(slow.Id, async _ =>
        {
            await releaseSlow.Task;
            return await h.OpenSuccessAsync(slow);
        });
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastOpened.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        var group = h.Main.Groups.Find("Prod");
        group.Should().NotBeNull();
        h.Main.Groups.Rename(group!, "Production");

        releaseSlow.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Groups.All.Should().ContainSingle().Which.Name.Should().Be("Production");
        h.Main.Tabs.Should().HaveCount(2).And.OnlyContain(t => t.Group == group);
    }

    // ── Confirmation threshold ───────────────────────────────────────────────

    [AvaloniaFact]
    public async Task Confirmation_FiveConnectionsOpensWithoutAsking()
    {
        var prod = Folder("Prod");
        var conns = Enumerable.Range(1, 5).Select(i => Conn($"web-{i}", prod.Id)).ToList();

        var h = new Harness([prod, .. conns]);
        var asked = false;
        h.Tree.ConfirmOpenFolder = (_, _) => { asked = true; return Task.FromResult(true); };
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        asked.Should().BeFalse();
        h.Main.Tabs.Should().HaveCount(5);
    }

    [AvaloniaFact]
    public async Task Confirmation_MoreThanFiveConnections_CancellingOpensNothingAndCreatesNoGroup()
    {
        var prod = Folder("Prod");
        var conns = Enumerable.Range(1, 6).Select(i => Conn($"web-{i}", prod.Id)).ToList();

        var h = new Harness([prod, .. conns]);
        (string Name, int Count)? prompt = null;
        h.Tree.ConfirmOpenFolder = (name, count) => { prompt = (name, count); return Task.FromResult(false); };
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        prompt.Should().Be(("Prod", 6));
        h.Main.Tabs.Should().BeEmpty();
        h.Main.Groups.All.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Confirmation_MoreThanFiveConnections_ConfirmingOpensAll()
    {
        var prod = Folder("Prod");
        var conns = Enumerable.Range(1, 6).Select(i => Conn($"web-{i}", prod.Id)).ToList();

        var h = new Harness([prod, .. conns]);
        h.Tree.ConfirmOpenFolder = (_, _) => Task.FromResult(true);
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Should().HaveCount(6).And.OnlyContain(t => t.Group!.Name == "Prod");
    }

    // ── Parallelism, prompt queueing and cancellation ────────────────────────

    [AvaloniaFact]
    public async Task OpenAll_ConnectsInParallel()
    {
        var prod = Folder("Prod");
        var c1 = Conn("a", prod.Id);
        var c2 = Conn("b", prod.Id);
        var c3 = Conn("c", prod.Id);

        var started = 0;
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, c1, c2, c3]);
        foreach (var c in new[] { c1, c2, c3 })
        {
            var profile = c;
            h.OnOpen(profile.Id, async _ =>
            {
                if (Interlocked.Increment(ref started) == 3) allStarted.TrySetResult();
                await allStarted.Task;
                return await h.OpenSuccessAsync(profile);
            });
        }
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Should().HaveCount(3);
    }

    [AvaloniaFact]
    public async Task OpenAll_LoginPromptsQueueOneAtATime_CancellingSkipsOnlyThatConnection()
    {
        var prod = Folder("Prod");
        var direct = Conn("a-direct", prod.Id);
        var cancelled = Conn("b-cancel", prod.Id);
        var prompted = Conn("c-prompt", prod.Id);

        var h = new Harness([prod, direct, cancelled, prompted]);
        h.OnOpen(cancelled.Id, _ => Task.FromException<IProtocolSession>(new CredentialFailureException(CredentialFailure.Missing)));
        h.OnOpen(prompted.Id, _ => Task.FromException<IProtocolSession>(new CredentialFailureException(CredentialFailure.Missing)));

        var activePrompts = 0;
        var maxConcurrentPrompts = 0;
        var promptedNames = new ConcurrentBag<string>();
        h.Tree.AskForLogin = async req =>
        {
            var now = Interlocked.Increment(ref activePrompts);
            maxConcurrentPrompts = Math.Max(maxConcurrentPrompts, now);
            promptedNames.Add(req.ConnectionName);
            await Task.Delay(30);
            Interlocked.Decrement(ref activePrompts);
            return req.ConnectionName == "b-cancel"
                ? null
                : new LoginPromptResult(new TypedLogin { Username = "alice", Password = "not-a-real-password" }, Save: false);
        };

        await h.LoadAsync();
        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        maxConcurrentPrompts.Should().Be(1, "login dialogs must never stack");
        promptedNames.Should().BeEquivalentTo(["b-cancel", "c-prompt"]);
        h.Main.Tabs.Select(t => t.Title).Should().BeEquivalentTo(["a-direct", "c-prompt"]);
        h.Main.Tabs.Should().OnlyContain(t => t.Group!.Name == "Prod");
        h.Main.ConnectionError.Should().BeNull("cancelling a login prompt skips that connection cleanly");
    }

    [AvaloniaFact]
    public async Task OpenAll_VaultUnlockCancelledOnce_DoesNotPromptAgain_AndSummarisesFailures()
    {
        var prod = Folder("Prod");
        var v1 = Conn("v-1", prod.Id);
        var v2 = Conn("v-2", prod.Id);
        var ok = Conn("ok-1", prod.Id);

        var h = new Harness([prod, v1, v2, ok]);
        h.OnOpen(v1.Id, _ => Task.FromException<IProtocolSession>(new VaultUnavailableException(VaultProblem.Locked, "Vault is locked.")));
        h.OnOpen(v2.Id, _ => Task.FromException<IProtocolSession>(new VaultUnavailableException(VaultProblem.Locked, "Vault is locked.")));

        var vaultPrompts = 0;
        h.Tree.FixVault = _ =>
        {
            Interlocked.Increment(ref vaultPrompts);
            return Task.FromResult(false);
        };

        await h.LoadAsync();
        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        vaultPrompts.Should().Be(1, "declining the vault unlock should not re-prompt for every connection in the folder");
        h.Main.Tabs.Select(t => t.Title).Should().Equal("ok-1");
        h.Main.ConnectionError.Should().Be("Couldn't open 2 of 3 connections in Prod (v-1, v-2): Vault is locked.");
    }

    [AvaloniaFact]
    public async Task OpenAll_PreConnectWarning_AskedOncePerProtocol()
    {
        var prod = Folder("Prod");
        var rdp1 = Conn("rdp-1", prod.Id, protocol: "rdp");
        var rdp2 = Conn("rdp-2", prod.Id, protocol: "rdp");
        var ssh1 = Conn("ssh-1", prod.Id, protocol: "ssh");

        var h = new Harness([prod, rdp1, rdp2, ssh1]);
        var askedProtocols = new List<string>();
        h.Tree.ConfirmBeforeConnect = protocolId =>
        {
            askedProtocols.Add(protocolId);
            return Task.FromResult(protocolId != "rdp");
        };

        await h.LoadAsync();
        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        askedProtocols.Count(p => p == "rdp").Should().Be(1);
        h.Main.Tabs.Select(t => t.Title).Should().Equal("ssh-1");
        h.Main.ConnectionError.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task SharedPromptQueue_SerialisesLoginAndHostKeyDialogs()
    {
        var prod = Folder("Prod");
        var loginConn = Conn("a-login", prod.Id);
        var hostKeyConn = Conn("b-hostkey", prod.Id);

        var h = new Harness([prod, loginConn, hostKeyConn]);

        var activeDialogs = 0;
        var maxConcurrentDialogs = 0;
        var hostKeyService = new HostKeyChangePromptService(async (_, ct) =>
        {
            var now = Interlocked.Increment(ref activeDialogs);
            maxConcurrentDialogs = Math.Max(maxConcurrentDialogs, now);
            await Task.Delay(40, ct);
            Interlocked.Decrement(ref activeDialogs);
            return HostKeyChangeChoice.TrustOnce;
        }, h.PromptQueue);

        h.OnOpen(loginConn.Id, _ => Task.FromException<IProtocolSession>(new CredentialFailureException(CredentialFailure.Missing)));
        h.OnOpen(hostKeyConn.Id, async ct =>
        {
            var info = new HostKeyChangeInfo("b.test", 22, "ssh-ed25519", "ssh-ed25519", "AQL/", DateTimeOffset.UtcNow, "AwT+");
            await hostKeyService.AskAsync(info, ct);
            return await h.OpenSuccessAsync(hostKeyConn);
        });
        h.Tree.AskForLogin = async _ =>
        {
            var now = Interlocked.Increment(ref activeDialogs);
            maxConcurrentDialogs = Math.Max(maxConcurrentDialogs, now);
            await Task.Delay(40);
            Interlocked.Decrement(ref activeDialogs);
            return new LoginPromptResult(new TypedLogin { Username = "alice", Password = "not-a-real-password" }, Save: false);
        };

        await h.LoadAsync();
        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        maxConcurrentDialogs.Should().Be(1, "login and host-key prompts share one queue");
        h.Main.Tabs.Should().HaveCount(2);
    }

    // ── Error summaries and edge cases ───────────────────────────────────────

    [AvaloniaFact]
    public async Task Failures_NotWipedBySlowerSiblingSuccess_AndSummarisedInTreeOrder()
    {
        var prod = Folder("Prod");
        var failsFirst = Conn("a-fail", prod.Id);
        var failsSecond = Conn("b-fail", prod.Id);
        var succeedsLast = Conn("c-slow", prod.Id);

        var failuresDone = 0;
        var bothFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, failsFirst, failsSecond, succeedsLast]);
        h.OnOpen(failsFirst.Id, _ =>
        {
            if (Interlocked.Increment(ref failuresDone) == 2) bothFailed.TrySetResult();
            return Task.FromException<IProtocolSession>(new InvalidOperationException("Connection refused"));
        });
        h.OnOpen(failsSecond.Id, _ =>
        {
            if (Interlocked.Increment(ref failuresDone) == 2) bothFailed.TrySetResult();
            return Task.FromException<IProtocolSession>(new InvalidOperationException("Timed out"));
        });
        h.OnOpen(succeedsLast.Id, async ct =>
        {
            await bothFailed.Task;
            await Task.Delay(30, ct);
            return await h.OpenSuccessAsync(succeedsLast);
        });

        await h.LoadAsync();
        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("c-slow");
        h.Main.ConnectionError.Should().Be("Couldn't open 2 of 3 connections in Prod: a-fail (Connection refused); b-fail (Timed out)");
    }

    [AvaloniaFact]
    public async Task AllFail_LeavesNoEmptyTabGroup()
    {
        var prod = Folder("Prod");
        var c1 = Conn("web-1", prod.Id);

        var h = new Harness([prod, c1]);
        h.OnOpen(c1.Id, _ => Task.FromException<IProtocolSession>(new InvalidOperationException("Host unreachable")));
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Should().BeEmpty();
        h.Main.Groups.All.Should().BeEmpty("a group is not created until at least one tab opens");
        h.Main.ConnectionError.Should().Be("Couldn't open web-1 in Prod: Host unreachable");
    }

    [AvaloniaFact]
    public async Task ExternalOnlySession_CreatesNoEmptyGroup_AndDoesNotLeakOverrideToLaterConnect()
    {
        var prod = Folder("Prod");
        var web = Conn("docs", prod.Id, protocol: "http", defaultGroup: "Docs");

        var h = new Harness([prod, web]);
        var calls = 0;
        h.OnOpen(web.Id, _ => h.OpenSuccessAsync(web, externalOnly: Interlocked.Increment(ref calls) == 1));
        await h.LoadAsync();

        await h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Should().BeEmpty();
        h.Main.Groups.All.Should().BeEmpty();

        // A later normal connect for the same profile uses its own default group, not the discarded folder override.
        await h.Tree.RootNodes.Single().Children.Single().ConnectCommand.ExecuteAsync(null);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Should().ContainSingle().Which.Group!.Name.Should().Be("Docs");
    }

    // ── Headless UI: context menu on TreeView folder row ─────────────────────

    [AvaloniaFact]
    public async Task FolderContextMenu_ShowsOpenAllInTabGroup_AndOpensFolderOnClick()
    {
        var prod = Folder("Prod");
        var empty = Folder("Empty");
        var web1 = Conn("web-1", prod.Id);
        var web2 = Conn("web-2", prod.Id);

        var h = new Harness([prod, empty, web1, web2]);
        await h.LoadAsync();

        ThemeTestHost.FluentApp();
        var window = new MainWindow { Width = 1200, Height = 500, OpenSessions = () => 0 };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = h.Main;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var prodNode = h.Tree.RootNodes.Single(n => n.Name == "Prod");
            var emptyNode = h.Tree.RootNodes.Single(n => n.Name == "Empty");

            var emptyOwner = window.GetVisualDescendants().OfType<Control>()
                .Single(c => ReferenceEquals(c.DataContext, emptyNode) && c.ContextMenu is not null);
            emptyOwner.RaiseEvent(new ContextRequestedEventArgs());
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            emptyOwner.ContextMenu!.Items.OfType<MenuItem>()
                .Single(m => m.Header?.ToString() == "Open All in Tab Group")
                .IsVisible.Should().BeFalse();
            emptyOwner.ContextMenu.Close();
            Dispatcher.UIThread.RunJobs();

            var prodOwner = window.GetVisualDescendants().OfType<Control>()
                .Single(c => ReferenceEquals(c.DataContext, prodNode) && c.ContextMenu is not null);
            var menu = prodOwner.ContextMenu!;

            prodOwner.RaiseEvent(new ContextRequestedEventArgs());
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            menu.IsOpen.Should().BeTrue();
            menu.Items.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Connect").IsVisible.Should().BeFalse();
            var openAllItem = menu.Items.OfType<MenuItem>().Single(m => m.Header?.ToString() == "Open All in Tab Group");
            openAllItem.IsVisible.Should().BeTrue();

            var center = openAllItem.TranslatePoint(new Point(openAllItem.Bounds.Width / 2, openAllItem.Bounds.Height / 2), window);
            center.Should().NotBeNull();
            window.MouseMove(center!.Value);
            window.MouseDown(center.Value, MouseButton.Left);
            window.MouseUp(center.Value, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (h.Main.Tabs.Count < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
                await Harness.SettleUiAsync();
            }

            h.Main.Tabs.Select(t => t.Title).Should().Equal("web-1", "web-2");
            h.Main.Tabs.Should().OnlyContain(t => t.Group!.Name == "Prod");
        }
        finally
        {
            window.Close();
        }
    }

    // ── Folder order and active tab (#822) ───────────────────────────────────

    [AvaloniaFact]
    public async Task OpenAll_OutOfOrderCompletion_PlacesTabsInFolderOrder_AndActivatesFirst()
    {
        var prod = Folder("Prod");
        var c1 = Conn("a-first", prod.Id);
        var c2 = Conn("b-second", prod.Id);
        var c3 = Conn("c-third", prod.Id);
        var c4 = Conn("d-fourth", prod.Id);

        var gates = new[] { c1, c2, c3, c4 }.ToDictionary(
            c => c.Id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        var h = new Harness([prod, c1, c2, c3, c4]);
        foreach (var profile in new[] { c1, c2, c3, c4 })
        {
            var p = profile;
            h.OnOpen(p.Id, async _ =>
            {
                await gates[p.Id].Task;
                return await h.OpenSuccessAsync(p);
            });
        }
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);

        // Complete in scrambled order: d, b, a, c.
        foreach (var p in new[] { c4, c2, c1, c3 })
        {
            gates[p.Id].SetResult();
            await Harness.SettleUiAsync();
            // Let the posted UI callback run before releasing the next connection.
            await Task.Delay(15);
            await Harness.SettleUiAsync();
        }

        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a-first", "b-second", "c-third", "d-fourth");
        h.Main.Tabs.Select(t => t.IsFirstInGroup).Should().Equal(true, false, false, false);
        h.Main.ActiveTab!.Title.Should().Be("a-first");
    }

    [AvaloniaFact]
    public async Task OpenAll_SlowPromptedConnection_InsertsInFolderSlot_NotAtEnd()
    {
        var prod = Folder("Prod");
        var prompted = Conn("a-prompt", prod.Id);
        var fast1 = Conn("b-fast", prod.Id);
        var fast2 = Conn("c-fast", prod.Id);

        var promptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrompt = new TaskCompletionSource<LoginPromptResult?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, prompted, fast1, fast2]);
        h.OnOpen(prompted.Id, _ => Task.FromException<IProtocolSession>(new CredentialFailureException(CredentialFailure.Missing)));
        h.Tree.AskForLogin = _ =>
        {
            promptStarted.TrySetResult();
            return releasePrompt.Task;
        };
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("b-fast", "c-fast");

        releasePrompt.SetResult(new LoginPromptResult(new TypedLogin { Username = "alice", Password = "not-a-real-password" }, Save: false));
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a-prompt", "b-fast", "c-fast");
        h.Main.Tabs.Select(t => t.IsFirstInGroup).Should().Equal(true, false, false);
    }

    [AvaloniaFact]
    public async Task OpenAll_ExistingTabsInGroup_StayFirst_NewBatchFollowsInFolderOrder()
    {
        var prod = Folder("Prod");
        var existing1 = Conn("z-existing-1", defaultGroup: "Prod");
        var existing2 = Conn("z-existing-2", defaultGroup: "Prod");
        var other = Conn("other-1", defaultGroup: "Other");
        var a = Conn("a-1", prod.Id);
        var b = Conn("b-2", prod.Id);
        var c = Conn("c-3", prod.Id);

        var gates = new[] { a, b, c }.ToDictionary(
            x => x.Id,
            _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        var h = new Harness([prod, existing1, existing2, other, a, b, c]);
        foreach (var profile in new[] { a, b, c })
        {
            var p = profile;
            h.OnOpen(p.Id, async _ =>
            {
                await gates[p.Id].Task;
                return await h.OpenSuccessAsync(p);
            });
        }
        await h.LoadAsync();

        await h.OpenSuccessAsync(existing1);
        await h.OpenSuccessAsync(existing2);
        await h.OpenSuccessAsync(other);
        await Harness.SettleUiAsync();

        var openTask = h.Tree.RootNodes.Single(n => n.Name == "Prod").OpenAllInTabGroupCommand.ExecuteAsync(null);

        foreach (var p in new[] { c, b, a })
        {
            gates[p.Id].SetResult();
            await Task.Delay(15);
            await Harness.SettleUiAsync();
        }

        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("z-existing-1", "z-existing-2", "a-1", "b-2", "c-3", "other-1");
        h.Main.Tabs.Select(t => t.IsFirstInGroup).Should().Equal(true, false, false, false, false, true);
    }

    [AvaloniaFact]
    public async Task OpenAll_TabMovedByHandWithinGroup_StaysWherePut_OthersKeepFolderOrder()
    {
        var prod = Folder("Prod");
        var a = Conn("a", prod.Id);
        var b = Conn("b", prod.Id);
        var c = Conn("c", prod.Id);
        var d = Conn("d", prod.Id);

        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCount = 0;
        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, a, b, c, d]);
        h.OnOpen(a.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(a);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(d.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(d);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(b.Id, async _ => { await releaseB.Task; return await h.OpenSuccessAsync(b); });
        h.OnOpen(c.Id, async _ => { await releaseC.Task; return await h.OpenSuccessAsync(c); });
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a", "d");

        // Drag d before a by hand while b and c are still connecting.
        var group = h.Main.Groups.Find("Prod")!;
        var tabD = h.Main.Tabs.Single(t => t.Title == "d");
        h.Main.Groups.MoveTab(tabD, 0, group);
        h.Main.Tabs.Select(t => t.Title).Should().Equal("d", "a");

        releaseC.SetResult();
        await Task.Delay(15);
        await Harness.SettleUiAsync();
        releaseB.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("d", "a", "b", "c");
    }

    [AvaloniaFact]
    public async Task OpenAll_TabMovedOutOfGroupByHand_StaysOut_OthersKeepFolderOrder()
    {
        var prod = Folder("Prod");
        var a = Conn("a", prod.Id);
        var b = Conn("b", prod.Id);
        var c = Conn("c", prod.Id);

        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastCount = 0;
        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, a, b, c]);
        h.OnOpen(a.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(a);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(c.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(c);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(b.Id, async _ => { await releaseB.Task; return await h.OpenSuccessAsync(b); });
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        var tabC = h.Main.Tabs.Single(t => t.Title == "c");
        h.Main.Groups.SetGroup(tabC, null);

        releaseB.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a", "b", "c");
        h.Main.Tabs[0].Group!.Name.Should().Be("Prod");
        h.Main.Tabs[1].Group!.Name.Should().Be("Prod");
        h.Main.Tabs[2].Group.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task OpenAll_WholeGroupMovedMidBatch_LateTabsStillSlotInFolderOrder()
    {
        var prod = Folder("Prod");
        var other = Conn("other", defaultGroup: "Other");
        var a = Conn("a-slow", prod.Id);
        var b = Conn("b-fast", prod.Id);

        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, other, a, b]);
        h.OnOpen(b.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(b);
            fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(a.Id, async _ => { await releaseA.Task; return await h.OpenSuccessAsync(a); });
        await h.LoadAsync();

        await h.OpenSuccessAsync(other);
        await Harness.SettleUiAsync();

        var openTask = h.Tree.RootNodes.Single(n => n.Name == "Prod").OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        var prodGroup = h.Main.Groups.Find("Prod")!;
        h.Main.Groups.MoveGroup(prodGroup, 0);
        h.Main.Tabs.Select(t => t.Title).Should().Equal("b-fast", "other");

        releaseA.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a-slow", "b-fast", "other");
    }

    [AvaloniaFact]
    public async Task OpenAll_GroupMergedIntoAnotherMidBatch_LateTabsJoinMergedGroupInFolderOrder()
    {
        var prod = Folder("Prod");
        var existing = Conn("o-1", defaultGroup: "Other");
        var a = Conn("a-slow", prod.Id);
        var b = Conn("b-fast", prod.Id);

        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, existing, a, b]);
        h.OnOpen(b.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(b);
            fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(a.Id, async _ => { await releaseA.Task; return await h.OpenSuccessAsync(a); });
        await h.LoadAsync();

        await h.OpenSuccessAsync(existing);
        await Harness.SettleUiAsync();

        var openTask = h.Tree.RootNodes.Single(n => n.Name == "Prod").OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        var prodGroup = h.Main.Groups.Find("Prod")!;
        h.Main.Groups.Rename(prodGroup, "Other");

        releaseA.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("o-1", "a-slow", "b-fast");
        h.Main.Tabs.Should().OnlyContain(t => t.Group!.Name == "Other");
    }

    [AvaloniaFact]
    public async Task OpenAll_ActiveTab_DoesNotStealFocusAfterUserSwitchesAway()
    {
        var prod = Folder("Prod");
        var other = Conn("other");
        var a = Conn("a-slow", prod.Id);
        var b = Conn("b-fast", prod.Id);
        var c = Conn("c-slower", prod.Id);

        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseC = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, other, a, b, c]);
        h.OnOpen(b.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(b);
            fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(a.Id, async _ => { await releaseA.Task; return await h.OpenSuccessAsync(a); });
        h.OnOpen(c.Id, async _ => { await releaseC.Task; return await h.OpenSuccessAsync(c); });
        await h.LoadAsync();

        await h.OpenSuccessAsync(other);
        await Harness.SettleUiAsync();
        var otherTab = h.Main.Tabs.Single();

        var openTask = h.Tree.RootNodes.Single(n => n.Name == "Prod").OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        h.Main.ActiveTab!.Title.Should().Be("b-fast");

        // User switches back to their previous tab while a and c are still connecting.
        h.Main.ActiveTab = otherTab;

        releaseA.SetResult();
        releaseC.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("other", "a-slow", "b-fast", "c-slower");
        h.Main.ActiveTab.Should().BeSameAs(otherTab, "late batch tabs must not steal focus after the user switched tabs");
    }

    [AvaloniaFact]
    public async Task OpenAll_ActiveTab_FirstOpenedStaysActiveWhenLaterTabsFinish()
    {
        var prod = Folder("Prod");
        var a = Conn("a-fast", prod.Id);
        var b = Conn("b-slow", prod.Id);
        var c = Conn("c-slow", prod.Id);

        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, a, b, c]);
        h.OnOpen(a.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(a);
            fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(b.Id, async _ => { await releaseRest.Task; return await h.OpenSuccessAsync(b); });
        h.OnOpen(c.Id, async _ => { await releaseRest.Task; return await h.OpenSuccessAsync(c); });
        await h.LoadAsync();

        var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
        await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Harness.SettleUiAsync();

        h.Main.ActiveTab!.Title.Should().Be("a-fast");

        releaseRest.SetResult();
        await openTask;
        await Harness.SettleUiAsync();

        h.Main.Tabs.Select(t => t.Title).Should().Equal("a-fast", "b-slow", "c-slow");
        h.Main.ActiveTab!.Title.Should().Be("a-fast");
    }

    [AvaloniaFact]
    public async Task OpenAll_HeadlessTabControl_PreservesSelectionWhenLateTabInsertsBeforeActiveTab()
    {
        var prod = Folder("Prod");
        var a = Conn("a-slow", prod.Id);
        var b = Conn("b-fast", prod.Id);
        var c = Conn("c-fast", prod.Id);

        var fastCount = 0;
        var fastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var h = new Harness([prod, a, b, c]);
        h.OnOpen(b.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(b);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(c.Id, async _ =>
        {
            var s = await h.OpenSuccessAsync(c);
            if (Interlocked.Increment(ref fastCount) == 2) fastReady.TrySetResult();
            return s;
        });
        h.OnOpen(a.Id, async _ => { await releaseA.Task; return await h.OpenSuccessAsync(a); });
        await h.LoadAsync();

        ThemeTestHost.FluentApp();
        var window = new MainWindow { Width = 1200, Height = 500, OpenSessions = () => 0 };
        window.FindControl<Grid>("MainContentGrid")!.DataContext = h.Main;
        window.Show();
        try
        {
            var tabsControl = window.FindControl<TabControl>("SessionTabs")!;

            var openTask = h.Tree.RootNodes.Single().OpenAllInTabGroupCommand.ExecuteAsync(null);
            await fastReady.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Harness.SettleUiAsync();
            Dispatcher.UIThread.RunJobs();

            // Select c-fast (index 1), then let a-slow insert at index 0 before it.
            var tabC = h.Main.Tabs.Single(t => t.Title == "c-fast");
            h.Main.ActiveTab = tabC;
            Dispatcher.UIThread.RunJobs();

            releaseA.SetResult();
            await openTask;
            await Harness.SettleUiAsync();
            Dispatcher.UIThread.RunJobs();

            h.Main.Tabs.Select(t => t.Title).Should().Equal("a-slow", "b-fast", "c-fast");
            h.Main.ActiveTab.Should().BeSameAs(tabC);
            tabsControl.SelectedItem.Should().BeSameAs(tabC);
        }
        finally
        {
            window.Close();
        }
    }
}
