using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace PolyTerm.App.Surfaces;

/// <summary>
/// How a surface takes the keyboard focus by itself when it is shown, such as when its tab is selected. The user didn't
/// ask for that directly, so the window can refuse it: handling <see cref="TakingFocusEvent"/> leaves the focus alone.
/// </summary>
public static class SurfaceFocus
{
    /// <summary>Raised on the surface, bubbling, just before it takes the focus by itself. Not raised when it is clicked.</summary>
    public static readonly RoutedEvent<RoutedEventArgs> TakingFocusEvent =
        RoutedEvent.Register<RoutedEventArgs>("TakingFocus", RoutingStrategies.Bubble, typeof(SurfaceFocus));

    /// <summary>Focuses <paramref name="surface"/> once it is laid out, unless the window refuses at that moment.</summary>
    internal static void TakeWhenLoaded(Control surface) => Dispatcher.UIThread.Post(() =>
    {
        var asking = new RoutedEventArgs(TakingFocusEvent, surface);
        surface.RaiseEvent(asking);
        if (!asking.Handled) surface.Focus();
    }, DispatcherPriority.Loaded);
}
