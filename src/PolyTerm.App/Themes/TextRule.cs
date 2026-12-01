using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Themes;

/// <summary>A colour used for text, and what it is drawn on: what the contrast check checks.</summary>
/// <param name="Text">The name a theme file uses for the text's colour.</param>
/// <param name="Surfaces">The surfaces it appears over.</param>
/// <param name="Background">The colour behind it on those surfaces, if it has one of its own.</param>
/// <param name="AlsoOnSurface">Whether it is also drawn straight on the surfaces, without <paramref name="Background"/>.</param>
internal sealed record TextRule(
    string Text, IReadOnlyList<string> Surfaces, string? Background = null, bool AlsoOnSurface = false)
{
    private static readonly string[] s_window = [ThemeBase.WindowBackground];
    private static readonly string[] s_windowAndPanel = [ThemeBase.WindowBackground, ThemeBase.PanelBackground];

    /// <summary>
    /// Every text colour a theme can set. PolyTerm.Text.Disabled isn't here: WCAG doesn't ask anything of
    /// disabled text.
    /// </summary>
    public static IReadOnlyList<TextRule> All { get; } =
    [
        new(ThemeBase.TextMuted, [ThemeBase.WindowBackground, ThemeBase.PanelBackground, ThemeBase.ChromeBackground]),
        Status("Danger"),
        Status("Warning"),
        Status("Success"),
        new("PolyTerm.Broadcast.Label", s_window, "PolyTerm.Broadcast.Background"),
        new("PolyTerm.Button.Destructive.Foreground", s_window, "PolyTerm.Button.Destructive.Background"),
        // Tab colours tint the tab's title.
        .. TabColors.All.Select(name => new TextRule(TabColors.ResourceKey(name)!, s_window)),
    ];

    /// <summary>Status text sits in banners, and also alone as an inline message.</summary>
    private static TextRule Status(string kind) => new(
        $"PolyTerm.Status.{kind}.Text", s_windowAndPanel, $"PolyTerm.Status.{kind}.Background", AlsoOnSurface: true);
}
