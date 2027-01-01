using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>What <see cref="InstalledThemes"/> and <see cref="InstalledSchemes"/> do alike with the files in one item's folder.</summary>
internal static class InstalledFiles
{
    public static bool IsLink(string path) => new DirectoryInfo(path) is { Exists: true, LinkTarget: not null };

    public static bool IsLinkOrReparsePoint(FileSystemInfo info) =>
        info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    public static bool IsPlainFile(string path) => new FileInfo(path) is { Exists: true } info && !IsLinkOrReparsePoint(info);

    /// <summary>
    /// Writes <paramref name="files"/> in the order given, each in place of any that is there. Every file is written
    /// beside its place first, and only when all of them are written does one go into place, so a write that fails
    /// (a full disk, a file that is locked) leaves the old files as they were. Throws if they can't be written.
    /// </summary>
    public static void WriteAll(IEnumerable<(string Path, ReadOnlyMemory<byte> Contents)> files)
    {
        var staged = new List<(string Temporary, string Target)>();
        var finished = 0;
        try
        {
            foreach (var (path, contents) in files) staged.Add((Stage(path, contents), path));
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
    }

    /// <summary>Whether the file at <paramref name="path"/> is there with the size and SHA-256 that <paramref name="file"/> gives.</summary>
    public static bool IsSame(string path, IndexFile file)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != file.Size) return false;
        using var stream = info.OpenRead();
        return ThemeIndex.Hash(DataFile.ReadCapped(stream, (int)Math.Min(file.Size, int.MaxValue)).Span) == file.Sha256;
    }

    /// <summary>Whether <paramref name="folder"/> has a <c>LICENSE.txt</c>, which may still be one that can't be shown. Never throws.</summary>
    public static bool HasLicense(string folder) => File.Exists(Path.Combine(folder, ThemeLicense.FileName));

    /// <summary>
    /// The licence text in <paramref name="folder"/>. <c>Problem</c> says why there is no <c>Text</c> when there is a
    /// file that can't be shown, and both are null if there is no file. A link isn't followed. Never throws.
    /// </summary>
    /// <param name="folder">The item's folder.</param>
    /// <param name="what">What to call the item in the log, such as "Installed theme".</param>
    /// <param name="logger">Gets the reason if the file can't be read.</param>
    public static (string? Text, string? Problem) ReadLicense(string folder, string what, ILogger logger)
    {
        if (!HasLicense(folder)) return (null, null);
        try
        {
            var file = new FileInfo(Path.Combine(folder, ThemeLicense.FileName));
            if (IsLinkOrReparsePoint(file) || IsLinkOrReparsePoint(new DirectoryInfo(folder)))
                return (null, $"{ThemeLicense.FileName} is, or is in, a link, and links aren't followed");
            using var stream = file.OpenRead();
            var (text, why) = ThemeLicense.Check(DataFile.ReadCapped(stream, ThemeLicense.MaxBytes).Span);
            return (text, why is null ? null : $"{ThemeLicense.FileName} {why}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            logger.LogWarning("{What} {Source}: its licence couldn't be read: {Reason}", what, Path.GetFileName(folder), ex.Message);
            return (null, $"{ThemeLicense.FileName} can't be read: {ex.Message}");
        }
    }

    /// <summary>Writes <paramref name="contents"/> beside <paramref name="path"/> and returns where.</summary>
    private static string Stage(string path, ReadOnlyMemory<byte> contents)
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

    private static void TryDelete(string file)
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
}
