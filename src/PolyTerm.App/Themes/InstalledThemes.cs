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
                IconLibrary.BuiltIn, baseColors, logger);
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
