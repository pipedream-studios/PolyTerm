using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;

namespace PolyTerm.App.Themes;

/// <summary>
/// The terminal colour schemes a user has added (issue #673): one folder each, named after the scheme's ID, with a
/// <c>scheme.json</c> and a <c>LICENSE.txt</c>. They go through <see cref="TerminalSchemeLoader"/>, and their IDs
/// follow the installed-theme rule because they name folders.
/// </summary>
/// <param name="folder">The folder that holds the scheme folders. It doesn't have to exist.</param>
/// <param name="logger">Gets the reason for anything refused or left out.</param>
internal sealed class InstalledSchemes(string folder, ILogger logger)
{
    public const string SchemeFile = "scheme.json";

    /// <summary>Where installed schemes live, in PolyTerm's data folder.</summary>
    public static string DefaultFolder => Path.Combine(AppPaths.ConfigDirectory, "terminal-schemes");

    /// <summary>The folder that holds the scheme folders.</summary>
    public string Folder => folder;

    /// <summary>
    /// Every installed scheme that can be used, by name. One whose name is a built-in scheme's, or an installed
    /// scheme's that comes first by folder name, is left out with a warning, because settings store the name and
    /// it would mean two schemes. Never throws.
    /// </summary>
    public IReadOnlyList<TerminalColorScheme> Load()
    {
        try
        {
            if (!Directory.Exists(folder)) return [];
            var schemes = new List<TerminalColorScheme>();
            var names = new HashSet<string>(TerminalColorScheme.BuiltIn.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
            foreach (var id in Directory.GetDirectories(folder)
                         .Select(path => Path.GetFileName(path))
                         // Such as .git, which is nobody's scheme and not worth a warning.
                         .Where(name => !name.StartsWith('.'))
                         .Order(StringComparer.Ordinal))
            {
                if (Load(id) is not { } scheme) continue;
                if (names.Add(scheme.Name)) schemes.Add(scheme);
                else logger.LogWarning("Installed terminal scheme {Source} was left out: {Why} is called \"{Name}\" too",
                    id, TerminalColorScheme.Exists(scheme.Name) ? "a built-in scheme" : "another installed scheme", scheme.Name);
            }
            return schemes.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning("The installed terminal schemes couldn't be listed: {Reason}", ex.Message);
            return [];
        }
    }

    /// <summary>The scheme in the folder named <paramref name="id"/>, or null if it can't be used. Never throws.</summary>
    public TerminalColorScheme? Load(string id)
    {
        if (InstalledThemes.WhyNotAFolderId(id) is { } reason)
        {
            logger.LogWarning("Installed terminal scheme {Source} was rejected: {Reason}", id, reason);
            return null;
        }
        try
        {
            var file = new FileInfo(Path.Combine(folder, id, SchemeFile));
            if (!file.Exists) throw new InvalidDataException($"its folder has no {SchemeFile}");
            using var stream = file.OpenRead();
            var scheme = TerminalSchemeLoader.Load(stream, id, logger);
            if (scheme is null || scheme.Id == id) return scheme;
            logger.LogWarning("Installed terminal scheme {Source} was rejected: its ID is \"{Id}\", which isn't its folder's name",
                id, scheme.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installed terminal scheme {Source} was rejected: {Reason}", id, ex.Message);
        }
        return null;
    }

    /// <summary>Whether the installed scheme <paramref name="id"/> has a <c>LICENSE.txt</c>, which may still be one that can't be shown. Never throws.</summary>
    public bool HasLicense(string id)
    {
        try
        {
            return InstalledThemes.WhyNotAFolderId(id) is null && File.Exists(Path.Combine(folder, id, ThemeLicense.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The licence text of the installed scheme <paramref name="id"/>, read from its folder each time, under the
    /// same rules as a theme's (<see cref="ThemeLicense"/>). <c>Problem</c> says why there is no <c>Text</c> when
    /// there is a file that can't be shown, and both are null if there is no file. A link isn't followed. Never throws.
    /// </summary>
    public (string? Text, string? Problem) ReadLicense(string id)
    {
        if (!HasLicense(id)) return (null, null);
        try
        {
            var file = new FileInfo(Path.Combine(folder, id, ThemeLicense.FileName));
            if (InstalledThemes.IsLinkOrReparsePoint(file)
                || file.Directory is { } schemeFolder && InstalledThemes.IsLinkOrReparsePoint(schemeFolder))
                return (null, $"{ThemeLicense.FileName} is, or is in, a link, and links aren't followed");
            using var stream = file.OpenRead();
            var (text, why) = ThemeLicense.Check(DataFile.ReadCapped(stream, ThemeLicense.MaxBytes).Span);
            return (text, why is null ? null : $"{ThemeLicense.FileName} {why}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning("Installed terminal scheme {Source}: its licence couldn't be read: {Reason}", id, ex.Message);
            return (null, $"{ThemeLicense.FileName} can't be read: {ex.Message}");
        }
    }
}
