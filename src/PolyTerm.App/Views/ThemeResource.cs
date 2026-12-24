using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace PolyTerm.App.Views;

/// <summary>
/// Binds one of a control's brushes to a colour token whose key is only known at run time, such as a tab's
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

    /// <summary>The resource key to take a <see cref="Border"/>'s background from.</summary>
    public static readonly AttachedProperty<string?> BackgroundKeyProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, Border, string?>("BackgroundKey");

    /// <summary>The resource key to take a templated control's border colour from.</summary>
    public static readonly AttachedProperty<string?> BorderBrushKeyProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, TemplatedControl, string?>("BorderBrushKey");

    private static readonly AttachedProperty<IDisposable?> ForegroundBindingProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, Control, IDisposable?>("ForegroundBinding");

    private static readonly AttachedProperty<IDisposable?> BackgroundBindingProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, Border, IDisposable?>("BackgroundBinding");

    private static readonly AttachedProperty<IDisposable?> BorderBrushBindingProperty =
        AvaloniaProperty.RegisterAttached<ThemeResource, TemplatedControl, IDisposable?>("BorderBrushBinding");

    static ThemeResource()
    {
        ForegroundKeyProperty.Changed.AddClassHandler<Control>((control, e) =>
            Rebind(control, TextElement.ForegroundProperty, ForegroundBindingProperty, e.NewValue as string));
        BackgroundKeyProperty.Changed.AddClassHandler<Border>((border, e) =>
            Rebind(border, Border.BackgroundProperty, BackgroundBindingProperty, e.NewValue as string));
        BorderBrushKeyProperty.Changed.AddClassHandler<TemplatedControl>((control, e) =>
            Rebind(control, TemplatedControl.BorderBrushProperty, BorderBrushBindingProperty, e.NewValue as string));
    }

    private static void Rebind(Control control, AvaloniaProperty<IBrush?> brush, AttachedProperty<IDisposable?> current, string? key)
    {
        control.GetValue(current)?.Dispose();
        control.SetValue(current, string.IsNullOrEmpty(key)
            ? null
            : control.Bind(brush, control.GetResourceObservable(key, r => r as IBrush)));
    }

    public static string? GetForegroundKey(Control control) => control.GetValue(ForegroundKeyProperty);

    public static void SetForegroundKey(Control control, string? value) => control.SetValue(ForegroundKeyProperty, value);

    public static string? GetBackgroundKey(Border border) => border.GetValue(BackgroundKeyProperty);

    public static void SetBackgroundKey(Border border, string? value) => border.SetValue(BackgroundKeyProperty, value);

    public static string? GetBorderBrushKey(TemplatedControl control) => control.GetValue(BorderBrushKeyProperty);

    public static void SetBorderBrushKey(TemplatedControl control, string? value) => control.SetValue(BorderBrushKeyProperty, value);
}
