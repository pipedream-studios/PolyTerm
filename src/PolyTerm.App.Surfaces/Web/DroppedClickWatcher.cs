using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Notices clicks whose press never arrived (issue #757). While a page on macOS shows an autocorrect suggestion, a click
/// elsewhere in the window closes the suggestion, and macOS keeps the press to itself. Avalonia only gets the release, so
/// what was clicked doesn't get the focus, and the page keeps it without having the keyboard any more.
/// </summary>
internal sealed class DroppedClickWatcher
{
    /// <summary>How far the mouse may move during a click, in case it was a drag that ended somewhere else.</summary>
    private const double Tolerance = 4;

    private readonly TopLevel _topLevel;
    private readonly Func<bool> _leftButtonIsDown;
    private readonly Action _dropped;
    private bool _pressed;
    private Point? _heldAt;

    /// <param name="topLevel">The window to watch.</param>
    /// <param name="leftButtonIsDown">Whether the left button is down. Avalonia doesn't know without the press.</param>
    /// <param name="dropped">Called from within the release's own event.</param>
    public DroppedClickWatcher(TopLevel topLevel, Func<bool> leftButtonIsDown, Action dropped)
    {
        _topLevel = topLevel;
        _leftButtonIsDown = leftButtonIsDown;
        _dropped = dropped;
        topLevel.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        topLevel.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        topLevel.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public void Stop()
    {
        _topLevel.RemoveHandler(InputElement.PointerPressedEvent, OnPressed);
        _topLevel.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _topLevel.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed) _pressed = true;
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed) return;
        if (!_leftButtonIsDown()) _heldAt = null;
        else _heldAt ??= e.GetPosition(_topLevel);
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Not InitialPressMouseButton: without a press, that is the button of an earlier click.
        if (e.Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased) return;
        var at = e.GetPosition(_topLevel);
        var moved = at - (_heldAt ?? at);
        var dropped = !_pressed && Math.Abs(moved.X) <= Tolerance && Math.Abs(moved.Y) <= Tolerance;
        _pressed = false;
        _heldAt = null;
        if (dropped) _dropped();
    }
}
