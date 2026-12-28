using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PolyTerm.App.Icons;

/// <summary>
/// The icon sets in use (issue #450): the built-in ones, and which one icons are drawn from now. The user
/// doesn't pick a set: a theme does (<see cref="Use"/>). UI thread only.
/// </summary>
internal static class IconLibrary
{
    /// <summary>
    /// The set used unless another is chosen, and where an icon missing from the chosen one comes from.
    /// Classic keeps the look users know: it stays the default for a new install until that is decided
    /// otherwise.
    /// </summary>
    public const string DefaultSetId = "classic";

    private static readonly Uri s_builtInFolder = new("avares://PolyTerm/Assets/IconSets/");
    private static ILogger s_logger = NullLogger.Instance;
    private static IReadOnlyDictionary<string, IconSet>? s_builtIn;
    private static IconSet? s_chosen;

    /// <summary>Raised when <see cref="Current"/> changes, so every icon on screen redraws.</summary>
    public static event EventHandler? Changed;

    /// <summary>The built-in sets by ID.</summary>
    public static IReadOnlyDictionary<string, IconSet> BuiltIn => s_builtIn ??= LoadBuiltIn();

    /// <summary>The set icons are drawn from now, or null in the unlikely case that not even the default one loaded.</summary>
    public static IconSet? Current => s_chosen ?? BuiltIn.GetValueOrDefault(DefaultSetId);

    /// <summary>Where problems with the sets in use are logged.</summary>
    public static ILogger Logger => s_logger;

    /// <summary>Sets where problems with the built-in sets are logged. Call before they are first used.</summary>
    public static void Initialise(ILogger logger) => s_logger = logger;

    /// <summary>
    /// Draws icons from <paramref name="set"/> from now on, or from the default set if it is null. A set with SVG files
    /// (issue #602) has them read now, the first time it is used, so only the theme in use is parsed. If one can't be
    /// drawn the set is rejected: that is logged, with the file and the element, and the default set is used.
    /// </summary>
    public static void Use(IconSet? set)
    {
        if (set is null && s_chosen is null) return;
        Dispatcher.UIThread.VerifyAccess();
        if (set?.ReadSvgs() is { } why)
        {
            s_logger.LogWarning("Icon set {Set} can't be used, so the {Default} icons are used instead: {Reason}",
                set.Id, DefaultSetId, why);
            set = null;
        }
        if (ReferenceEquals(s_chosen, set)) return;
        s_chosen = set;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>The icon from the current set, else from the default set, else null (the caller shows its fallback glyph).</summary>
    public static IconDefinition? Resolve(string? iconId)
    {
        if (string.IsNullOrEmpty(iconId)) return null;
        if (Current?.Icons.TryGetValue(iconId, out var icon) == true) return icon;
        return BuiltIn.GetValueOrDefault(DefaultSetId)?.Icons.GetValueOrDefault(iconId);
    }

    /// <summary>
    /// Reads the built-in sets on the UI thread: their parsed <see cref="Avalonia.Media.StreamGeometry"/> paths belong
    /// to the thread that parses them, so loading on another thread would break every later draw (issue #806).
    /// </summary>
    internal static Dictionary<string, IconSet> LoadBuiltIn()
    {
        Dispatcher.UIThread.VerifyAccess();
        var sets = new Dictionary<string, IconSet>(StringComparer.Ordinal);
        foreach (var uri in AssetLoader.GetAssets(s_builtInFolder, null))
        {
            if (!uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = AssetLoader.Open(uri);
            if (IconSetLoader.Load(stream, uri.AbsolutePath, s_logger) is { } set)
                sets[set.Id] = set;
        }
        return sets;
    }
}
