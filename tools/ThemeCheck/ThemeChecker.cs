using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;

namespace PolyTerm.ThemeCheck;

/// <summary>
/// The rules for a theme in the PolyTerm-Themes repository (issue #563). The app's own loader reads it, and
/// anything the app would refuse, drop or ignore is a problem here. On top of that come rules the app doesn't
/// have: who made it, its licence, and which files its folder may hold. Needs Avalonia to be running.
/// </summary>
internal static class ThemeChecker
{
    public const string License = "MIT";

    /// <summary>
    /// Checks one theme's folder, if <paramref name="path"/> has a <c>theme.json</c>, or else every folder in it.
    /// </summary>
    /// <returns>Each folder checked, by name, with its problems. A theme with none is good.</returns>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Check(string path, ThemeBase baseColors)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (File.Exists(Path.Combine(path, InstalledThemes.ThemeFile)))
            return [(Path.GetFileName(path), CheckTheme(path, baseColors).Problems)];

        var results = new List<(string, IReadOnlyList<string>)>();
        var names = BuiltInThemes.Load(baseColors, NullLogger.Instance)
            .ToDictionary(theme => theme.Name, _ => "a built-in theme", StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (!Directory.Exists(entry))
            {
                results.Add((name, ["Only theme folders belong here."]));
                continue;
            }
            var (theme, problems) = CheckTheme(entry, baseColors);
            // The menu shows only the name, so two themes can't share one.
            if (theme is not null && !names.TryAdd(theme.Name, $"the theme in {name}"))
                problems.Add($"Its name, \"{theme.Name}\", is also the name of {names[theme.Name]}.");
            results.Add((name, problems));
        }
        return results;
    }

    private static (ThemeDefinition? Theme, List<string> Problems) CheckTheme(string path, ThemeBase baseColors)
    {
        if (IsLink(path)) return (null, ["It is a link, not a folder."]);
        var problems = new List<string>();
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(entry);
            if (file is not (InstalledThemes.ThemeFile or InstalledThemes.IconsFile))
                problems.Add($"\"{file}\" doesn't belong here: a theme is a {InstalledThemes.ThemeFile} and, if it has its own icons, an {InstalledThemes.IconsFile}.");
            else if (IsLink(entry) || Directory.Exists(entry))
                return (null, [$"\"{file}\" isn't a plain file."]);
        }

        var logger = new ProblemLogger(NullLogger.Instance);
        var theme = new InstalledThemes(Path.GetDirectoryName(path)!, baseColors, logger).Load(Path.GetFileName(path));
        problems.AddRange(logger.Problems);
        if (theme is null) return (null, problems);

        // The loader uses the ID when there is no name, which would pass for one.
        if (theme.Name == theme.Id) problems.Add("It needs a \"name\" that isn't just its ID.");
        if (theme.Author is null) problems.Add("It needs an \"author\".");
        if (theme.License != License) problems.Add($"Its \"license\" has to be \"{License}\".");

        var usesOwnIcons = theme.Icons is not null && !IconLibrary.BuiltIn.Values.Contains(theme.Icons);
        if (usesOwnIcons)
        {
            // The icon loader takes any ID, since a set may be for a newer version. Here it is more likely a typo.
            var known = IconLibrary.BuiltIn.Values.SelectMany(set => set.Icons.Keys).ToHashSet(StringComparer.Ordinal);
            problems.AddRange(theme.Icons!.Icons.Keys.Where(id => !known.Contains(id))
                .Select(id => $"\"{id}\" in {InstalledThemes.IconsFile} isn't an icon ID."));
        }
        else if (File.Exists(Path.Combine(path, InstalledThemes.IconsFile)) && logger.Problems.Count == 0)
        {
            problems.Add($"It has an {InstalledThemes.IconsFile} but doesn't use it: \"icons\" has to be \"{ThemeLoader.OwnIcons}\".");
        }
        return (theme, problems);
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
