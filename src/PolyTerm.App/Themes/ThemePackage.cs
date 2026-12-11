using System.Collections.ObjectModel;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// A theme read from a zip file (issue #562), checked but not installed yet. Only <c>theme.json</c>, the
/// <c>icons.json</c> beside it, the image files (issue #574) that <c>icons.json</c> names and its
/// <c>LICENSE.txt</c> (issue #576) are read, into memory and within the loader's limits. Nothing is extracted, so
/// the names and paths in a zip can't decide where anything is written.
/// </summary>
/// <param name="Theme">The theme, or null if it was refused. <see cref="Problems"/> then says why.</param>
/// <param name="ThemeFile">The contents of its <c>theme.json</c>.</param>
/// <param name="IconsFile">The contents of its <c>icons.json</c>, or null if it doesn't use one.</param>
/// <param name="LicenseFile">
/// The contents of its <c>LICENSE.txt</c>, or null if it has none, or it couldn't be used and <see cref="Problems"/>
/// says why. A bad one doesn't cost the theme.
/// </param>
/// <param name="LicenseText"><paramref name="LicenseFile"/> as text, ready to show.</param>
/// <param name="Images">
/// The image files that were read and passed the loader's checks, by the name <c>icons.json</c> gives them
/// (<c>icons/new.png</c>). Empty if the theme was refused, or has none.
/// </param>
/// <param name="Problems">What the loader refused, dropped or ignored, as sentences to show the user.</param>
internal sealed record ThemePackage(
    ThemeDefinition? Theme, ReadOnlyMemory<byte> ThemeFile, ReadOnlyMemory<byte>? IconsFile,
    ReadOnlyMemory<byte>? LicenseFile, string? LicenseText,
    IReadOnlyDictionary<string, ReadOnlyMemory<byte>> Images, IReadOnlyList<string> Problems)
{
    /// <summary>
    /// For importing one theme's zip: far more than a theme needs (its images are at most
    /// <see cref="IconImageReader.MaxBytesPerSet"/>), with room for files PolyTerm doesn't read, such as a screenshot.
    /// The themes repository's zip has its own, larger limit: <see cref="ThemeRepository.MaxZip"/>.
    /// </summary>
    public const int MaxZipBytes = 16 * 1024 * 1024;

    /// <summary>Reads the theme in <paramref name="zip"/>. Never throws. UI thread only, as the loader is.</summary>
    /// <param name="zip">The zip file.</param>
    /// <param name="source">What to call it in messages, such as its file name.</param>
    /// <param name="baseColors">What the theme's colours are laid over, for the checks.</param>
    /// <param name="logger">Also gets every problem.</param>
    public static ThemePackage Read(Stream zip, string source, ThemeBase baseColors, ILogger logger)
    {
        var problems = new ProblemLogger(logger);
        try
        {
            using var archive = OpenZip(ReadZip(zip));
            return Read(Index(archive), FindTheme(archive), source, baseColors, problems);
        }
        catch (Exception ex)
        {
            return Refused(source, ex.Message, problems);
        }
    }

    /// <summary>
    /// Reads every theme in the themes repository's own zip (issue #564), where they are at
    /// <c>&lt;top folder&gt;/themes/&lt;id&gt;/</c>. One that can't be used is in the list too, without its
    /// <see cref="Theme"/>. UI thread only, as the loader is.
    /// </summary>
    /// <exception cref="InvalidDataException">It isn't a zip file, or it has no themes.</exception>
    public static IReadOnlyList<ThemePackage> ReadRepository(byte[] zip, ThemeBase baseColors, ILogger logger)
    {
        using var archive = OpenZip(zip);
        var packages = new List<ThemePackage>();
        var index = Index(archive);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Split('/') is not [_, "themes", var folder, InstalledThemes.ThemeFile]) continue;
            var problems = new ProblemLogger(logger);
            try
            {
                var package = Read(index, entry, folder, baseColors, problems);
                // Folders are unique, so this also keeps two themes from having the same ID.
                packages.Add(package.Theme is { } theme && theme.Id != folder
                    ? Refused(folder, $"its ID is \"{theme.Id}\", which isn't its folder's name", problems)
                    : package);
            }
            catch (Exception ex)
            {
                packages.Add(Refused(folder, ex.Message, problems));
            }
        }
        return packages.Count > 0 ? packages : throw new InvalidDataException("it has no themes");
    }

    /// <summary>The entries by full name, so that finding a theme's files isn't a search of the whole zip each time. The first of a name wins.</summary>
    private static Dictionary<string, ZipArchiveEntry> Index(ZipArchive archive)
    {
        var index = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in archive.Entries) index.TryAdd(entry.FullName, entry);
        return index;
    }

    private static ThemePackage Read(
        Dictionary<string, ZipArchiveEntry> index, ZipArchiveEntry themeEntry, string source,
        ThemeBase baseColors, ProblemLogger problems)
    {
        var themeFile = Read(themeEntry, ThemeLoader.MaxFileBytes);

        var themeFolder = themeEntry.FullName[..^InstalledThemes.ThemeFile.Length];
        ReadOnlyMemory<byte>? iconsFile = null;
        var images = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal);
        var theme = ThemeLoader.Load(AsStream(themeFile), source, () =>
        {
            if (!index.TryGetValue(themeFolder + InstalledThemes.IconsFile, out var entry)) return null;
            iconsFile = Read(entry, IconSetLoader.MaxFileBytes);
            return AsStream(iconsFile.Value);
        }, IconLibrary.BuiltIn, baseColors, problems, name =>
        {
            // Only a file the icon set names, and it has already checked that the name is a plain one in icons/.
            // The check on the bytes is the icon set's: its reader is what calls this.
            if (!index.TryGetValue(themeFolder + name, out var entry)) return null;
            var contents = Read(entry, IconImageReader.MaxFileBytes);
            images[name] = contents;
            return AsStream(contents);
        });

        if (theme is not null && InstalledThemes.WhyNotAnId(theme.Id) is { } reason)
            return Refused(source, $"its ID is \"{theme.Id}\", and {reason}", problems);
        if (theme is null)
            return new ThemePackage(null, themeFile, iconsFile, null, null, ReadOnlyDictionary<string, ReadOnlyMemory<byte>>.Empty, problems.Problems);

        var (licenseFile, licenseText) = ReadLicense(index, themeFolder, source, problems);
        return new ThemePackage(theme, themeFile, iconsFile, licenseFile, licenseText, images, problems.Problems);
    }

    /// <summary>
    /// The theme's <c>LICENSE.txt</c> and its text, or neither if there isn't one or it can't be used, which is
    /// a problem to show but doesn't refuse the theme (issue #576).
    /// </summary>
    private static (ReadOnlyMemory<byte>?, string?) ReadLicense(
        Dictionary<string, ZipArchiveEntry> index, string themeFolder, string source, ProblemLogger problems)
    {
        if (!index.TryGetValue(themeFolder + ThemeLicense.FileName, out var entry)) return (null, null);
        string reason;
        try
        {
            var contents = Read(entry, ThemeLicense.MaxBytes);
            var (text, why) = ThemeLicense.Check(contents.Span);
            if (text is not null) return (contents, text);
            reason = $"{ThemeLicense.FileName} {why}";
        }
        catch (InvalidDataException ex)
        {
            reason = ex.Message;
        }
        problems.LogWarning("Theme {Source}: {Reason}, so it has no licence text.", source, reason);
        return (null, null);
    }

    private static ThemePackage Refused(string source, string reason, ProblemLogger problems)
    {
        problems.LogWarning("Theme {Source} was rejected: {Reason}", source, reason);
        return new ThemePackage(null, default, null, null, null, ReadOnlyDictionary<string, ReadOnlyMemory<byte>>.Empty, problems.Problems);
    }

    /// <summary>The one <c>theme.json</c>, at the top of the zip or in a folder there, which is how most tools zip a folder.</summary>
    private static ZipArchiveEntry FindTheme(ZipArchive archive)
    {
        var found = archive.Entries
            .Where(e => e.FullName.Split('/', '\\') is [InstalledThemes.ThemeFile] or [_, InstalledThemes.ThemeFile])
            .Take(2).ToList();
        return found switch
        {
            [var only] => only,
            [] => throw new InvalidDataException("it has no theme.json, at the top or in a folder there"),
            _ => throw new InvalidDataException("it has more than one theme.json, and a zip can only hold one theme"),
        };
    }

    private static ZipArchive OpenZip(byte[] bytes)
    {
        try
        {
            return new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("it isn't a zip file, or it is damaged", ex);
        }
    }

    private static byte[] ReadZip(Stream zip)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = zip.Read(buffer)) > 0)
        {
            if (copy.Length + read > MaxZipBytes)
                throw new InvalidDataException($"the zip is larger than {MaxZipBytes / (1024 * 1024)} MiB");
            copy.Write(buffer, 0, read);
        }
        return copy.ToArray();
    }

    // Capped by what comes out, whatever size the zip claims.
    private static ReadOnlyMemory<byte> Read(ZipArchiveEntry entry, int maxBytes)
    {
        try
        {
            using var stream = entry.Open();
            // A copy of its own size: what ReadCapped returns holds on to a buffer as large as the limit, which
            // adds up over a repository's worth of themes.
            return DataFile.ReadCapped(stream, maxBytes).ToArray();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"{entry.Name} can't be read: {ex.Message}", ex);
        }
    }

    private static MemoryStream AsStream(ReadOnlyMemory<byte> bytes) => new(bytes.ToArray(), writable: false);
}
