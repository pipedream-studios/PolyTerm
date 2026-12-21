using System.IO.Compression;
using System.Text;
using System.Text.Json;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;

namespace PolyTerm.ThemeCheck;

/// <summary>
/// Builds what the themes repository publishes for Browse (issue #628): every theme's zip and the
/// <see cref="ThemeIndex"/> that lists them. It is only built from themes that pass <see cref="ThemeChecker"/>, so
/// what is published is what the app can use. Needs Avalonia to be running, as the checker does.
/// </summary>
internal static class ThemePublisher
{
    /// <summary>
    /// The files are given this time in their zips, so that the same themes give the same zips, which would
    /// show in a diff. A zip can't hold a date before 1980.
    /// </summary>
    private static readonly DateTimeOffset ZipTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Checks the themes in <paramref name="themes"/> and, if they are all good, writes <c>index.json</c> and a zip
    /// for each to <paramref name="output"/>, which has to be empty or not exist. Nothing is written otherwise.
    /// </summary>
    /// <param name="tag">The tag of the release the files will be published in. The index says where its zips are by it.</param>
    /// <param name="schemes">The folder of terminal scheme folders (issue #675), published with the themes, or null if there is none.</param>
    /// <returns>Each folder checked, as <see cref="ThemeChecker.Check"/> gives them, with the index's own problems last. The index is null if there was a problem.</returns>
    public static (ThemeIndex? Index, IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Results) Publish(
        string themes, string output, string tag, ThemeBase baseColors, string? schemes = null)
    {
        themes = Path.TrimEndingDirectorySeparator(Path.GetFullPath(themes));
        var own = new List<string>();
        if (ThemeIndex.WhyNotATag(tag) is { } badTag) own.Add($"The tag \"{tag}\" can't be used: {badTag}.");
        if (File.Exists(Path.Combine(themes, InstalledThemes.ThemeFile))) own.Add("Give a folder of theme folders, not one theme's folder.");
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any() || File.Exists(output))
            own.Add($"The output folder {output} has to be empty or not exist.");
        if (own.Count > 0) return (null, [("The publication", own)]);

        var results = ThemeChecker.Check(themes, baseColors, schemes).ToList();
        if (results.Count == 0 || results.Any(result => result.Problems.Count > 0)) return (null, results);

