using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>The main window's part in quitting: it asks first when sessions are open, unless it mustn't.</summary>
/// <param name="window">The main window.</param>
/// <param name="runAction">Runs something the window does and reports a failure: <see cref="MainWindow"/>'s own.</param>
internal sealed class WindowQuitting(Window window, Action<Func<Task>, string> runAction)
{
    private static IClassicDesktopStyleApplicationLifetime? DesktopLifetime =>
        Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;

    /// <summary>How many sessions quitting would end. Tests replace it.</summary>
    internal Func<int> OpenSessions { get; set; } = () => (window.DataContext as MainViewModel)?.OpenSessionCount ?? 0;

    /// <summary>Quits by closing the windows, so that <see cref="OnClosing"/> can ask first. Tests replace it.</summary>
    internal Action TryQuit { get; set; } = () => DesktopLifetime?.TryShutdown();

    /// <summary>Quits without asking: the update window has, and its installer is waiting for PolyTerm to go.</summary>
    internal void QuitForUpdate()
    {
        // Shutdown can't be cancelled, but it still raises Closing, which would put the question up.
        _mayClose = true;
        DesktopLifetime?.Shutdown();
    }

    /// <summary>The question about open sessions has been answered with yes, or doesn't apply.</summary>
    private bool _mayClose;
    private ConfirmDialog? _quitQuestion;
    private WindowState _stateBeforeMinimised;

    /// <summary>The window has been minimised. It goes back to <paramref name="before"/> if it has to ask.</summary>
    internal void OnMinimised(WindowState before) => _stateBeforeMinimised = before;

    /// <summary>
    /// Asks before quitting ends open sessions (issue #701). Every way to quit comes through here: the window's close
    /// button, the Exit action, and Quit in the macOS app menu and Dock.
    /// </summary>
    internal void OnClosing(WindowClosingEventArgs e)
    {
        if (e.Cancel || _mayClose || IsEndOfSession(e.CloseReason, e.IsProgrammatic, OperatingSystem.IsWindows())) return;

        if (_quitQuestion is { } open)
        {
            e.Cancel = true;
            open.Activate();
            return;
        }

        var sessions = App.Settings.AskBeforeQuitting ? OpenSessions() : 0;
        if (sessions == 0) return;

        e.Cancel = true;
        var closingWindow = e.CloseReason == WindowCloseReason.WindowClosing;
        // Posted, because the platform is still waiting to hear whether the window closes.
        Dispatcher.UIThread.Post(() => runAction(() => AskBeforeQuittingAsync(sessions, closingWindow), "Quit"));
    }

    /// <summary>
    /// Whether the window closes because the user is logging out or the computer is shutting down, which PolyTerm
    /// mustn't hold up.
    /// </summary>
    /// <remarks>
    /// Avalonia says so itself, except on Windows for a log-out or an installer that needs PolyTerm closed: those
    /// arrive as an ordinary shutdown. There, only Windows asks for one that PolyTerm's own code didn't. On macOS that
    /// combination is Quit in the Dock menu.
    /// </remarks>
    internal static bool IsEndOfSession(WindowCloseReason reason, bool isProgrammatic, bool onWindows) =>
        reason == WindowCloseReason.OSShutdown
        || (onWindows && reason == WindowCloseReason.ApplicationShutdown && !isProgrammatic);

    private async Task AskBeforeQuittingAsync(int sessions, bool closingWindow)
    {
        if (_quitQuestion is not null || !window.IsVisible) return;

        // A minimised window can still be closed, from the taskbar or the Dock, and would hide the question.
        if (window.WindowState == WindowState.Minimized) window.WindowState = _stateBeforeMinimised;
        window.Activate();

        var message = sessions == 1
            ? "1 open session will be disconnected."
            : $"{sessions} open sessions will be disconnected.";
        _quitQuestion = new ConfirmDialog("Quit PolyTerm?", message, "Quit", destructive: false);
        bool quit;
        try
        {
            quit = await _quitQuestion.ShowDialog<bool>(window);
        }
        finally
        {
            _quitQuestion = null;
        }
        if (!quit) return;

        _mayClose = true;
        try
        {
            if (closingWindow) window.Close();
            else TryQuit();
        }
        finally
        {
            _mayClose = false; // Another window can still have refused.
        }
    }
}
