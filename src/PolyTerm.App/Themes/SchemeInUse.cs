using PolyTerm.App.Surfaces.Terminal;

namespace PolyTerm.App.Themes;

/// <summary>
/// Which terminal colour scheme new terminals use, and how lists say so (issue #681): the app-wide choice, or for
/// Match theme the scheme the theme's variant in use suggests, or the default. A name that isn't installed shows the
/// default, as <see cref="Views.SessionSurfaceTemplateSelector.ResolveColorScheme"/> does.
/// </summary>
internal static class SchemeInUse
{
    /// <summary>The scheme a terminal with no scheme of its own uses.</summary>
    /// <param name="appScheme">The app-wide choice (Terminal Appearance), or null for Match theme.</param>
    /// <param name="suggested">The scheme the theme's variant in use suggests, if any.</param>
    public static TerminalColorScheme ForNewTerminals(string? appScheme, string? suggested, TerminalSchemes schemes) =>
        schemes.Find(Chosen(appScheme, suggested));

    /// <summary>
    /// What a choice gives, in brackets after a list's first entry: <c>(Prism Dark)</c>, or for a name that isn't
    /// installed <c>(Prism Light, not installed: default used)</c>.
    /// </summary>
    public static string Describe(string? appScheme, string? suggested, TerminalSchemes schemes)
    {
        var chosen = Chosen(appScheme, suggested);
        if (schemes.Get(chosen) is { } scheme) return $"({scheme.Name})";
        return chosen is null ? $"({TerminalColorScheme.DefaultName})" : $"({chosen}, not installed: default used)";
    }

    /// <summary>The name that decides, or null when nothing is chosen or suggested.</summary>
    private static string? Chosen(string? appScheme, string? suggested) =>
        !string.IsNullOrWhiteSpace(appScheme) ? appScheme
        : !string.IsNullOrWhiteSpace(suggested) ? suggested
        : null;
}
