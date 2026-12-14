using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers keeping a terminal session's tab open once the session ends on its own (issue #351), when the user has
/// turned that on: what stays, what still goes, what the tab shows, and Reconnect and Close.
/// </summary>
public sealed class MainViewModelEndedTabTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private sealed class FakeTerminalChannel : ITerminalChannel
    {
#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class FakeFramebufferChannel : IFramebufferChannel
    {
        public FramebufferFormat Format => FramebufferFormat.Rgba32;
        public int Width => 1024;
        public int Height => 768;
        public bool SharesClipboard => false;
#pragma warning disable CS0067
        public event EventHandler<FramebufferRegionUpdatedEventArgs>? RegionUpdated;
        public event EventHandler<ClipboardPayload>? ClipboardReceived;
#pragma warning restore CS0067
        public ValueTask SendPointerAsync(PointerEvent e, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask SendKeyAsync(KeyEvent e, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask SendCtrlAltDeleteAsync(CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask<FramebufferResizeResult> ResizeAsync(int width, int height, CancellationToken ct = default) => ValueTask.FromResult(FramebufferResizeResult.RequestSent);
        public ValueTask SendClipboardAsync(ClipboardPayload payload, CancellationToken ct = default) => ValueTask.CompletedTask;
        public byte[]? CaptureSnapshot() => null;
    }

    private sealed class FakeSession : IProtocolSession
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public required ConnectionProfile Profile { get; init; }
        public SessionState State { get; private set; } = SessionState.Connected;

        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

        private ITerminalChannel? _terminal = new FakeTerminalChannel();

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ITerminalChannel? Terminal => _terminal;
        public IFileTransferChannel? FileTransfer => null;
        public IFramebufferChannel? Framebuffer => null;
        public ITunnelManager? Tunnels => null;
        public INativeHostChannel? NativeHost => null;
        public IWebChannel? Web => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseError(string message) =>
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = new IOException(message), IsFatal = true });

        /// <summary>The state change, and, as SSH does after a fault, the session letting go of its terminal.</summary>
        public void End(SessionState next, bool letGoOfTerminal = false)
        {
            var prev = State;
            State = next;
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = prev, Current = next });
            if (letGoOfTerminal) _terminal = null;
        }
    }

    private static ConnectionProfile MakeProfile(string onClose = "Close") => new()
    {
        Name = "box",
        ProtocolId = "ssh",
        Settings = { ["onClose"] = System.Text.Json.JsonSerializer.SerializeToElement(onClose) },
    };

    private static (MainViewModel Vm, Mock<ISessionManager> Sessions) MakeViewModel(bool keepEndedTabs)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var sessions = new Mock<ISessionManager>();
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        return (new MainViewModel(sessions.Object, tree) { KeepEndedTabsOpen = keepEndedTabs }, sessions);
    }

    private static async Task PumpDispatcher() =>
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

    private static async Task<SessionTabViewModel> OpenAsync(MainViewModel vm, Mock<ISessionManager> sessions,
        FakeSession session, bool isSaved = true)
    {
        sessions.Raise(s => s.SessionOpened += null, sessions.Object,
            new SessionEventArgs { Session = session, IsSaved = isSaved });
        await PumpDispatcher();
        return vm.Tabs.Single(t => t.SessionId == session.SessionId);
    }

    private static Task CloseAsync(Mock<ISessionManager> sessions, FakeSession session, bool byRequest = false)
    {
        sessions.Raise(s => s.SessionClosed += null, sessions.Object,
            new SessionEventArgs { Session = session, EndedByRequest = byRequest });
        return PumpDispatcher();
    }

    [Fact]
    public void TheSettingIsOffByDefault_AndSavedUnderItsOwnName()
    {
        var settings = new AppSettings();
        settings.KeepEndedTabsOpen.Should().BeFalse("tabs close when their session ends, as they always have");

        settings.KeepEndedTabsOpen = true;
        System.Text.Json.JsonSerializer.Serialize(settings).Should().Contain("\"keepEndedTabsOpen\":true");
    }

    [AvaloniaFact]
    public async Task RemoteExit_WithTheSettingOn_KeepsTheTab_ReadOnly_WithItsScrollback()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var session = new FakeSession { Profile = MakeProfile() };
        var tab = await OpenAsync(vm, sessions, session);
        var channel = tab.Terminal;
        channel.Should().NotBeNull();

        session.End(SessionState.Closed);
        await CloseAsync(sessions, session);

        vm.Tabs.Should().ContainSingle().Which.Should().BeSameAs(tab);
        tab.IsEnded.Should().BeTrue();
        tab.EndedReason.Should().Be("The session ended.");
        tab.DisplayTerminal.Should().BeSameAs(channel, "its emulator, with the scrollback, belongs to the channel");
        tab.Terminal.Should().BeNull("nothing may be sent to a session that has gone");
        tab.IsConnected.Should().BeFalse();
        tab.Title.Should().Be("box (closed)");
    }

    [AvaloniaFact]
    public async Task RemoteExit_WithTheSettingOff_ClosesTheTab()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: false);
        var session = new FakeSession { Profile = MakeProfile() };
        await OpenAsync(vm, sessions, session);

        session.End(SessionState.Closed);
        await CloseAsync(sessions, session);

        vm.Tabs.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task AClosedRequestedByTheUser_StillClosesTheTab()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var session = new FakeSession { Profile = MakeProfile() };
        await OpenAsync(vm, sessions, session);

        session.End(SessionState.Closed);
        await CloseAsync(sessions, session, byRequest: true);

        vm.Tabs.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task AFault_ShowsItsError_AsTheReason_AndKeepsWhatTheSessionLetGoOf()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var session = new FakeSession { Profile = MakeProfile() };
        var tab = await OpenAsync(vm, sessions, session);
        var channel = tab.Terminal;

        // SSH raises the error, then faults, then lets go of its terminal.
        session.RaiseError("The connection was lost. Connect again to sign in.");
        session.End(SessionState.Faulted, letGoOfTerminal: true);
        await CloseAsync(sessions, session);

        tab.IsEnded.Should().BeTrue();
        tab.EndedReason.Should().Be("The connection was lost. Connect again to sign in.");
        tab.DisplayTerminal.Should().BeSameAs(channel);
        tab.Title.Should().Be("box ✗");
    }

    [AvaloniaFact]
    public async Task AFault_WhoseErrorIsReportedAfterTheFault_StillShowsItAsTheReason()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var session = new FakeSession { Profile = MakeProfile() };
        var tab = await OpenAsync(vm, sessions, session);

        // Serial reports a lost port in this order.
        session.End(SessionState.Faulted);
        await CloseAsync(sessions, session);
        tab.EndedReason.Should().Be("The connection was lost.", "until an error says more");

        session.RaiseError("Lost serial port COM3.");
        await PumpDispatcher();

        tab.EndedReason.Should().Be("Lost serial port COM3.");
    }

    [AvaloniaFact]
    public async Task AGraphicalSession_ClosesItsTab_EvenWithTheSettingOn()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        // A framebuffer stands in for any session that isn't a terminal.
        var graphical = new Mock<IProtocolSession>();
        graphical.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        graphical.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = "desk", ProtocolId = "vnc" });
        graphical.SetupGet(s => s.Framebuffer).Returns(new FakeFramebufferChannel());
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = graphical.Object });
        await PumpDispatcher();
        vm.Tabs.Should().ContainSingle();

        sessions.Raise(s => s.SessionClosed += null, sessions.Object, new SessionEventArgs { Session = graphical.Object });
        await PumpDispatcher();

        vm.Tabs.Should().BeEmpty("a desktop has no scrollback to keep");
    }

    [AvaloniaFact]
    public async Task ClosingAnEndedTab_RemovesItWithoutAskingOrTouchingASession()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var session = new FakeSession { Profile = MakeProfile(onClose: "Ask") };
        var tab = await OpenAsync(vm, sessions, session);
        session.End(SessionState.Closed);
        await CloseAsync(sessions, session);
        var asked = false;
        vm.ConfirmCloseAsync = _ => { asked = true; return Task.FromResult(CloseSessionChoice.Cancel); };

        await tab.CloseCommand.ExecuteAsync(null);

        asked.Should().BeFalse("there is no session left to close or detach");
        vm.Tabs.Should().BeEmpty();
        vm.DetachedSessions.Should().BeEmpty();
        sessions.Verify(s => s.CloseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task Reconnect_OpensTheSavedProfileAgain_AndTakesTheEndedTabsPlace()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var profile = MakeProfile();
        var first = new FakeSession { Profile = profile };
        var other = new FakeSession { Profile = new ConnectionProfile { Name = "other", ProtocolId = "ssh" } };
        var third = new FakeSession { Profile = new ConnectionProfile { Name = "third", ProtocolId = "ssh" } };
        var endedTab = await OpenAsync(vm, sessions, first);
        await OpenAsync(vm, sessions, other);
        await OpenAsync(vm, sessions, third);
        first.End(SessionState.Closed);
        await CloseAsync(sessions, first);

        var fresh = new FakeSession { Profile = profile };
        sessions.Setup(s => s.OpenAsync(profile.Id, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = fresh });
                return Task.FromResult<IProtocolSession>(fresh);
            });

        await endedTab.ReconnectCommand.ExecuteAsync(null);
        await PumpDispatcher();

        vm.Tabs.Select(t => t.SessionId).Should().Equal(fresh.SessionId, other.SessionId, third.SessionId);
        vm.ActiveTab!.SessionId.Should().Be(fresh.SessionId);
        vm.Tabs[0].IsEnded.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Reconnect_OfATabOpenedDirectly_OpensItsProfileDirectly()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var profile = MakeProfile();
        var first = new FakeSession { Profile = profile };
        var endedTab = await OpenAsync(vm, sessions, first, isSaved: false);
        first.End(SessionState.Closed);
        await CloseAsync(sessions, first);

        var fresh = new FakeSession { Profile = profile };
        sessions.Setup(s => s.OpenDirectAsync(profile, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                sessions.Raise(s => s.SessionOpened += null, sessions.Object,
                    new SessionEventArgs { Session = fresh, IsSaved = false });
                return Task.FromResult<IProtocolSession>(fresh);
            });

        await endedTab.ReconnectCommand.ExecuteAsync(null);
        await PumpDispatcher();

        vm.Tabs.Should().ContainSingle().Which.SessionId.Should().Be(fresh.SessionId);
        sessions.Verify(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [AvaloniaFact]
    public async Task Reconnect_ThatFails_KeepsTheEndedTab_AndShowsTheError()
    {
        var (vm, sessions) = MakeViewModel(keepEndedTabs: true);
        var profile = MakeProfile();
        var first = new FakeSession { Profile = profile };
        var endedTab = await OpenAsync(vm, sessions, first);
        first.End(SessionState.Closed);
        await CloseAsync(sessions, first);
        sessions.Setup(s => s.OpenAsync(profile.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Connection refused."));

        await endedTab.ReconnectCommand.ExecuteAsync(null);
        await PumpDispatcher();

        vm.Tabs.Should().ContainSingle().Which.Should().BeSameAs(endedTab);
        endedTab.IsEnded.Should().BeTrue();
        vm.ConnectionError.Should().Be("Connection refused.");
    }
}
