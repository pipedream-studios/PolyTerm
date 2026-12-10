using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// The themes a user has added (issue #561): one folder each, named after the theme's ID, with a
/// <c>theme.json</c> and optionally an <c>icons.json</c>. They go through the same loader and checks as the
/// built-in ones, and their IDs are held to a stricter rule because they name folders.
/// </summary>
/// <param name="folder">The folder that holds the theme folders. It doesn't have to exist.</param>
/// <param name="baseColors">What the themes' colours are laid over.</param>
/// <param name="logger">Gets the reason for anything rejected or dropped.</param>
internal sealed class InstalledThemes(string folder, ThemeBase baseColors, ILogger logger)
{
    public const string ThemeFile = "theme.json";
    public const string IconsFile = "icons.json";
    public const int MaxIdLength = 64;

    /// <summary>Where installed themes live, in PolyTerm's data folder.</summary>
    public static string DefaultFolder => Path.Combine(AppPaths.ConfigDirectory, "themes");

    /// <summary>Every installed theme that can be used, by name. Never throws.</summary>
    public IReadOnlyList<ThemeDefinition> Load()
    {
        try
        {
            if (!Directory.Exists(folder)) return [];
            return Directory.GetDirectories(folder)
                .Select(path => Path.GetFileName(path))
                // Such as .git, which is nobody's theme and not worth a warning.
                .Where(name => !name.StartsWith('.'))
                .Order(StringComparer.Ordinal)
                .Select(Load)
                .OfType<ThemeDefinition>()
                .OrderBy(theme => theme.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            logger.LogWarning("The installed themes couldn't be listed: {Reason}", ex.Message);
            return [];
        }
    }

    /// <summary>The theme in the folder named <paramref name="id"/>, or null if it can't be used. Never throws.</summary>
    public ThemeDefinition? Load(string id)
    {
        if (WhyNotAnId(id) is { } reason)
        {
            logger.LogWarning("Installed theme {Source} was rejected: {Reason}", id, reason);
            return null;
        }
        try
        {
            var path = Path.Combine(folder, id);
            using var stream = File.OpenRead(Path.Combine(path, ThemeFile));
            var icons = Path.Combine(path, IconsFile);
            var theme = ThemeLoader.Load(stream, id, () => File.Exists(icons) ? File.OpenRead(icons) : null,
                IconLibrary.BuiltIn, baseColors, logger, name => OpenImage(path, name));
            if (theme is null || theme.Id == id) return theme;
            logger.LogWarning("Installed theme {Source} was rejected: its ID is \"{Id}\", which isn't its folder's name",
                id, theme.Id);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installed theme {Source} was rejected: {Reason}", id, ex.Message);
        }
        return null;
    }

    /// <summary>
    /// Opens the image file <paramref name="name"/> (<c>icons/new.png</c>, already checked to be a plain name) of the
    /// theme in <paramref name="themeFolder"/>, or returns null if there is none. Links aren't followed: an
    /// <c>icons</c> folder or a file that is one is refused, so a theme can't point outside its own folder (issue #572).
    /// </summary>
    private static FileStream? OpenImage(string themeFolder, string name)
    {
        var imageFolder = new DirectoryInfo(Path.Combine(themeFolder, IconImageReader.Folder.TrimEnd('/')));
        var file = new FileInfo(Path.Combine(imageFolder.FullName, name[IconImageReader.Folder.Length..]));
        if (!imageFolder.Exists || !file.Exists) return null;
        if (IsLinkOrReparsePoint(imageFolder) || IsLinkOrReparsePoint(file))
            throw new InvalidDataException("it is, or is in, a link, and links aren't followed");
        return file.OpenRead();

        static bool IsLinkOrReparsePoint(FileSystemInfo info) =>
            info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    /// <summary>Reads and checks the theme in a zip file, without installing it (issue #562). Never throws.</summary>
    public ThemePackage ReadZip(Stream zip, string source) => ThemePackage.Read(zip, source, baseColors, logger);

    /// <summary>Reads and checks the themes in the themes repository's zip, without installing any (issue #564).</summary>
    /// <exception cref="InvalidDataException">It isn't a zip file, or it has no themes.</exception>
    public IReadOnlyList<ThemePackage> ReadRepository(byte[] zip) => ThemePackage.ReadRepository(zip, baseColors, logger);

    /// <summary>What installed themes' colours are laid over.</summary>
    public ThemeBase BaseColors => baseColors;

    /// <summary>Whether the folder for <paramref name="id"/> has a theme in it, even one that can't be used.</summary>
    public bool Contains(string id) => WhyNotAnId(id) is null && File.Exists(Path.Combine(folder, id, ThemeFile));

    /// <summary>
    /// Whether the installed theme with <paramref name="package"/>'s ID has the same files as it. False if there
    /// is none, or it can't be read. Never throws.
    /// </summary>
    public bool Matches(ThemePackage package)
    {
        if (package.Theme is not { } theme || !Contains(theme.Id)) return false;
        try
        {
            var path = Path.Combine(folder, theme.Id);
            var icons = Path.Combine(path, IconsFile);
            return Same(Path.Combine(path, ThemeFile), package.ThemeFile, ThemeLoader.MaxFileBytes)
                && (package.IconsFile is { } iconsFile
                    ? File.Exists(icons) && Same(icons, iconsFile, IconSetLoader.MaxFileBytes)
                    : !File.Exists(icons));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installed theme {Source} couldn't be compared: {Reason}", theme.Id, ex.Message);
            return false;
        }

        static bool Same(string path, ReadOnlyMemory<byte> contents, int maxBytes)
        {
            using var stream = File.OpenRead(path);
            return DataFile.ReadCapped(stream, maxBytes).Span.SequenceEqual(contents.Span);
        }
    }

    /// <summary>
    /// Writes a theme that was accepted to its folder, in place of any that is there. Other files in the folder
    /// are left alone. Throws if it can't be written.
    /// </summary>
    public void Install(ThemePackage package)
    {
        var id = package.Theme?.Id ?? throw new ArgumentException("The theme was refused.", nameof(package));
        var path = FolderOf(id);
        // A link is someone's own copy, kept elsewhere: the theme takes the link's place, not that copy's.
        if (IsLink(path)) Directory.Delete(path);
        Directory.CreateDirectory(path);

        var icons = Path.Combine(path, IconsFile);
        if (package.IconsFile is { } iconsFile) Replace(icons, iconsFile);
        Replace(Path.Combine(path, ThemeFile), package.ThemeFile);
        if (package.IconsFile is null) File.Delete(icons);
        logger.LogInformation("Theme {Id} was installed.", id);
    }

    /// <summary>
    /// Deletes an installed theme's files, and its folder unless something else is in it. Throws if they can't
    /// be deleted.
    /// </summary>
    public void Delete(string id)
    {
        var path = FolderOf(id);
        if (IsLink(path))
        {
            Directory.Delete(path);
        }
        else if (Directory.Exists(path))
        {
            File.Delete(Path.Combine(path, ThemeFile));
            File.Delete(Path.Combine(path, IconsFile));
            if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        logger.LogInformation("Theme {Id} was removed.", id);
    }

    private string FolderOf(string id) =>
        WhyNotAnId(id) is { } reason ? throw new ArgumentException(reason, nameof(id)) : Path.Combine(folder, id);

    private static bool IsLink(string path) => new DirectoryInfo(path) is { Exists: true, LinkTarget: not null };

    /// <summary>Writes beside the file and then swaps, so that a failed write can't leave half a file.</summary>
    private static void Replace(string path, ReadOnlyMemory<byte> contents)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, contents.Span);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Why <paramref name="id"/> can't be an installed theme's ID, or null if it can.</summary>
    public static string? WhyNotAnId(string id)
    {
        if (id.Length is 0 or > MaxIdLength) return $"an ID must have 1 to {MaxIdLength} characters";
        if (!id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return "an ID may only have the characters a-z, 0-9 and -";
        if (BuiltInThemes.Ids.Contains(id)) return "a built-in theme has this ID";
        // Windows keeps these names for devices, so no folder can have one there.
        if (id is "con" or "prn" or "aux" or "nul"
            || (id.Length == 4 && (id.StartsWith("com", StringComparison.Ordinal) || id.StartsWith("lpt", StringComparison.Ordinal))
                && char.IsAsciiDigit(id[3])))
            return "Windows doesn't allow a folder with this name";
        return null;
    }
}
