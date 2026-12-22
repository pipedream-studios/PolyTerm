using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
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
    }

    /// <summary>Reads and checks the theme in a zip file, without installing it (issue #562). Never throws.</summary>
    public ThemePackage ReadZip(Stream zip, string source) => ThemePackage.Read(zip, source, baseColors, logger);

    /// <summary>
    /// The theme the themes index lists (issue #628), read from its <c>theme.json</c> alone, which is all the Browse
    /// list needs: names, colours and font. A theme with icons of its own gets the default ones until its zip has
    /// been downloaded, so what the loader says about those is not a problem to log here. Null if it can't be
    /// used by this version of PolyTerm, and then why is logged. Never throws. UI thread only, as the loader is.
    /// </summary>
    public ThemeDefinition? ReadListed(IndexTheme entry)
    {
        try
        {
            var quiet = new ProblemLogger(NullLogger.Instance);
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(entry.ThemeJson), writable: false);
            var theme = ThemeLoader.Load(stream, entry.Id, () => null, IconLibrary.BuiltIn, baseColors, quiet, null);
            if (theme is not null && theme.Id == entry.Id && WhyNotAnId(theme.Id) is null) return theme;
            logger.LogWarning("Theme {Source} in the themes index can't be used: {Reason}", entry.Id,
                theme is null ? string.Join(" ", quiet.Problems) : theme.Id != entry.Id ? $"its ID is \"{theme.Id}\", which isn't its folder's name" : WhyNotAnId(theme.Id)!);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Theme {Source} in the themes index can't be used: {Reason}", entry.Id, ex.Message);
        }
        return null;
    }

    /// <summary>What installed themes' colours are laid over.</summary>
    public ThemeBase BaseColors => baseColors;

    /// <summary>Whether the folder for <paramref name="id"/> has a theme in it, even one that can't be used.</summary>
    public bool Contains(string id) => WhyNotAnId(id) is null && File.Exists(Path.Combine(folder, id, ThemeFile));

    /// <summary>
    /// Whether the installed theme with <paramref name="entry"/>'s ID has the same files as the themes index says it
    /// has (issue #628): the same size and SHA-256 for each, and no <c>icons.json</c> or <c>LICENSE.txt</c> the
    /// index doesn't have. False if there is none, or it can't be read. Never throws.
    /// </summary>
    public bool Matches(IndexTheme entry)
    {
        if (!Contains(entry.Id)) return false;
        try
        {
            var path = Path.Combine(folder, entry.Id);
            // The images the theme names are the same ones if icons.json is, so those in the index are all to compare.
            return entry.Files.All(file => Same(path, file))
                // A file the index doesn't have, because the theme has none or it couldn't be used, isn't one to keep.
                && entry.Files.Any(file => file.Name == IconsFile) == File.Exists(Path.Combine(path, IconsFile))
                && entry.Files.Any(file => file.Name == ThemeLicense.FileName) == File.Exists(Path.Combine(path, ThemeLicense.FileName));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Installed theme {Source} couldn't be compared: {Reason}", entry.Id, ex.Message);
            return false;
        }

        static bool Same(string themeFolder, IndexFile file)
        {
            var isImage = file.Name.StartsWith(IconImageReader.Folder, StringComparison.Ordinal);
            var path = isImage ? ImagePath(themeFolder, file.Name) : Path.Combine(themeFolder, file.Name);
            // An image that is missing, or is a link, which the loader doesn't follow, isn't the same. Nor is a licence that is one.
            if (path is null || (isImage && !IsNotLink(path)) || (file.Name == ThemeLicense.FileName && !IsPlainFile(path))) return false;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.Size) return false;
            using var stream = info.OpenRead();
            return ThemeIndex.Hash(DataFile.ReadCapped(stream, (int)Math.Min(file.Size, int.MaxValue)).Span) == file.Sha256;
        }

        static bool IsPlainFile(string path) => new FileInfo(path) is { Exists: true } info && !IsLinkOrReparsePoint(info);
    }

    /// <summary>Whether the installed theme <paramref name="id"/> has a <c>LICENSE.txt</c>, which may still be one that can't be shown. Never throws.</summary>
    public bool HasLicense(string id)
    {
        try
        {
            return WhyNotAnId(id) is null && File.Exists(Path.Combine(folder, id, ThemeLicense.FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The licence text of the installed theme <paramref name="id"/> (issue #576), read from its folder each time.
    /// <c>Problem</c> says why there is no <c>Text</c> when there is a file that can't be shown, and both are null
    /// if there is no file. A link isn't followed. Never throws.
    /// </summary>
    public (string? Text, string? Problem) ReadLicense(string id)
    {
        if (!HasLicense(id)) return (null, null);
        try
        {
            var file = new FileInfo(Path.Combine(folder, id, ThemeLicense.FileName));
            if (IsLinkOrReparsePoint(file) || file.Directory is { } themeFolder && IsLinkOrReparsePoint(themeFolder))
                return (null, $"{ThemeLicense.FileName} is, or is in, a link, and links aren't followed");
            using var stream = file.OpenRead();
            var (text, why) = ThemeLicense.Check(DataFile.ReadCapped(stream, ThemeLicense.MaxBytes).Span);
            return (text, why is null ? null : $"{ThemeLicense.FileName} {why}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning("Installed theme {Source}: its licence couldn't be read: {Reason}", id, ex.Message);
            return (null, $"{ThemeLicense.FileName} can't be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes a theme that was accepted to its folder, in place of any that is there, with its images (issue #574)
    /// in <c>icons/</c> and without any the old version had and this one doesn't, and its <c>LICENSE.txt</c>
    /// (issue #576), which an old version's is not kept for. Other files in the folder are left alone. Throws if
    /// it can't be written.
    /// </summary>
    /// <remarks>
    /// Every file is written beside its place first, and only when all of them are written does one go into
    /// place, so a write that fails (a full disk, a file that is locked) leaves the old theme as it was.
    /// </remarks>
    public void Install(ThemePackage package)
    {
        var id = package.Theme?.Id ?? throw new ArgumentException("The theme was refused.", nameof(package));
        var path = FolderOf(id);
        // A link is someone's own copy, kept elsewhere: the theme takes the link's place, not that copy's.
        if (IsLink(path)) Directory.Delete(path);
        Directory.CreateDirectory(path);

        var icons = Path.Combine(path, IconsFile);
        var license = Path.Combine(path, ThemeLicense.FileName);
        // Read before anything is replaced: they are the names of the images that were installed with the old version.
        var oldImages = File.Exists(icons) ? IconSetLoader.ImageNames(ReadOrEmpty(icons)) : [];

        var imageFolder = Path.Combine(path, IconImageReader.Folder.TrimEnd('/'));
        var staged = new List<(string Temporary, string Target)>();
        try
        {
            if (package.Images.Count > 0)
            {
                // A link here would send the images wherever it points. The loader doesn't follow it either.
                if (IsLink(imageFolder)) Directory.Delete(imageFolder);
                Directory.CreateDirectory(imageFolder);
                foreach (var (name, contents) in package.Images)
                    staged.Add((Stage(ImagePath(path, name)!, contents), ImagePath(path, name)!));
            }
            if (package.IconsFile is { } iconsFile) staged.Add((Stage(icons, iconsFile), icons));
            if (package.LicenseFile is { } licenseFile) staged.Add((Stage(license, licenseFile), license));
            var theme = Path.Combine(path, ThemeFile);
            staged.Add((Stage(theme, package.ThemeFile), theme));
        }
        catch
        {
            foreach (var (temporary, _) in staged) TryDelete(temporary);
            throw;
        }

        // The images first and theme.json last: a theme is only there once its file is.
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
            foreach (var (temporary, _) in staged.Skip(finished)) TryDelete(temporary);
            throw;
        }

        if (package.IconsFile is null) File.Delete(icons);
        // The old version's licence is no longer this theme's.
        if (package.LicenseFile is null) File.Delete(license);
        // Compared ignoring case, because macOS and Windows would take "Ssh.png" and "ssh.png" for one file, and
        // deleting the old one would delete the new.
        foreach (var stale in oldImages.Where(old => !package.Images.Keys.Contains(old, StringComparer.OrdinalIgnoreCase)))
        {
            try
            {
                DeleteImage(path, stale);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The theme is installed whole; this is only an old file that stays.
                logger.LogWarning("Theme {Id}: the old image {Image} couldn't be deleted: {Reason}", id, stale, ex.Message);
            }
        }
        DeleteIfEmpty(imageFolder);
        logger.LogInformation("Theme {Id} was installed.", id);
    }

    /// <summary>
    /// Deletes an installed theme's files, with its <c>LICENSE.txt</c> (issue #576), the images its <c>icons.json</c> names and then its
    /// <c>icons/</c> folder if nothing else is in it (issue #574), and its own folder unless something else is in it.
    /// Throws if they can't be deleted.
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
            var icons = Path.Combine(path, IconsFile);
            // theme.json goes last, so that a theme that couldn't be removed is still listed to try again.
            if (File.Exists(icons)) foreach (var image in IconSetLoader.ImageNames(ReadOrEmpty(icons))) DeleteImage(path, image);
            File.Delete(icons);
            File.Delete(Path.Combine(path, ThemeLicense.FileName));
            DeleteIfEmpty(Path.Combine(path, IconImageReader.Folder.TrimEnd('/')));
            File.Delete(Path.Combine(path, ThemeFile));
            if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        logger.LogInformation("Theme {Id} was removed.", id);
    }

    private string FolderOf(string id) =>
        WhyNotAnId(id) is { } reason ? throw new ArgumentException(reason, nameof(id)) : Path.Combine(folder, id);

    internal static bool IsLink(string path) => new DirectoryInfo(path) is { Exists: true, LinkTarget: not null };

    internal static bool IsLinkOrReparsePoint(FileSystemInfo info) =>
        info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>Whether the image file at <paramref name="file"/> is there and is a plain one, in a folder that is too.</summary>
    private static bool IsNotLink(string file) =>
        new FileInfo(file) is { Exists: true } info && !IsLinkOrReparsePoint(info)
        && info.Directory is { } imageFolder && !IsLinkOrReparsePoint(imageFolder);

    /// <summary>Where the image <paramref name="name"/> (<c>icons/new.png</c>) of the theme in <paramref name="themeFolder"/> is, or null if the name isn't one a theme can have.</summary>
    private static string? ImagePath(string themeFolder, string name) =>
        IconImageReader.WhyNotAName(name) is null
            ? Path.Combine(themeFolder, IconImageReader.Folder.TrimEnd('/'), name[IconImageReader.Folder.Length..])
            : null;

    /// <summary>Deletes the image <paramref name="name"/> if it is there. A link is not followed into, and one in the place of the file is deleted, not what it points at.</summary>
    private static void DeleteImage(string themeFolder, string name)
    {
        if (ImagePath(themeFolder, name) is not { } file) return;
        var imageFolder = new DirectoryInfo(Path.GetDirectoryName(file)!);
        if (!imageFolder.Exists || IsLinkOrReparsePoint(imageFolder)) return;
        File.Delete(file);
    }

    private static void DeleteIfEmpty(string directory)
    {
        if (Directory.Exists(directory) && !IsLink(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private static ReadOnlyMemory<byte> ReadOrEmpty(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            return DataFile.ReadCapped(stream, IconSetLoader.MaxFileBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return default;
        }
    }

    /// <summary>Writes <paramref name="contents"/> beside <paramref name="path"/> and returns where. It is moved into place by the caller.</summary>
    internal static string Stage(string path, ReadOnlyMemory<byte> contents)
    {
        var temporary = path + ".tmp";
        // Not written through whatever is there, such as a link left by something that was cut short.
        File.Delete(temporary);
        try
        {
            using var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
            stream.Write(contents.Span);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
        return temporary;
    }

    internal static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // It was only a temporary file.
        }
    }

    /// <summary>Why <paramref name="id"/> can't be an installed theme's ID, or null if it can.</summary>
    public static string? WhyNotAnId(string id) =>
        WhyNotAFolderId(id) ?? (BuiltInThemes.Ids.Contains(id) ? "a built-in theme has this ID" : null);

    /// <summary>
    /// Why <paramref name="id"/> can't name an installed item's folder, or null if it can: the rule for an installed
    /// theme's ID without the built-in themes' IDs, which installed terminal schemes (issue #673) follow too.
    /// </summary>
    public static string? WhyNotAFolderId(string id)
    {
        if (id.Length is 0 or > MaxIdLength) return $"an ID must have 1 to {MaxIdLength} characters";
        if (!id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'))
            return "an ID may only have the characters a-z, 0-9 and -";
        // Windows keeps these names for devices, so no folder can have one there.
        if (id is "con" or "prn" or "aux" or "nul"
            || (id.Length == 4 && (id.StartsWith("com", StringComparison.Ordinal) || id.StartsWith("lpt", StringComparison.Ordinal))
                && char.IsAsciiDigit(id[3])))
            return "Windows doesn't allow a folder with this name";
        return null;
    }
}
