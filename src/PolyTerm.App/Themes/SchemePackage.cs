using System.IO.Compression;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Surfaces.Terminal;

namespace PolyTerm.App.Themes;

/// <summary>
/// A terminal colour scheme read from a zip file (issue #676), checked but not installed yet: its <c>scheme.json</c>
/// and the <c>LICENSE.txt</c> beside it, read into memory within the loader's limits. Nothing is extracted, so the
/// names and paths in a zip can't decide where anything is written. As for a theme's zip, the files can be at the top
/// of the zip or in one folder there.
/// </summary>
/// <param name="Scheme">The scheme, or null if it was refused. <see cref="Problems"/> then says why.</param>
/// <param name="SchemeFile">The contents of its <c>scheme.json</c>.</param>
/// <param name="LicenseFile">
/// The contents of its <c>LICENSE.txt</c>, or null if it has none, or it couldn't be used and <see cref="Problems"/>
/// says why. A bad one doesn't cost the scheme.
/// </param>
/// <param name="LicenseText"><paramref name="LicenseFile"/> as text, ready to show.</param>
/// <param name="Problems">What the loader refused or ignored, as sentences to show the user.</param>
internal sealed record SchemePackage(
    TerminalColorScheme? Scheme, ReadOnlyMemory<byte> SchemeFile, ReadOnlyMemory<byte>? LicenseFile, string? LicenseText,
    IReadOnlyList<string> Problems)
{
    /// <summary>For a scheme's zip: its two files come to under 100 KiB, with room for a README or a screenshot.</summary>
    public const int MaxZipBytes = 1024 * 1024;

    /// <summary>
    /// Whether the zip in <paramref name="zip"/> holds a terminal scheme rather than a theme: a <c>scheme.json</c> and
    /// no <c>theme.json</c>, at the top or in a folder there. False for anything that isn't a zip. Never throws.
    /// </summary>
    public static bool IsSchemeZip(byte[] zip)
    {
        try
        {
            using var archive = ThemePackage.OpenZip(zip);
            return archive.Entries.Any(e => IsTopFile(e, InstalledSchemes.SchemeFile))
                && !archive.Entries.Any(e => IsTopFile(e, InstalledThemes.ThemeFile));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Reads the scheme in <paramref name="zip"/>. Never throws.</summary>
    /// <param name="zip">The zip file.</param>
    /// <param name="source">What to call it in messages, such as its file name.</param>
    /// <param name="logger">Also gets every problem.</param>
    public static SchemePackage Read(Stream zip, string source, ILogger logger)
    {
        var problems = new ProblemLogger(logger);
        try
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
            using var archive = ThemePackage.OpenZip(copy.ToArray());
            return Read(archive, source, problems);
        }
        catch (Exception ex)
        {
            return Refused(source, ex.Message, problems);
        }
    }

    private static SchemePackage Read(ZipArchive archive, string source, ProblemLogger problems)
    {
        var found = archive.Entries.Where(e => IsTopFile(e, InstalledSchemes.SchemeFile)).Take(2).ToList();
        var schemeEntry = found switch
        {
            [var only] => only,
            [] => throw new InvalidDataException($"it has no {InstalledSchemes.SchemeFile}, at the top or in a folder there"),
            _ => throw new InvalidDataException($"it has more than one {InstalledSchemes.SchemeFile}, and a zip can only hold one scheme"),
        };
        var folder = schemeEntry.FullName[..^InstalledSchemes.SchemeFile.Length];

        var schemeFile = ThemePackage.Read(schemeEntry, TerminalSchemeLoader.MaxFileBytes);
        var scheme = TerminalSchemeLoader.Load(new MemoryStream(schemeFile.ToArray(), writable: false), source, problems);
        if (scheme is null) return new SchemePackage(null, schemeFile, null, null, problems.Problems);
        if (InstalledThemes.WhyNotAFolderId(scheme.Id!) is { } reason)
            return Refused(source, $"its ID is \"{scheme.Id}\", and {reason}", problems);
        if (TerminalColorScheme.Exists(scheme.Name))
            return Refused(source, $"a built-in scheme is called \"{scheme.Name}\"", problems);

        ReadOnlyMemory<byte>? licenseFile = null;
        string? licenseText = null;
        var licenseEntry = archive.Entries.FirstOrDefault(e => e.FullName == folder + ThemeLicense.FileName);
        if (licenseEntry is not null)
        {
            string why;
            try
            {
                var contents = ThemePackage.Read(licenseEntry, ThemeLicense.MaxBytes);
                var (text, problem) = ThemeLicense.Check(contents.Span);
                if (text is not null) (licenseFile, licenseText) = (contents, text);
                why = $"{ThemeLicense.FileName} {problem}";
            }
            catch (InvalidDataException ex)
            {
                why = ex.Message;
            }
            if (licenseText is null) problems.LogWarning("Terminal scheme {Source}: {Reason}, so it has no licence text.", source, why);
        }
        return new SchemePackage(scheme, schemeFile, licenseFile, licenseText, problems.Problems);
    }

    private static bool IsTopFile(ZipArchiveEntry entry, string name) =>
        entry.FullName.Split('/', '\\') is [var only] && only == name || entry.FullName.Split('/', '\\') is [_, var inFolder] && inFolder == name;

    private static SchemePackage Refused(string source, string reason, ProblemLogger problems)
    {
        problems.LogWarning("Terminal scheme {Source} was rejected: {Reason}", source, reason);
        return new SchemePackage(null, default, null, null, problems.Problems);
    }
}
