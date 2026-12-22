using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;

namespace PolyTerm.ThemeCheck;

/// <summary>
/// The rules for a theme in the PolyTerm-Themes repository (issue #563). The app's own loader reads it, and
/// anything the app would refuse, drop or ignore is a problem here. On top of that come rules the app doesn't
/// have: who made it, its licence, which files its folder may hold, that its PNG files decode, and how much the
/// themes together take. Needs Avalonia to be running.
/// </summary>
internal static class ThemeChecker
{
    /// <summary>Each theme's licence text, beside its <c>theme.json</c> (issue #576). The app shows it, and has the same rules for it.</summary>
    public const string LicenseFile = ThemeLicense.FileName;

    /// <summary>
    /// The most all the themes may take together, in bytes. PolyTerm 1.3.x downloads the whole repository as one zip
    /// (<see cref="LegacyMaxZip"/>), which holds them as they are (images hardly shrink) and has to come under what
    /// those versions take, with room for the repository's other files. Well under it, so that one theme merged late can't
    /// make their Browse fail for everyone. Newer versions download one theme at a time and don't depend on this (issue #628).
    /// </summary>
    public const long MaxTotalBytes = 20L * 1024 * 1024;

    /// <summary>The most PolyTerm 1.3.x will download of the repository's zip, in bytes.</summary>
    public const long LegacyMaxZip = 32L * 1024 * 1024;

    /// <summary>The licences the themes repository accepts, as SPDX identifiers (decided on issue #576).</summary>
    public static readonly IReadOnlyList<string> AcceptedLicenses =
        ["MIT", "ISC", "BSD-2-Clause", "BSD-3-Clause", "Apache-2.0", "CC0-1.0", "CC-BY-4.0"];

    /// <summary>
    /// Checks one theme's folder, if <paramref name="path"/> has a <c>theme.json</c>, or else every folder in it.
    /// </summary>
    /// <param name="schemes">
    /// The repository's folder of terminal scheme folders (issue #675), checked with the themes, or null if there is
    /// none. A theme may suggest a scheme in it, besides the built-in ones.
    /// </param>
    /// <returns>Each folder checked, by name (a scheme's with <c>schemes/</c> before it), with its problems. A theme with none is good.</returns>
    public static IReadOnlyList<(string Name, IReadOnlyList<string> Problems)> Check(string path, ThemeBase baseColors, string? schemes = null)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var schemeResults = schemes is null ? SchemeChecker.NoSchemes : SchemeChecker.Check(schemes);
        var schemeNames = TerminalColorScheme.BuiltIn.Select(scheme => scheme.Name)
            .Concat(schemeResults.Schemes.Select(scheme => scheme.Name)).ToHashSet(StringComparer.Ordinal);

        var results = new List<(string, IReadOnlyList<string>)>();
        if (File.Exists(Path.Combine(path, InstalledThemes.ThemeFile)))
        {
            results.Add((Path.GetFileName(path), CheckTheme(path, baseColors, schemeNames).Problems));
            results.AddRange(schemeResults.Results);
            return results;
        }

