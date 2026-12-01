using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace PolyTerm.App.Views;

/// <summary>
/// Binds a control's foreground to a colour token whose key is only known at run time, such as a tab's
/// colour or a pass/fail result (issue #448). XAML can't take a <c>DynamicResource</c> key from a binding,
/// so <c>ThemeResource.ForegroundKey="{Binding …}"</c> stands in for it. The colour follows the theme
/// while the app runs, as <c>DynamicResource</c> does. A null key clears it back to the inherited colour.
/// </summary>
public sealed class ThemeResource : AvaloniaObject
{
    private ThemeResource() { }

    /// <summary>The resource key (for example <c>PolyTerm.TabColor.Red</c>) to take the foreground from.</summary>
    public static readonly AttachedProperty<string?> ForegroundKeyProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, Control, string?>("ForegroundKey");

    private static readonly AttachedProperty<IDisposable?> ForegroundBindingProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, Control, IDisposable?>("ForegroundBinding");

    static ThemeResource() =>
        ForegroundKeyProperty.Changed.AddClassHandler<Control>((control, e) =>
        {
            control.GetValue(ForegroundBindingProperty)?.Dispose();
            var binding = e.NewValue is string { Length: > 0 } key
                ? control.Bind(TextElement.ForegroundProperty, control.GetResourceObservable(key, r => r as IBrush))
                : null;
            control.SetValue(ForegroundBindingProperty, binding);
        });

    public static string? GetForegroundKey(Control control) => control.GetValue(ForegroundKeyProperty);

    public static void SetForegroundKey(Control control, string? value) => control.SetValue(ForegroundKeyProperty, value);
}
