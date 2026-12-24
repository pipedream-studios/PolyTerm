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

    /// <summary>The last thing focused in the window was in this bar. A menu or dialog open over it doesn't change that.</summary>
    private bool _hadFocus;

    /// <summary>Surfaces may not take the focus by themselves.</summary>
    private bool _guarding;

    /// <summary>Tab does nothing: it would focus a button, for the rest of the typing to press. Escape gives it back.</summary>
    private bool _holdingTab;

    public BroadcastBar()
    {
        InitializeComponent();
        // A focused picker takes the mouse wheel as "the next one", which is too easy a way to change the target.
        TargetPicker.AddHandler(PointerWheelChangedEvent, (_, e) => e.Handled |= !TargetPicker.IsDropDownOpen,
            RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// The user ran a command or clicked. With the bar gone, that ends the guard, so a session the command opens gets
    /// the focus. With the bar there and focused, the focus stays in it.
    /// </summary>
    internal void UserActed()
    {
        if (!IsVisible) _guarding = _holdingTab = false;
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
        _window?.AddHandler(SurfaceFocus.TakingFocusEvent, OnSurfaceTakingFocus);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _window?.RemoveHandler(GotFocusEvent, OnWindowGotFocus);
        _window?.RemoveHandler(PointerPressedEvent, OnWindowPointerPressed);
        _window?.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
        _window?.RemoveHandler(SurfaceFocus.TakingFocusEvent, OnSurfaceTakingFocus);
        _window = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        // Turned off by the user, the bar has nothing more to say about the focus. Having lost its target, it does.
        _guarding = _holdingTab = !IsVisible && _hadFocus && DataContext is MainViewModel { BroadcastLostTarget: true };
        _hadFocus = false;
    }

    private void OnSurfaceTakingFocus(object? sender, RoutedEventArgs e) => e.Handled |= _guarding;

    private void OnWindowGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (IsInBar(e.Source)) _hadFocus = _guarding = true;
        else if (e.Source is not (MenuItem or MenuBase) && e.Source != _window) _hadFocus = _guarding = _holdingTab = false;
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
