using System.Globalization;
using Avalonia.Media;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;

namespace PolyTerm.ThemeCheck;

/// <summary>
/// The rules for a terminal scheme in the PolyTerm-Themes repository's <c>schemes/</c> folder (issue #675), held
/// as strictly as <see cref="ThemeChecker"/> holds a theme: the app's own loader reads it, anything it would refuse,
/// drop or ignore is a problem, and there are rules on top of that: who made it, its licence, which files its folder
/// may hold, that its names are its own, and that its text can be read on its background.
/// </summary>
internal static class SchemeChecker
{
    /// <summary>
    /// The least contrast of a scheme's foreground on its background (WCAG AA for text), which is
    /// <see cref="ColorContrast.Text"/>. It is what keeps a scheme's ordinary text readable, and the 16 ANSI colours are left to
    /// their authors: faint ones (a dim grey, say) are a choice in a terminal, and many good schemes make them.
    /// </summary>
    public const double MinContrast = ColorContrast.Text;

    /// <summary>What the results for the folders in <c>schemes/</c> are named from, so that a scheme can't be mistaken for a theme of the same ID.</summary>
    public const string ResultPrefix = "schemes/";

    /// <summary>What <see cref="Check"/> gives when there is no folder of schemes.</summary>
    public static readonly (IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Results, IReadOnlyList<TerminalColorScheme> Schemes, IReadOnlyList<string> Folders) NoSchemes = ([], [], []);

    /// <summary>
    /// Checks every folder in <paramref name="path"/>, the repository's <c>schemes/</c>.
    /// </summary>
    /// <returns>
    /// Each folder, by name after <see cref="ResultPrefix"/>, with its problems; the schemes the app could read, even
    /// with problems, which a theme may suggest; and the folders that are schemes, for their size.
    /// </returns>
    public static (IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Results, IReadOnlyList<TerminalColorScheme> Schemes, IReadOnlyList<string> Folders) Check(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var results = new List<(string, IReadOnlyList<string>)>();
        var schemes = new List<TerminalColorScheme>();
        var folders = new List<string>();
        // The list shows only the name, and settings store it, so two schemes can't share one, nor a built-in scheme's.
        var names = TerminalColorScheme.BuiltIn.ToDictionary(scheme => scheme.Name, _ => "a built-in scheme", StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var folder = Path.GetFileName(entry);
            if (!Directory.Exists(entry))
            {
                results.Add((ResultPrefix + folder, ["Only scheme folders belong here."]));
                continue;
            }
            folders.Add(entry);
            var (scheme, problems) = CheckScheme(entry);
            if (scheme is not null)
            {
                schemes.Add(scheme);
                if (!names.TryAdd(scheme.Name, $"the scheme in {folder}"))
                    problems.Add($"Its name, \"{scheme.Name}\", is also the name of {names[scheme.Name]}.");
            }
            results.Add((ResultPrefix + folder, problems));
        }
        return (results, schemes, folders);
    }

    private static (TerminalColorScheme? Scheme, List<string> Problems) CheckScheme(string path)
    {
        if (ThemeChecker.IsLink(path)) return (null, ["It is a link, not a folder."]);
        var problems = new List<string>();
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(entry);
            if (file is not (InstalledSchemes.SchemeFile or ThemeLicense.FileName))
                problems.Add($"\"{file}\" doesn't belong here: a scheme is a {InstalledSchemes.SchemeFile} and a {ThemeLicense.FileName}.");
            else if (ThemeChecker.IsLink(entry) || Directory.Exists(entry))
                return (null, [$"\"{file}\" isn't a plain file."]);
        }

        // The size and encoding first: the loader would refuse a file that is too large and say the same again.
        var schemeFile = Path.Combine(path, InstalledSchemes.SchemeFile);
        if (File.Exists(schemeFile))
        {
            var fileProblems = ThemeChecker.CheckJsonFile(schemeFile, InstalledSchemes.SchemeFile, ThemeIndex.MaxSchemeJsonBytes).ToList();
            if (fileProblems.Count > 0 && new FileInfo(schemeFile).Length > ThemeIndex.MaxSchemeJsonBytes)
                return (null, [.. problems, .. fileProblems]);
            problems.AddRange(fileProblems);
        }

        var logger = new ProblemLogger(NullLogger.Instance);
        var scheme = new InstalledSchemes(Path.GetDirectoryName(path)!, logger).Load(Path.GetFileName(path));
        problems.AddRange(logger.Problems);
        if (scheme is null) return (null, problems);

        // The loader uses the ID when there is no name, which would pass for one.
        if (scheme.Name == scheme.Id) problems.Add("It needs a \"name\" that isn't just its ID.");
        if (scheme.Author is null) problems.Add("It needs an \"author\".");
        if (ThemeChecker.WhyNotAcceptedLicense(scheme.License) is { } why) problems.Add(why);
        problems.AddRange(ThemeChecker.CheckLicenseFile(Path.Combine(path, ThemeLicense.FileName)));

        var contrast = ColorContrast.Ratio(scheme.Foreground, scheme.Background);
        if (contrast < MinContrast)
            problems.Add($"Its foreground {Hex(scheme.Foreground)} on its background {Hex(scheme.Background)} has a contrast of {contrast.ToString("0.0#", CultureInfo.InvariantCulture)}:1, and the least is {MinContrast.ToString(CultureInfo.InvariantCulture)}:1, so that its text can be read.");
        return (scheme, problems);
    }

    private static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
}
