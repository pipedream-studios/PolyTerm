using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace PolyTerm.App.Views;

/// <summary>SPIKE (#606): as ThemeResource.ForegroundKey, for a tab's border brush and a chip's background.</summary>
public sealed class BorderKey : AvaloniaObject
{
    private BorderKey() { }
    public static readonly AttachedProperty<string?> KeyProperty =
        AvaloniaProperty.RegisterAttached<BorderKey, Control, string?>("Key");
    private static readonly AttachedProperty<IDisposable?> BindingProperty =
        AvaloniaProperty.RegisterAttached<BorderKey, Control, IDisposable?>("KeyBinding");

    static BorderKey() => KeyProperty.Changed.AddClassHandler<Control>((c, e) =>
    {
        c.GetValue(BindingProperty)?.Dispose();
        AvaloniaProperty target = c is Border ? Border.BackgroundProperty : TemplatedControl.BorderBrushProperty;
        c.SetValue(BindingProperty, e.NewValue is string { Length: > 0 } key
            ? c.Bind(target, c.GetResourceObservable(key, r => r as IBrush)) : null);
    });
    public static string? GetKey(Control c) => c.GetValue(KeyProperty);
    public static void SetKey(Control c, string? v) => c.SetValue(KeyProperty, v);
}
