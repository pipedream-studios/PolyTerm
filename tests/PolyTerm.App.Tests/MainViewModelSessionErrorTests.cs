using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers surfacing post-connect session faults in <see cref="MainViewModel.ConnectionError"/> (issue #380):
/// because <see cref="MainViewModel"/> closes a tab as soon as the session ends, a fault's reason would
/// otherwise vanish with the tab before the user could read it.
/// </summary>
public sealed class MainViewModelSessionErrorTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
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

    private sealed class FakeSession(string name) : IProtocolSession
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public ConnectionProfile Profile { get; } = new() { Name = name, ProtocolId = "rdp" };
        public SessionState State { get; private set; } = SessionState.Connected;

#pragma warning disable CS0067
        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
#pragma warning restore CS0067
        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ITerminalChannel? Terminal => null;
        public IFileTransferChannel? FileTransfer => null;
        public IFramebufferChannel? Framebuffer { get; } = new FakeFramebufferChannel();
        public ITunnelManager? Tunnels => null;
        public INativeHostChannel? NativeHost => null;
        public IWebChannel? Web => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void RaiseError(Exception ex) =>
            ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = ex, IsFatal = true });
    }

    private static (MainViewModel Vm, Mock<ISessionManager> Sessions) MakeViewModel()
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var sessions = new Mock<ISessionManager>();
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        return (new MainViewModel(sessions.Object, tree), sessions);
    }

    private static async Task PumpDispatcher() =>
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

    [AvaloniaFact]
    public async Task PostConnectSessionFault_ShowsReasonInConnectionErrorBannerAndClosesTab()
    {
        var (vm, sessions) = MakeViewModel();
        var session = new FakeSession("ubuntu-xrdp");
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session });
        await PumpDispatcher();
        vm.Tabs.Should().ContainSingle();

        session.RaiseError(new InvalidOperationException("The server ended the RDP session."));
        sessions.Raise(s => s.SessionClosed += null, sessions.Object, new SessionEventArgs { Session = session });
        await PumpDispatcher();

        vm.Tabs.Should().BeEmpty();
        vm.ConnectionError.Should().Be("ubuntu-xrdp: The server ended the RDP session.");
    }

    [AvaloniaFact]
    public async Task PostConnectSessionFault_ErrorRaisedImmediatelyAfterSessionClosed_StillShowsInBanner()
    {
        var (vm, sessions) = MakeViewModel();
        var session = new FakeSession("serial-port");
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session });
        await PumpDispatcher();

        // SerialSession.OnReadFailed transitions to Faulted (triggering SessionClosed) before raising ErrorOccurred.
        sessions.Raise(s => s.SessionClosed += null, sessions.Object, new SessionEventArgs { Session = session });
        session.RaiseError(new IOException("Lost serial port COM3."));
        await PumpDispatcher();

        vm.Tabs.Should().BeEmpty();
        vm.ConnectionError.Should().Be("serial-port: Lost serial port COM3.");
    }

    [AvaloniaFact]
    public async Task CleanSessionClose_LeavesConnectionErrorUnset_AndUnsubscribesLaterErrors()
    {
        var (vm, sessions) = MakeViewModel();
        var session = new FakeSession("win-rdp");
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session });
        await PumpDispatcher();

        sessions.Raise(s => s.SessionClosed += null, sessions.Object, new SessionEventArgs { Session = session });
        await PumpDispatcher();

        vm.Tabs.Should().BeEmpty();
        vm.ConnectionError.Should().BeNull();

        session.RaiseError(new InvalidOperationException("after close"));
        await PumpDispatcher();
        vm.ConnectionError.Should().BeNull();
    }
}
