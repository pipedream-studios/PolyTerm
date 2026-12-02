using Avalonia.Media;
using Avalonia.Themes.Fluent;

namespace PolyTerm.App.Themes;

/// <summary>
/// Turns the Fluent colours a theme sets (<see cref="ThemeBase.FluentNames"/>) into Fluent's own base palette,
/// which every Fluent control draws its colours from: menus, drop-downs, tooltips, buttons, text boxes, tabs
/// and the rest. So a theme names six colours and the controls follow, instead of each control needing its own.
/// </summary>
internal static class FluentPalette
{
    /// <summary>
    /// The palette for a variant's colours, or null if it sets none that the palette covers (the accent isn't
    /// one: <see cref="ThemeManager"/> sets that by itself). What the variant leaves out stays Fluent's.
    /// </summary>
    public static ColorPaletteResources? For(IReadOnlyDictionary<string, Color> overrides)
    {
        Color? Get(string name) => overrides.TryGetValue(name, out var color) ? color : null;

        var window = Get(ThemeBase.WindowBackground);
        var panel = Get(ThemeBase.PanelBackground);
        var chrome = Get(ThemeBase.ChromeBackground);
        var divider = Get(ThemeBase.Divider);
        if (window is null && panel is null && chrome is null && divider is null) return null;

        var palette = new ColorPaletteResources();
        if (window is { } w)
        {
            palette.RegionColor = w;
            palette.ChromeLow = w;
        }
        // The panel colour is Fluent's "alt high": the base of its translucent fills, such as a text box's.
        if ((panel ?? window) is { } surface)
        {
            palette.AltHigh = surface;
            palette.AltMediumHigh = WithAlpha(surface, 0xCC);
            palette.AltMedium = WithAlpha(surface, 0x99);
            palette.AltMediumLow = WithAlpha(surface, 0x66);
            palette.AltLow = WithAlpha(surface, 0x33);
        }
        // Menus, drop-downs, tooltips and the toolbar.
        if (chrome is { } c)
        {
            palette.ChromeMedium = c;
            palette.ChromeMediumLow = c;
        }
        if (divider is { } d) palette.ChromeHigh = d;
        return palette;
    }

    private static Color WithAlpha(Color color, byte alpha) => new(alpha, color.R, color.G, color.B);
}
