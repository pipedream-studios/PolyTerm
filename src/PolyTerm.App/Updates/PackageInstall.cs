using System.IO;

namespace PolyTerm.App.Updates;

/// <summary>
/// A PolyTerm whose files belong to a package manager (issue #686). It mustn't replace them, and it doesn't check for
/// updates by itself, because a package comes out later than the release it's made from. See docs/packaging.md.
/// </summary>
/// <param name="Manager">What to call the package manager, such as <c>AUR</c>. Null when it isn't known.</param>
internal sealed record PackageInstall(string? Manager)
{
    /// <summary>The file a package puts beside the PolyTerm binary. It may hold the package manager's name.</summary>
    public const string MarkerFileName = "package-managed";

    // Long enough for any real name, and short enough to show.
    private const int MaxNameLength = 40;

    /// <summary>What to tell the user in place of offering to update.</summary>
    public string Advice => Manager is null
        ? "PolyTerm was installed by a package manager. Use that to update it."
        : $"PolyTerm was installed by a package manager ({Manager}). Use that to update it.";

    /// <summary>The package this PolyTerm is from, or null when it isn't from one.</summary>
    /// <param name="directory">The folder the PolyTerm binary is in.</param>
    /// <param name="flatpakId">The <c>FLATPAK_ID</c> variable, which Flatpak sets.</param>
    /// <param name="snap">The <c>SNAP</c> variable, which Snap sets to the snap's own folder.</param>
    public static PackageInstall? Detect(string directory, string? flatpakId, string? snap)
    {
        var marker = Path.Combine(directory, MarkerFileName);
        // Whatever is there counts, even if it can't be read.
        if (Path.Exists(marker)) return new PackageInstall(ReadName(marker));
        if (!string.IsNullOrEmpty(flatpakId)) return new PackageInstall("Flatpak");
        // Programs started from a snap, such as an editor's terminal, get its SNAP too, so PolyTerm has to be inside it.
        if (!string.IsNullOrEmpty(snap) && IsInside(directory, snap)) return new PackageInstall("Snap");
        return null;
    }

    private static bool IsInside(string directory, string parent) =>
        directory.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    /// <summary>The marker's first line, or null if that isn't a usable name.</summary>
    private static string? ReadName(string marker)
    {
        try
        {
            using var reader = new StreamReader(marker);
            var buffer = new char[256];
            var text = new string(buffer, 0, reader.ReadBlock(buffer));
            var name = text.Split('\n')[0].Trim();
            // U+FFFD is what bytes that aren't UTF-8 are read as.
            return name.Length is 0 or > MaxNameLength || name.Any(c => char.IsControl(c) || c == '\uFFFD') ? null : name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
