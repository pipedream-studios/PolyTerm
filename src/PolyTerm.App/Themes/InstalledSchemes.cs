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

    /// <summary>Whether the folder for <paramref name="id"/> has a scheme in it, even one that can't be used.</summary>
    public bool Contains(string id) =>
        InstalledThemes.WhyNotAFolderId(id) is null && File.Exists(Path.Combine(folder, id, SchemeFile));

    /// <summary>Reads and checks the scheme in a zip file, without installing it (issue #676). Never throws.</summary>
    public SchemePackage ReadZip(Stream zip, string source) => SchemePackage.Read(zip, source, logger);

    /// <summary>
    /// The scheme the themes index lists (issue #676), read from its <c>scheme.json</c> alone, which is all the Browse
    /// list needs. Null if this version of PolyTerm can't use it, and then why is logged. Never throws.
    /// </summary>
    public TerminalColorScheme? ReadListed(IndexScheme entry)
    {
        try
        {
            var quiet = new ProblemLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(entry.SchemeJson), writable: false);
            var scheme = TerminalSchemeLoader.Load(stream, entry.Id, quiet);
            string? why = scheme is null ? string.Join(" ", quiet.Problems)
                : scheme.Id != entry.Id ? $"its ID is \"{scheme.Id}\", which isn't its folder's name"
                : InstalledThemes.WhyNotAFolderId(scheme.Id) ?? (TerminalColorScheme.Exists(scheme.Name) ? $"a built-in scheme is called \"{scheme.Name}\"" : null);
            if (why is null) return scheme;
            logger.LogWarning("Terminal scheme {Source} in the themes index can't be used: {Reason}", entry.Id, why);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Terminal scheme {Source} in the themes index can't be used: {Reason}", entry.Id, ex.Message);
        }
        return null;
    }

    /// <summary>
    /// Whether the installed scheme with <paramref name="entry"/>'s ID has the same files as the themes index says it
    /// has: the same size and SHA-256 for each, and no <c>LICENSE.txt</c> the index doesn't have. False if there is
    /// none, or it can't be read. Never throws.
    /// </summary>
    public bool Matches(IndexScheme entry)
    {
        if (!Contains(entry.Id)) return false;
        try
        {
            var path = Path.Combine(folder, entry.Id);
            return entry.Files.All(file => Same(Path.Combine(path, file.Name), file))
                && entry.Files.Any(file => file.Name == ThemeLicense.FileName) == File.Exists(Path.Combine(path, ThemeLicense.FileName));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installed terminal scheme {Source} couldn't be compared: {Reason}", entry.Id, ex.Message);
            return false;
        }

        static bool Same(string path, IndexFile file)
        {
            // Only the two files a scheme has: a name from the index is never a path.
            if (file.Name is not (SchemeFile or ThemeLicense.FileName)) return false;
            var info = new FileInfo(path);
            if (!info.Exists || InstalledThemes.IsLinkOrReparsePoint(info) || info.Length != file.Size) return false;
            using var stream = info.OpenRead();
            return ThemeIndex.Hash(DataFile.ReadCapped(stream, (int)Math.Min(file.Size, int.MaxValue)).Span) == file.Sha256;
        }
    }

    /// <summary>
    /// Writes a scheme that was accepted to its folder, in place of any that is there, with its <c>LICENSE.txt</c>,
    /// which an old version's is not kept for. Other files in the folder are left alone. Both files are written beside
    /// their places first, and <c>scheme.json</c> goes into place last, so a write that fails leaves the old scheme as
    /// it was. Throws if it can't be written.
    /// </summary>
    public void Install(SchemePackage package)
    {
        var id = package.Scheme?.Id ?? throw new ArgumentException("The scheme was refused.", nameof(package));
        var path = FolderOf(id);
        // A link is someone's own copy, kept elsewhere: the scheme takes the link's place, not that copy's.
        if (InstalledThemes.IsLink(path)) Directory.Delete(path);
        Directory.CreateDirectory(path);

        var license = Path.Combine(path, ThemeLicense.FileName);
        var scheme = Path.Combine(path, SchemeFile);
        var staged = new List<(string Temporary, string Target)>();
        try
        {
            if (package.LicenseFile is { } licenseFile) staged.Add((InstalledThemes.Stage(license, licenseFile), license));
            staged.Add((InstalledThemes.Stage(scheme, package.SchemeFile), scheme));
        }
        catch
        {
            foreach (var (temporary, _) in staged) InstalledThemes.TryDelete(temporary);
            throw;
        }

        var finished = 0;
        try
        {
            foreach (var (temporary, target) in staged)
            {
                File.Move(temporary, target, overwrite: true);
                finished++;
            }
        }
        catch
        {
            foreach (var (temporary, _) in staged.Skip(finished)) InstalledThemes.TryDelete(temporary);
            throw;
        }
        if (package.LicenseFile is null) File.Delete(license);
        logger.LogInformation("Terminal scheme {Id} was installed.", id);
    }

    /// <summary>
    /// Deletes an installed scheme's <c>LICENSE.txt</c> and then its <c>scheme.json</c>, and its folder unless something
    /// else is in it. A link in the folder's place is deleted, not what it points at. Throws if they can't be deleted.
    /// </summary>
    public void Delete(string id)
    {
        var path = FolderOf(id);
        if (InstalledThemes.IsLink(path))
        {
            Directory.Delete(path);
        }
        else if (Directory.Exists(path))
        {
            File.Delete(Path.Combine(path, ThemeLicense.FileName));
            // scheme.json goes last, so that a scheme that couldn't be removed is still listed to try again.
            File.Delete(Path.Combine(path, SchemeFile));
            if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        logger.LogInformation("Terminal scheme {Id} was removed.", id);
    }

    private string FolderOf(string id) =>
        InstalledThemes.WhyNotAFolderId(id) is { } reason ? throw new ArgumentException(reason, nameof(id)) : Path.Combine(folder, id);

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
