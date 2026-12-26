using PolyTerm.Engine;

namespace PolyTerm.App;

/// <summary>Where the app keeps its settings, macros, themes and connection database.</summary>
internal static class AppPaths
{
    /// <summary>
    /// The data folder, which the command line shares (see <see cref="DataFolder"/>, including <c>POLYTERM_DATA_DIR</c>).
    /// Creates it if it doesn't exist.
    /// </summary>
    /// <exception cref="DataFolderException">It can't be created. The app checks this once, before anything else at start-up.</exception>
    public static string ConfigDirectory => DataFolder.Open();
}
