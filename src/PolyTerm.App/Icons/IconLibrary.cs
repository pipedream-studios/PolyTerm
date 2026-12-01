using Avalonia.Platform;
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

    /// <summary>Environment variable that picks a built-in set by ID, for trying one out. It has no setting or menu.</summary>
    public const string SetVariable = "POLYTERM_ICON_SET";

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

    /// <summary>Sets where problems are logged, and applies <see cref="SetVariable"/>'s value if it has one.</summary>
    public static void Initialise(ILogger logger, string? requestedSetId)
    {
        s_logger = logger;
        if (string.IsNullOrWhiteSpace(requestedSetId)) return;
        if (BuiltIn.TryGetValue(requestedSetId, out var set))
            Use(set);
        else
            logger.LogWarning("{Variable} names the icon set {Id}, which there is none of. Using {Default}.",
                SetVariable, requestedSetId, DefaultSetId);
    }

    /// <summary>Draws icons from <paramref name="set"/> from now on, or from the default set if it is null.</summary>
    public static void Use(IconSet? set)
    {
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

    private static Dictionary<string, IconSet> LoadBuiltIn()
    {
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
