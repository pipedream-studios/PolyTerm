using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// The tab group's name in front of its first tab (issue #723), on the group's colour. Its text takes the window's
/// background colour or its text colour, whichever reads better on that. Every tab colour can be read on the window's
/// background, so one of the two always works.
/// </summary>
public sealed class TabGroupChip : Border
{
    public static readonly StyledProperty<IBrush?> WindowBrushProperty =
        AvaloniaProperty.Register<TabGroupChip, IBrush?>(nameof(WindowBrush));

    public static readonly StyledProperty<IBrush?> TextBrushProperty =
        AvaloniaProperty.Register<TabGroupChip, IBrush?>(nameof(TextBrush));

    /// <summary>The window's background.</summary>
    public IBrush? WindowBrush { get => GetValue(WindowBrushProperty); set => SetValue(WindowBrushProperty, value); }

    /// <summary>The window's normal text colour.</summary>
    public IBrush? TextBrush { get => GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != BackgroundProperty && change.Property != WindowBrushProperty
            && change.Property != TextBrushProperty) return;

        if (Background is ISolidColorBrush under && WindowBrush is ISolidColorBrush window && TextBrush is ISolidColorBrush text)
            SetCurrentValue(TextElement.ForegroundProperty, ReadableOn(under.Color, window.Color, text.Color) == window.Color ? window : text);
    }

    /// <summary>Whichever of the two colours has more contrast with <paramref name="under"/>.</summary>
    internal static Color ReadableOn(Color under, Color window, Color text) =>
        ColorContrast.Ratio(window, under) >= ColorContrast.Ratio(text, under) ? window : text;
}
