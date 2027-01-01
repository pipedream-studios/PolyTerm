using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Surfaces.Web;

namespace PolyTerm.App.Views;

/// <summary>Gives the keyboard back to the active session after a tab is clicked or closed, unless a dialog has it.</summary>
internal sealed class WindowFocus
{
    private readonly Window _window;

    /// <summary>The tab header being pressed, if its tab was active before the press.</summary>
    private TabItem? _pressedActiveTab;

    private WindowFocus(Window window) => _window = window;

    /// <param name="window">The main window.</param>
    /// <param name="sessionTabs">The tabs in it.</param>
    internal static void AddTo(Window window, TabControl sessionTabs)
    {
        var focus = new WindowFocus(window);
        sessionTabs.ContainerClearing += (_, _) => Dispatcher.UIThread.Post(focus.FocusActiveSurfaceIfNothingIs, DispatcherPriority.Input);
        sessionTabs.AddHandler(InputElement.PointerPressedEvent, (_, e) => focus._pressedActiveTab = TabOf(e) is { IsSelected: true } tab ? tab : null,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        sessionTabs.AddHandler(InputElement.PointerPressedEvent, focus.OnTabPressed, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>
    /// Clicking a tab's ✕ focuses it, and the focus goes when the tab does. If that was a background tab, the active
    /// tab's surface was there all along and doesn't focus itself, so typing would go nowhere (issue #729).
    /// </summary>
    private void FocusActiveSurfaceIfNothingIs()
    {
        // Focusing a surface now would take the keyboard from the dialog, or other window, that has it.
        if (!_window.IsActive)
        {
            _window.Activated -= OnActivatedAfterTabClosed;
            _window.Activated += OnActivatedAfterTabClosed;
            return;
        }
        if (_window.FocusManager?.GetFocusedElement() is null && !SurfaceFocus.GetHeldBack(_window)) FocusActiveSurface(_window);
    }

    private void OnActivatedAfterTabClosed(object? sender, EventArgs e)
    {
        _window.Activated -= OnActivatedAfterTabClosed;
        // After the window has put the focus back where it was, if it can.
        Dispatcher.UIThread.Post(FocusActiveSurfaceIfNothingIs, DispatcherPriority.Input);
    }

    /// <summary>
    /// Clicking a tab focuses its header. A tab that wasn't active then shows its surface, which focuses itself, but the
    /// active one's surface is there already, so typing would go nowhere (issue #730).
    /// </summary>
    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        // Its ✕ keeps the focus it takes, as it needs that for the click.
        // At once, not posted: a double-click opens a dialog after this, and the focus must not leave that.
        if (_pressedActiveTab is { IsFocused: true }) FocusActiveSurface(_window);
        _pressedActiveTab = null;
    }

    private static TabItem? TabOf(RoutedEventArgs e) => (e.Source as Visual)?.FindAncestorOfType<TabItem>(includeSelf: true);

    /// <summary>Gives the keyboard to the active session, or to nothing if what it shows can't take it.</summary>
    internal static void FocusActiveSurface(TopLevel host)
    {
        // With several terminals on show, the first one found needn't be the active one.
        if (host.GetVisualDescendants().OfType<MultiviewView>().FirstOrDefault() is { } multiview && multiview.FocusActive()) return;
        var surface = host.GetVisualDescendants()
            .OfType<Control>()
            .FirstOrDefault(c => c is TerminalSurface or FramebufferSurface or WebSurface && c.IsEffectivelyVisible);
        // A web surface isn't focusable itself: the page in it is.
        if (surface is WebSurface web ? web.FocusPage() : surface?.Focus() == true) return;
        host.FocusManager?.Focus(null);
    }
}
