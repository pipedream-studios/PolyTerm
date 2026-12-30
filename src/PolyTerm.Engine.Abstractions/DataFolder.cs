namespace PolyTerm.Engine;

/// <summary>
/// The folder PolyTerm keeps its data in: <c>%APPDATA%\PolyTerm</c> on Windows,
/// <c>~/Library/Application Support/PolyTerm</c> on macOS and <c>~/.config/PolyTerm</c> elsewhere. The app, the
/// command line and <c>polyterm-mcp</c> share it.
/// </summary>
public static class DataFolder
{
    /// <summary>
    /// When set, the data folder is this one instead, exactly as given. Tests use it to stay out of the user's own
    /// data. There is no UI to set it.
    /// </summary>
    public const string OverrideVariable = "POLYTERM_DATA_DIR";

    /// <summary>Gives the data folder's path, creating the folder if it doesn't exist.</summary>
    /// <exception cref="DataFolderException">There's nowhere to put it, or it can't be created.</exception>
    public static string Open() =>
        Create(Locate(), Override() is not null
            ? $"Check the folder that {OverrideVariable} names."
            : "Check that your home folder exists and that you can write to it.");

    /// <summary>Gives the data folder's path, whether or not the folder exists.</summary>
    /// <exception cref="DataFolderException">There's nowhere to put it.</exception>
    public static string Locate() => Override() ?? DefaultPath();

    private static string? Override() =>
        Environment.GetEnvironmentVariable(OverrideVariable) is { Length: > 0 } folder ? folder : null;

    /// <summary>The user's home folder as a full path, whether or not it exists.</summary>
    /// <exception cref="DataFolderException">The system gives no full path for it.</exception>
    public static string HomeFolder() => FullPath(Environment.SpecialFolder.UserProfile);

    private static string DefaultPath() =>
        OperatingSystem.IsWindows() ? Path.Combine(FullPath(Environment.SpecialFolder.ApplicationData), "PolyTerm")
        : OperatingSystem.IsMacOS() ? Path.Combine(HomeFolder(), "Library", "Application Support", "PolyTerm")
        : Path.Combine(HomeFolder(), ".config", "PolyTerm");

    // DoNotVerify: otherwise a folder that doesn't exist comes back empty, and the data would go in whatever folder
    // PolyTerm was started from (issue #751).
    private static string FullPath(Environment.SpecialFolder folder) =>
        RequireFullPath(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify));

    /// <summary>Refuses an empty path, and a relative one, which <c>HOME</c> can hold.</summary>
    internal static string RequireFullPath(string path) =>
        Path.IsPathFullyQualified(path)
            ? path
            : throw new DataFolderException(
                "PolyTerm can't find your home folder, so it has nowhere to keep its data."
                + (OperatingSystem.IsWindows() ? "" : " Check that HOME is set to a full path."));

    private static string Create(string path, string advice)
    {
        try
        {
            Directory.CreateDirectory(path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DataFolderException($"PolyTerm can't create its data folder, {path}. {advice} ({ex.Message})", ex);
        }
    }
}

/// <summary>PolyTerm has nowhere to keep its data. The message is written for the user.</summary>
public sealed class DataFolderException(string message, Exception? inner = null) : Exception(message, inner);
