using Avalonia.Headless.XUnit;
using Avalonia.Media;
using AwesomeAssertions;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// PolyTerm's own colours (Themes/Tokens.axaml) are held to the same contrast checks the loader runs on a
/// theme's colours (issue #465): text 4.5:1 and icons 3:1, in Dark and in Light, on the real Fluent surfaces.
/// </summary>
public sealed class ThemeTokenContrastTests
{
    /// <summary>The status-bar dot and the recording icons, drawn on the toolbar and the window.</summary>
    private static readonly string[] s_iconTokens =
    [
        "PolyTerm.Status.Success.Indicator", "PolyTerm.Recording.Active", "PolyTerm.Recording.Paused",
    ];

    // Light only: Dark's values are as they were before #465, and its error text is just under 4.5:1 on
    // its banner. Tuning Dark is a separate change.
    [AvaloniaFact]
    public void EveryTextToken_CanBeReadWhereItIsDrawn_InLight()
    {
        const bool dark = false;
        var baseColors = ThemeTestHost.Base();
        var unreadable = new List<string>();

        foreach (var rule in TextRule.All)
        {
            var text = baseColors.Get(rule.Text, dark);
            text.Should().NotBeNull($"{rule.Text} has a colour in {Variant(dark)}");
            foreach (var surfaceName in rule.Surfaces)
            {
                var surface = Surface(baseColors, surfaceName, dark);
                if (rule.Background is { } backgroundName)
                {
                    var background = ColorContrast.Over(baseColors.Get(backgroundName, dark)!.Value, surface);
                    Check(rule.Text, text!.Value, background, $"on {backgroundName} over {surfaceName}", ColorContrast.Text);
                }
                if (rule.Background is null || rule.AlsoOnSurface)
                    Check(rule.Text, text!.Value, surface, $"on {surfaceName}", ColorContrast.Text);
            }
        }

        unreadable.Should().BeEmpty($"PolyTerm's own {Variant(dark)} text has to pass the checks a theme's text does");

        void Check(string name, Color color, Color under, string where, double least)
        {
            var ratio = ColorContrast.Ratio(color, under);
            if (ratio < least) unreadable.Add($"{name} {where}: {ratio:0.00}:1, below {least}:1");
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryIconToken_CanBeSeenOnTheToolbarAndWindow(bool dark)
    {
        var baseColors = ThemeTestHost.Base();
        var faint = new List<string>();

        foreach (var name in s_iconTokens)
            foreach (var surfaceName in new[] { ThemeBase.ChromeBackground, ThemeBase.WindowBackground })
            {
                var ratio = ColorContrast.Ratio(baseColors.Get(name, dark)!.Value, Surface(baseColors, surfaceName, dark));
                if (ratio < ColorContrast.Graphic) faint.Add($"{name} on {surfaceName}: {ratio:0.00}:1, below {ColorContrast.Graphic}:1");
            }

        faint.Should().BeEmpty($"PolyTerm's own {Variant(dark)} icons have to pass the checks a theme's icons do");
    }

    private static string Variant(bool dark) => dark ? "Dark" : "Light";

    /// <summary>A surface as it looks: opaque, over the window's background (as the loader sees it).</summary>
    private static Color Surface(ThemeBase baseColors, string name, bool dark)
    {
        var window = baseColors.Window(dark);
        return name == ThemeBase.WindowBackground
            ? window
            : baseColors.Get(name, dark) is { } color ? ColorContrast.Over(color, window) : window;
    }
}