        var zips = new Dictionary<string, byte[]>();
        var entries = new List<IndexTheme>();
        foreach (var folder in Directory.GetDirectories(themes).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
        {
            var (theme, zip, problems) = Build(Path.Combine(themes, folder), folder);
            if (problems.Count > 0)
            {
                results = [.. results.Where(result => result.Name != folder), (folder, problems)];
                continue;
            }
            entries.Add(theme!);
            zips[theme!.Zip.Name] = zip!;
        }

        var schemeEntries = new List<IndexScheme>();
        if (schemes is not null)
            foreach (var folder in Directory.GetDirectories(schemes).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
            {
                var (scheme, zip, problems) = BuildScheme(Path.Combine(schemes, folder), folder);
                if (problems.Count > 0)
                {
                    results = [.. results.Where(result => result.Name != SchemeChecker.ResultPrefix + folder), (SchemeChecker.ResultPrefix + folder, problems)];
                    continue;
                }
                schemeEntries.Add(scheme!);
                // The checker has refused a scheme with a theme's ID, so no zip is written over another.
                zips.Add(scheme!.Zip.Name, zip!);
            }
        if (results.Any(result => result.Problems.Count > 0)) return (null, results);

        var index = new ThemeIndex(ThemeIndex.CurrentFormat, tag, entries) { Schemes = schemeEntries };
        var json = index.ToJson();
        if (json.Length > ThemeIndex.MaxBytes / 2)
            return (null, [.. results, ("The index", [$"It is {json.Length} bytes, and the app takes at most {ThemeIndex.MaxBytes} bytes, so it is not published beyond half of that."])]);

        // What the app will make of what is written, so that the two can't drift apart.
        ThemeIndex.Parse(json);

        Directory.CreateDirectory(output);
        foreach (var (name, bytes) in zips) File.WriteAllBytes(Path.Combine(output, name), bytes);
        File.WriteAllBytes(Path.Combine(output, ThemeIndex.FileName), json);
        return (index, results);
    }

    /// <summary>One theme's index entry and its zip, or why it can't be in the index. The theme has passed the check.</summary>
    private static (IndexTheme? Theme, byte[]? Zip, List<string> Problems) Build(string path, string id)
    {
        var problems = new List<string>();
        var files = new List<(string Name, byte[] Bytes)>
        {
            (InstalledThemes.ThemeFile, File.ReadAllBytes(Path.Combine(path, InstalledThemes.ThemeFile))),
        };
        if (File.Exists(Path.Combine(path, InstalledThemes.IconsFile)))
            files.Add((InstalledThemes.IconsFile, File.ReadAllBytes(Path.Combine(path, InstalledThemes.IconsFile))));
        files.Add((ThemeLicense.FileName, File.ReadAllBytes(Path.Combine(path, ThemeLicense.FileName))));

        var images = Path.Combine(path, IconImageReader.Folder.TrimEnd('/'));
        if (Directory.Exists(images))
            foreach (var image in Directory.GetFiles(images).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
                files.Add((IconImageReader.Folder + image, File.ReadAllBytes(Path.Combine(images, image))));

        // The checker has already held theme.json to the size and encoding the index needs.
        var themeJson = files[0].Bytes;
        var text = Encoding.UTF8.GetString(themeJson);

        var (zip, zipProblem) = Zip(files);
        if (zipProblem is not null) return (null, null, [zipProblem]);

        var theme = new IndexTheme(
            id, text, OwnIcons: UsesOwnIcons(themeJson),
            new IndexZip(id + ".zip", zip!.Length, ThemeIndex.Hash(zip)),
            [.. files.Select(file => new IndexFile(file.Name, file.Bytes.Length, ThemeIndex.Hash(file.Bytes)))]);
        return (theme, zip, problems);
    }

    /// <summary>One scheme's index entry and its zip (<c>scheme.json</c> and <c>LICENSE.txt</c>), or why it can't be in the index. The scheme has passed the check.</summary>
    private static (IndexScheme? Scheme, byte[]? Zip, List<string> Problems) BuildScheme(string path, string id)
    {
        List<(string Name, byte[] Bytes)> files =
        [
            (InstalledSchemes.SchemeFile, File.ReadAllBytes(Path.Combine(path, InstalledSchemes.SchemeFile))),
            (ThemeLicense.FileName, File.ReadAllBytes(Path.Combine(path, ThemeLicense.FileName))),
        ];

        var (zip, zipProblem) = Zip(files);
        if (zipProblem is not null) return (null, null, [zipProblem]);

        var scheme = new IndexScheme(
            id, Encoding.UTF8.GetString(files[0].Bytes),
            new IndexZip(id + ".zip", zip!.Length, ThemeIndex.Hash(zip)),
            [.. files.Select(file => new IndexFile(file.Name, file.Bytes.Length, ThemeIndex.Hash(file.Bytes)))]);
        return (scheme, zip, []);
    }

    /// <summary>The files in a zip, or why they can't be one the app takes. They are written in the order given.</summary>
    private static (byte[]? Zip, string? Problem) Zip(IReadOnlyList<(string Name, byte[] Bytes)> files)
    {
        byte[] zip;
        using (var stream = new MemoryStream())
        {
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, bytes) in files)
                {
                    var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
                    entry.LastWriteTime = ZipTime;
                    using var entryStream = entry.Open();
                    entryStream.Write(bytes);
                }
            }
            zip = stream.ToArray();
        }
        return zip.Length > ThemeIndex.MaxZipBytes
            ? (null, $"Its zip is {zip.Length} bytes, and the app takes at most {ThemeIndex.MaxZipBytes}.")
            : (zip, null);
    }

    /// <summary>Whether <c>theme.json</c> asks for the icon set in the theme's own folder. It has been read by the loader already.</summary>
    private static bool UsesOwnIcons(byte[] themeJson)
    {
        using var document = JsonDocument.Parse(themeJson);
        return document.RootElement.TryGetProperty("icons", out var icons)
            && icons.ValueKind == JsonValueKind.String && icons.GetString() == ThemeLoader.OwnIcons;
    }
}
