using Avalonia.Platform;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>The themes that ship with PolyTerm, one folder each under Assets/Themes (issue #452).</summary>
internal static class BuiltInThemes
{
    /// <summary>The theme a new install gets, and what a theme ID nothing has falls back to.</summary>
    public const string DefaultId = "polyterm";

    /// <summary>Their folder names, which are their IDs, in the order the menu lists them.</summary>
    public static IReadOnlyList<string> Ids { get; } = [DefaultId, "polyterm-outline", "nord", "solarized-light"];

    /// <summary>The built-in themes, through the same loader and checks any theme goes through.</summary>
    public static IReadOnlyList<ThemeDefinition> Load(ThemeBase baseColors, ILogger logger)
    {
        var themes = new List<ThemeDefinition>(Ids.Count);
        foreach (var id in Ids)
        {
            var folder = new Uri($"avares://PolyTerm/Assets/Themes/{id}/");
            using var stream = AssetLoader.Open(new Uri(folder, "theme.json"));
            var ownIcons = new Uri(folder, "icons.json");
            if (ThemeLoader.Load(stream, id, () => AssetLoader.Exists(ownIcons) ? AssetLoader.Open(ownIcons) : null,
                    IconLibrary.BuiltIn, baseColors, logger) is { } theme)
                themes.Add(theme);
        }
        return themes;
    }
}
