using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace PolyTerm.App.Themes;

/// <summary>
/// The colours a theme variant is laid over: the <c>PolyTerm.…</c> tokens (Themes/Tokens.axaml) and Fluent's,
/// for Dark and Light. They are read from the running app, so they aren't written down a second time here.
/// </summary>
internal sealed class ThemeBase(Func<string, bool, Color?> lookup)
{
    private const string TokenPrefix = "PolyTerm.";

    /// <summary>The Fluent accent. Unlike every other colour, it has to be set outside the theme dictionaries.</summary>
    public const string Accent = "Fluent.Accent";

    public const string WindowBackground = "Fluent.WindowBackground";
    public const string PanelBackground = "Fluent.PanelBackground";
    public const string ChromeBackground = "Fluent.ChromeBackground";
    public const string Divider = "Fluent.Divider";
    public const string TextMuted = "Fluent.TextMuted";

    /// <summary>The Fluent resource behind the text colour. A theme can't set it.</summary>
    private const string PrimaryTextKey = "SystemControlForegroundBaseHighBrush";

    /// <summary>
    /// The Fluent colours a theme may set, by the name a theme file uses, with the resource each one stands
    /// for. Deliberately short, and part of the theme format.
    /// </summary>
    public static IReadOnlyDictionary<string, string> FluentNames { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Accent]             = "SystemAccentColor",
        [WindowBackground]   = "SystemRegionBrush",
        [PanelBackground]    = "SystemControlBackgroundAltHighBrush",
        [ChromeBackground]   = "SystemControlBackgroundChromeMediumBrush",
        [Divider]            = "SystemControlBackgroundBaseMediumBrush",
        [TextMuted]          = "SystemControlForegroundBaseMediumBrush",
    };

    /// <summary>The base colours of <paramref name="app"/>'s Dark and Light.</summary>
    public static ThemeBase FromApplication(Application app) => new((key, dark) =>
        app.TryGetResource(key, dark ? ThemeVariant.Dark : ThemeVariant.Light, out var value) ? ColorOf(value) : null);

    /// <summary>Whether a theme file may set <paramref name="name"/>.</summary>
    public bool IsColourName(string name) =>
        FluentNames.ContainsKey(name)
        || (name.StartsWith(TokenPrefix, StringComparison.Ordinal) && lookup(name, true) is not null);

    /// <summary>The base colour behind <paramref name="name"/>, a name a theme file uses, or null if there is none.</summary>
    public Color? Get(string name, bool dark) =>
        lookup(FluentNames.TryGetValue(name, out var key) ? key : name, dark);

    /// <summary>
    /// The window's background. Fluent always has one; the fallback only keeps the contrast checks meaningful
    /// where there is no Fluent theme, as in some tests.
    /// </summary>
    public Color Window(bool dark) => Get(WindowBackground, dark) ?? Grey(dark ? (byte)0 : (byte)255);

    /// <summary>The normal text colour: white on Dark, black on Light.</summary>
    public Color PrimaryText(bool dark) => lookup(PrimaryTextKey, dark) ?? Grey(dark ? (byte)255 : (byte)0);

    private static Color Grey(byte value) => new(255, value, value, value);

    private static Color? ColorOf(object? resource) => resource switch
    {
        Color color             => color,
        // A brush's opacity counts as much as its colour's own.
        ISolidColorBrush brush  => new Color((byte)Math.Round(brush.Color.A * brush.Opacity), brush.Color.R, brush.Color.G, brush.Color.B),
        _                       => null,
    };
}
