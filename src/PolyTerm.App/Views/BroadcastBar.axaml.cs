using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using PolyTerm.App.Surfaces;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>The main window's broadcast bar: a command box that sends to the sessions its target picker says.</summary>
/// <remarks>
/// While someone is typing here, no session may take the focus by itself, or the rest of the command would run in it
/// (issue #725). A tab closing does that: the active tab's surface is made again and focuses itself. It goes on being
/// refused after the target is lost and the bar has gone, until the user does something other than type.
/// </remarks>
public partial class BroadcastBar : UserControl
{
    private TopLevel? _window;
    private Multiview? _multiview;

    /// <summary>The last thing focused in the window was in this bar. A menu or dialog open over it doesn't change that.</summary>
    private bool _hadFocus;

    /// <summary>Tab does nothing: it would focus a button, for the rest of the typing to press. Escape gives it back.</summary>
    private bool _holdingTab;

    public BroadcastBar() => InitializeComponent();

    /// <summary>
    /// The user ran a command or clicked. With the bar gone, that ends the guard, so a session the command opens gets
    /// the focus. With the bar there and focused, the focus stays in it.
    /// </summary>
    internal void UserActed()
    {
        if (!IsVisible || !_hadFocus) Guard(false);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_multiview is not null) _multiview.LiveLost -= OnLiveTypingLost;
        _multiview = (DataContext as MainViewModel)?.Multiview;
        if (_multiview is not null) _multiview.LiveLost += OnLiveTypingLost;
    }

    // The same goes for typing into all the tiles of the multiview at once: say, "exit" in each (issue #818).
    private void OnLiveTypingLost(object? sender, EventArgs e) => Guard(true, holdTab: true);

    /// <summary>Says whether sessions may have the keyboard without the user asking for it.</summary>
    private void Guard(bool on, bool holdTab = false)
    {
        if (_window is not null) SurfaceFocus.SetHeldBack(_window, on);
        _holdingTab = holdTab;
    }

    // Clicking Send moves focus to the button; put it back so the next command can be typed straight away.
    private void Send_Click(object? sender, RoutedEventArgs e) => BroadcastInput.Focus();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        _window?.AddHandler(GotFocusEvent, OnWindowGotFocus, RoutingStrategies.Bubble, handledEventsToo: true);
        _window?.AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        _window?.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.RemoveHandler(GotFocusEvent, OnWindowGotFocus);
        _window?.RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        _window?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        Guard(false);
        _hadFocus = false;
        _window = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        // Turned off by the user, the bar has nothing more to say about the focus. Having lost its target, it does.
        var lost = !IsVisible && DataContext is MainViewModel { BroadcastLostTarget: true };
        if (lost && !_hadFocus) return; // Leaves alone what live typing may have set as the same group went.
        Guard(lost, holdTab: lost);
        _hadFocus = false;
    }

    private void OnWindowGotFocus(object? sender, FocusChangedEventArgs e)
    {
        var inBar = IsInBar(e.Source);
        if (!inBar && (e.Source is MenuItem or MenuBase || e.Source == _window)) return;
        _hadFocus = inBar;
        Guard(inBar);
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e) => UserActed();

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_holdingTab) return;
        if (e.Key == Key.Tab) e.Handled = true;
        else if (e.Key == Key.Escape) _holdingTab = false;
    }

    /// <summary>In the bar, or in its picker's list, which is in a window of its own.</summary>
    private bool IsInBar(object? source) =>
        source is ILogical element && element.FindLogicalAncestorOfType<BroadcastBar>(includeSelf: true) == this;
}