        var names = BuiltInThemes.Load(baseColors, NullLogger.Instance)
            .ToDictionary(theme => theme.Name, _ => "a built-in theme", StringComparer.OrdinalIgnoreCase);
        var themeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            if (!Directory.Exists(entry))
            {
                results.Add((name, ["Only theme folders belong here."]));
                continue;
            }
            themeIds.Add(name);
            var (theme, problems) = CheckTheme(entry, baseColors, schemeNames);
            // The menu shows only the name, so two themes can't share one.
            if (theme is not null && !names.TryAdd(theme.Name, $"the theme in {name}"))
                problems.Add($"Its name, \"{theme.Name}\", is also the name of {names[theme.Name]}.");
            results.Add((name, problems));
        }
        results.AddRange(schemeResults.Results.Select(result =>
            themeIds.Contains(result.Name[SchemeChecker.ResultPrefix.Length..])
                // A theme's zip is <id>.zip, and so is a scheme's, in the one release.
                ? (result.Name, (IReadOnlyList<string>)[.. result.Problems, "Its ID is also a theme's, and both would be published as that ID's .zip in the one release."])
                : result));

        var folders = results.Select(result => result.Item1).Where(name => !name.StartsWith(SchemeChecker.ResultPrefix, StringComparison.Ordinal))
            .Select(name => Path.Combine(path, name)).Where(Directory.Exists)
            .Concat(schemeResults.Folders);
        var total = folders.Sum(SizeOf);
        if (total > MaxTotalBytes)
            results.Add((schemes is null ? "All the themes together" : "All the themes and schemes together",
                [$"They take {Mebibytes(total)} MiB, and the most the repository holds is {Mebibytes(MaxTotalBytes)} MiB: PolyTerm 1.3.x won't download more than {LegacyMaxZip / (1024 * 1024)} MiB, and its Browse would stop working for everyone."]));
        return results;
    }

    /// <summary>The bytes in every file under <paramref name="folder"/>. Links aren't followed, as nothing reads through them.</summary>
    internal static long SizeOf(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Sum(file => file.Length);

    private static string Mebibytes(long bytes) => (bytes / 1024.0 / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private static (ThemeDefinition? Theme, List<string> Problems) CheckTheme(string path, ThemeBase baseColors, IReadOnlySet<string> schemeNames)
    {
        if (IsLink(path)) return (null, ["It is a link, not a folder."]);
        var problems = new List<string>();
        var imageFolder = IconImageReader.Folder.TrimEnd('/');
        foreach (var entry in Directory.GetFileSystemEntries(path).Order(StringComparer.Ordinal))
        {
            var file = Path.GetFileName(entry);
            if (file == imageFolder)
            {
                if (IsLink(entry) || !Directory.Exists(entry)) return (null, [$"\"{file}\" isn't a plain folder."]);
            }
            else if (file is not (InstalledThemes.ThemeFile or InstalledThemes.IconsFile or LicenseFile))
            {
                problems.Add($"\"{file}\" doesn't belong here: a theme is a {InstalledThemes.ThemeFile}, a {LicenseFile} and, if it has its own icons, an {InstalledThemes.IconsFile} with the image files it names in {imageFolder}/.");
            }
            else if (IsLink(entry) || Directory.Exists(entry))
            {
                return (null, [$"\"{file}\" isn't a plain file."]);
            }
        }

        var logger = new ProblemLogger(NullLogger.Instance);
        var theme = new InstalledThemes(Path.GetDirectoryName(path)!, baseColors, logger).Load(Path.GetFileName(path));
        // The loader keeps a scheme name that isn't built in (issue #674) and says so, which is no problem here: the
        // name is checked below against the built-in schemes and those in the repository. Its line names the scheme
        // in quotes; the one for a value that isn't a short string doesn't, and is still a problem.
        problems.AddRange(logger.Problems.Where(problem => !problem.Contains("suggestedTerminalScheme \"", StringComparison.Ordinal)));
        if (theme is null) return (null, problems);
        problems.AddRange(CheckSuggestedSchemes(Path.Combine(path, InstalledThemes.ThemeFile), schemeNames));

        // The loader uses the ID when there is no name, which would pass for one.
        if (theme.Name == theme.Id) problems.Add("It needs a \"name\" that isn't just its ID.");
        if (theme.Author is null) problems.Add("It needs an \"author\".");
        if (WhyNotAcceptedLicense(theme.License) is { } why) problems.Add(why);
        problems.AddRange(CheckLicenseFile(Path.Combine(path, LicenseFile)));
        problems.AddRange(CheckJsonFile(Path.Combine(path, InstalledThemes.ThemeFile), InstalledThemes.ThemeFile, ThemeIndex.MaxThemeJsonBytes));

        var iconsFile = Path.Combine(path, InstalledThemes.IconsFile);
        var usesOwnIcons = theme.Icons is not null && !IconLibrary.BuiltIn.Values.Contains(theme.Icons);
        if (usesOwnIcons)
        {
            // The icon loader takes any ID, since a set may be for a newer version. Here it is more likely a typo.
            var known = IconLibrary.BuiltIn.Values.SelectMany(set => set.Icons.Keys).ToHashSet(StringComparer.Ordinal);
            problems.AddRange(theme.Icons!.Icons.Keys.Where(id => !known.Contains(id))
                .Select(id => $"\"{id}\" in {InstalledThemes.IconsFile} isn't an icon ID."));
            // Read the way the app does when the theme is put in use. The files the loader couldn't read are already in the problems.
            if (theme.Icons.ReadSvgs() is { } svgProblem) problems.Add(svgProblem);
        }
        else if (File.Exists(iconsFile) && logger.Problems.Count == 0)
        {
            problems.Add($"It has an {InstalledThemes.IconsFile} but doesn't use it: \"icons\" has to be \"{ThemeLoader.OwnIcons}\".");
        }

        // A theme whose icons.json the loader refused is only reported for that, not again for each of its images.
        if (usesOwnIcons || logger.Problems.Count == 0)
            problems.AddRange(CheckImages(path, usesOwnIcons && File.Exists(iconsFile) ? ReadIcons(iconsFile) : []));
        return (theme, problems);
    }

    /// <summary>
    /// Why <paramref name="license"/> isn't one of the accepted licences, or null. It is an SPDX expression of
    /// identifiers joined by <c>AND</c> or <c>OR</c> (<c>MIT</c>, or <c>MIT AND CC-BY-4.0</c>), which is as much of SPDX as the repository needs.
    /// </summary>
    internal static string? WhyNotAcceptedLicense(string? license)
    {
        var tokens = license?.Split(' ') ?? [];
        var valid = tokens.Length % 2 == 1
            && tokens.Select((token, index) => index % 2 == 0 ? AcceptedLicenses.Contains(token) : token is "AND" or "OR").All(ok => ok);
        return valid ? null : $"Its \"license\" has to be one of {string.Join(", ", AcceptedLicenses)}, or some of them joined by AND or OR, such as \"MIT AND CC-BY-4.0\".";
    }

    /// <summary>What is wrong with the theme's licence file, or nothing. It is read as the text people will read, so it has to be plain.</summary>
    internal static IEnumerable<string> CheckLicenseFile(string file)
    {
        if (!File.Exists(file)) return [$"It needs a {LicenseFile} with the licence its \"license\" names."];
        var length = new FileInfo(file).Length;
        if (length > ThemeLicense.MaxBytes) return [$"{LicenseFile} is {length} bytes, and the most is {ThemeLicense.MaxBytes}."];
        // Read as it is, so that a byte order mark is seen.
        return ThemeLicense.Check(File.ReadAllBytes(file)).Why is { } why ? [$"{LicenseFile} {why}."] : [];
    }

    /// <summary>
    /// What Browse needs of <c>theme.json</c> (issue #628), and of <c>scheme.json</c> (issue #675): the index holds it
    /// as text, so it is held to a size well under the app's own limit, and it has to be UTF-8 without a byte order
    /// mark, so that the text and the file are the same.
    /// </summary>
    internal static IEnumerable<string> CheckJsonFile(string file, string name, int maxBytes)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length > maxBytes)
            return [$"{name} is {bytes.Length} bytes, and the most that Browse lists is {maxBytes}."];
        var text = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(bytes);
        return !bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) && Encoding.UTF8.GetBytes(text).AsSpan().SequenceEqual(bytes)
            ? []
            : [$"{name} has to be UTF-8 text without a byte order mark."];
    }

    /// <summary>
    /// The terminal schemes the theme's variants suggest (issue #675) that are neither built in nor in the
    /// repository's <c>schemes/</c>, read from the theme's own file. The app only takes a built-in name or an
    /// installed one, so any other would be ignored on a computer without that scheme. Names are matched as
    /// written: the app ignores case, but a name in the repository is the one that settings store.
    /// </summary>
    private static IEnumerable<string> CheckSuggestedSchemes(string file, IReadOnlySet<string> schemeNames)
    {
        // The loader takes a byte order mark off, and the check for it is made elsewhere.
        var bytes = File.ReadAllBytes(file).AsMemory();
        if (bytes.Span.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        using var document = JsonDocument.Parse(bytes);
        if (!document.RootElement.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Object) yield break;
        foreach (var variant in variants.EnumerateObject())
        {
            if (variant.Value.ValueKind != JsonValueKind.Object
                || !variant.Value.TryGetProperty("suggestedTerminalScheme", out var scheme)
                // Anything else than text is the loader's to report.
                || scheme.ValueKind != JsonValueKind.String || scheme.GetString() is not { } name || schemeNames.Contains(name))
                continue;
            var shown = name.Length > 64 ? name[..64] + "…" : name;
            yield return $"The {variant.Name} variant's suggestedTerminalScheme \"{shown}\" is neither a built-in terminal scheme nor one in the schemes folder.";
        }
    }

    /// <summary>The image files <c>icons.json</c> names, or none if it can't be read.</summary>
    private static IReadOnlyList<string> ReadIcons(string iconsFile)
    {
        try
        {
            using var stream = File.OpenRead(iconsFile);
            return IconSetLoader.ImageNames(DataFile.ReadCapped(stream, IconSetLoader.MaxFileBytes));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>
    /// The files in <c>icons/</c> against the ones <c>icons.json</c> <paramref name="used"/>. The loader has already
    /// refused any it can't use, with the reason; this adds the ones nothing uses, links, folders, and PNG files that
    /// pass the app's header check but don't decode.
    /// </summary>
    private static IEnumerable<string> CheckImages(string themeFolder, IReadOnlyList<string> used)
    {
        var folder = Path.Combine(themeFolder, IconImageReader.Folder.TrimEnd('/'));
        if (!Directory.Exists(folder)) yield break;

        var usedNames = used.Select(name => name[IconImageReader.Folder.Length..]).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in Directory.GetFileSystemEntries(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(entry);
            var shown = IconImageReader.Folder + name;
            if (IsLink(entry))
            {
                yield return $"\"{shown}\" is a link, and links aren't followed.";
            }
            else if (Directory.Exists(entry))
            {
                yield return $"\"{shown}\" is a folder, and images go directly in {IconImageReader.Folder}.";
            }
            else if (!usedNames.Contains(name))
            {
                yield return $"\"{shown}\" isn't used: no icon in {InstalledThemes.IconsFile} names it.";
            }
            else if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && new FileInfo(entry).Length <= IconImageReader.MaxFileBytes
                && PngCheck.WhyNot(File.ReadAllBytes(entry)) is { } why)
            {
                yield return $"\"{shown}\" {why}.";
            }
        }
    }

    internal static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
