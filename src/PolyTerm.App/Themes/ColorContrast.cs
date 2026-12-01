using Avalonia.Media;

namespace PolyTerm.App.Themes;

/// <summary>WCAG 2 contrast, for checking that a theme's colours can be seen.</summary>
internal static class ColorContrast
{
    /// <summary>The least contrast for text (WCAG AA).</summary>
    public const double Text = 4.5;

    /// <summary>The least contrast for graphics such as icons (WCAG 1.4.11).</summary>
    public const double Graphic = 3;

    /// <summary><paramref name="top"/> as it looks over <paramref name="under"/>, which is taken to be opaque.</summary>
    public static Color Over(Color top, Color under)
    {
        var alpha = top.A / 255.0;
        byte Mix(byte over, byte below) => (byte)Math.Round(over * alpha + below * (1 - alpha));
        return new Color(255, Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    /// <summary>The contrast ratio, from 1 to 21, of <paramref name="foreground"/> drawn on the opaque <paramref name="background"/>.</summary>
    public static double Ratio(Color foreground, Color background)
    {
        var a = Luminance(Over(foreground, background));
        var b = Luminance(background);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double Luminance(Color color) =>
        0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);

    private static double Channel(byte value)
    {
        var c = value / 255.0;
        return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }
}
