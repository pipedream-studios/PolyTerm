using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="SessionTabViewModel.LastErrorMessage"/>: it holds the message of the latest
/// <see cref="IProtocolSession.ErrorOccurred"/>, and is cleared once the session reaches
/// <see cref="SessionState.Connected"/>.
/// </summary>
public sealed class SessionTabViewModelErrorTests
{
    // OnErrorOccurred/OnStateChanged both dispatch via Avalonia.Threading.Dispatcher.UIThread.Post —
    // pump it so the assertions below see the update rather than racing it.
    private static async Task PumpDispatcher() =>
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

    [AvaloniaFact]
    public async Task ErrorOccurred_SetsLastErrorMessage()
    {
        var session = new FakeSession { Terminal = new FakeTerminalChannel() };
        using var tab = new SessionTabViewModel(session);

        session.RaiseError(new InvalidOperationException("RDP fatal error 3."));
        await PumpDispatcher();

        tab.LastErrorMessage.Should().Be("RDP fatal error 3.");
    }

    [AvaloniaFact]
    public async Task LastErrorMessage_IsClearedOnceSessionReachesConnected()
    {
        var session = new FakeSession { Terminal = new FakeTerminalChannel() };
        using var tab = new SessionTabViewModel(session);
        session.RaiseError(new InvalidOperationException("transient failure"));
        await PumpDispatcher();
        tab.LastErrorMessage.Should().NotBeNull();

        session.ChangeState(SessionState.Reconnecting);
        session.ChangeState(SessionState.Connected);
        await PumpDispatcher();

        tab.LastErrorMessage.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Dispose_UnsubscribesFromErrorOccurred_SoLaterErrorsAreIgnored()
    {
        var session = new FakeSession { Terminal = new FakeTerminalChannel() };
        var tab = new SessionTabViewModel(session);
        tab.Dispose();

        session.RaiseError(new InvalidOperationException("after dispose"));
        await PumpDispatcher();

        tab.LastErrorMessage.Should().BeNull();
    }
}
