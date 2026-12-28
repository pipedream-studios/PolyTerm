using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace PolyTerm.App.Surfaces;

/// <summary>
/// Immutable snapshot of window-level keyboard shortcuts that a native embedded surface (such as
/// WebKitGTK on Linux X11, issue #747) must intercept before the embedded toolkit consumes them.
/// </summary>
public sealed class ShortcutTable
{
    private readonly (Key Key, KeyModifiers Modifiers)[] _gestures;
    private readonly Action<Key, KeyModifiers> _execute;
    private readonly Func<Key, KeyModifiers, bool>? _applies;

    /// <param name="applies">Whether a registered shortcut would do something now. Null means it always does.</param>
    public ShortcutTable(IEnumerable<KeyGesture> gestures, Action<Key, KeyModifiers> execute,
        Func<Key, KeyModifiers, bool>? applies = null)
    {
        _applies = applies;
        _gestures = gestures.Select(static g => (g.Key, g.KeyModifiers)).ToArray();
        _execute = execute;
    }

    /// <summary>Thread-safe check whether <paramref name="key"/> and <paramref name="modifiers"/> match a registered shortcut.</summary>
    public bool Matches(Key key, KeyModifiers modifiers)
    {
        foreach (var (k, m) in _gestures)
        {
            if (k == key && m == modifiers) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether the window would act on this key now, so a surface that would use it itself should leave it (issue #727).
    /// Must be called on Avalonia's UI thread.
    /// </summary>
    public bool Applies(Key key, KeyModifiers modifiers) => Matches(key, modifiers) && _applies?.Invoke(key, modifiers) != false;

    /// <summary>Executes the matching shortcut. Must be called on Avalonia's UI thread.</summary>
    public void Execute(Key key, KeyModifiers modifiers) => _execute(key, modifiers);
}

/// <summary>Exposes the hosting window's <see cref="ShortcutTable"/> to descendant surfaces.</summary>
public static class SurfaceShortcuts
{
    public static readonly AttachedProperty<ShortcutTable?> TableProperty =
        AvaloniaProperty.RegisterAttached<Control, ShortcutTable?>("Table", typeof(SurfaceShortcuts), inherits: true);

    public static ShortcutTable? GetTable(Control control) => control.GetValue(TableProperty);
    public static void SetTable(Control control, ShortcutTable? value) => control.SetValue(TableProperty, value);
}
