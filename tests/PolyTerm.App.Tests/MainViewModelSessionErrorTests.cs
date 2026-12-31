using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Moq;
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
    private static FakeSession Session(string name) =>
        new() { Profile = new() { Name = name, ProtocolId = "rdp" }, Framebuffer = new FakeFramebufferChannel() };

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
        var session = Session("ubuntu-xrdp");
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
        var session = Session("serial-port");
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
        var session = Session("win-rdp");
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
