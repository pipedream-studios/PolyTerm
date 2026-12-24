using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace PolyTerm.App.Surfaces;

/// <summary>Whether a session's surface may have the keyboard without the user asking for it.</summary>
public static class SurfaceFocus
{
    /// <summary>
    /// Set on the window while someone types into something else that sessions must not get (the broadcast box). A surface
    /// then doesn't focus itself when it is shown, and a web page doesn't get the keys through the mouse being over it.
    /// Clicking a surface focuses it as usual.
    /// </summary>
    public static readonly AttachedProperty<bool> HeldBackProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("HeldBack", typeof(SurfaceFocus), inherits: true);

    public static bool GetHeldBack(Control control) => control.GetValue(HeldBackProperty);
    public static void SetHeldBack(Control control, bool value) => control.SetValue(HeldBackProperty, value);

    /// <summary>Focuses <paramref name="surface"/> once it is laid out, unless surfaces are held back at that moment.</summary>
    internal static void TakeWhenLoaded(Control surface) => Dispatcher.UIThread.Post(() =>
    {
        if (!GetHeldBack(surface)) surface.Focus();
    }, DispatcherPriority.Loaded);
}
