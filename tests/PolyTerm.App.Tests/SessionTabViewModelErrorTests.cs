using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the previously-missing <see cref="IProtocolSession.ErrorOccurred"/> subscription on
/// <see cref="SessionTabViewModel"/> — before this, a Faulted session only changed the tab title to
/// "✗" with no way to see why. <see cref="SessionTabViewModel.LastErrorMessage"/> now captures the
/// most recent error and is cleared again once the session reaches <see cref="SessionState.Connected"/>
/// (a fresh connect or a successful reconnect both mean whatever it described no longer applies).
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
