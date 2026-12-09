using System.IO.Compression;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// A theme read from a zip file (issue #562), checked but not installed yet. Only <c>theme.json</c> and the
/// <c>icons.json</c> beside it are read, into memory and within the loader's limits. Nothing is extracted, so
/// the names and paths in a zip can't decide where anything is written.
/// </summary>
/// <param name="Theme">The theme, or null if it was refused. <see cref="Problems"/> then says why.</param>
/// <param name="ThemeFile">The contents of its <c>theme.json</c>.</param>
/// <param name="IconsFile">The contents of its <c>icons.json</c>, or null if it doesn't use one.</param>
/// <param name="Problems">What the loader refused, dropped or ignored, as sentences to show the user.</param>
internal sealed record ThemePackage(
    ThemeDefinition? Theme, ReadOnlyMemory<byte> ThemeFile, ReadOnlyMemory<byte>? IconsFile, IReadOnlyList<string> Problems)
{
    /// <summary>Far more than a theme needs, with room for files PolyTerm doesn't read, such as a screenshot.</summary>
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
            return Read(archive, FindTheme(archive), source, baseColors, problems);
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
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.Split('/') is not [_, "themes", var folder, InstalledThemes.ThemeFile]) continue;
            var problems = new ProblemLogger(logger);
            try
            {
                var package = Read(archive, entry, folder, baseColors, problems);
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

    private static ThemePackage Read(ZipArchive archive, ZipArchiveEntry themeEntry, string source, ThemeBase baseColors, ProblemLogger problems)
    {
        var themeFile = Read(themeEntry, ThemeLoader.MaxFileBytes);

        var iconsPath = themeEntry.FullName[..^InstalledThemes.ThemeFile.Length] + InstalledThemes.IconsFile;
        ReadOnlyMemory<byte>? iconsFile = null;
        var theme = ThemeLoader.Load(AsStream(themeFile), source, () =>
        {
            if (archive.Entries.FirstOrDefault(e => e.FullName == iconsPath) is not { } entry) return null;
            iconsFile = Read(entry, IconSetLoader.MaxFileBytes);
            return AsStream(iconsFile.Value);
        }, IconLibrary.BuiltIn, baseColors, problems);

        if (theme is not null && InstalledThemes.WhyNotAnId(theme.Id) is { } reason)
            return Refused(source, $"its ID is \"{theme.Id}\", and {reason}", problems);
        return new ThemePackage(theme, themeFile, iconsFile, problems.Problems);
    }

    private static ThemePackage Refused(string source, string reason, ProblemLogger problems)
    {
        problems.LogWarning("Theme {Source} was rejected: {Reason}", source, reason);
        return new ThemePackage(null, default, null, problems.Problems);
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
