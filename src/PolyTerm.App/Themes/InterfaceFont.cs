using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// The UI's own font (issue #528): what the theme asks for, unless the user has chosen a font or size of their own
/// (View → Theme → Interface Font…). It is set through the two resources Fluent's controls take their font and
/// size from, so open windows follow a change at once. Text with a size of its own keeps that size, and icons keep
/// <see cref="IconPresenter.GlyphFontFamily"/>. While the font is Inter at 14, the default, the resources are left
/// as Fluent has them, so the default look doesn't change. UI thread only.
/// </summary>
internal sealed class InterfaceFont
{
    /// <summary>The smallest size a theme or the user can choose, so that dialogs' text stays readable.</summary>
    public const double MinSize = 11;

    /// <summary>The largest size a theme or the user can choose, so that the toolbars (#478) and 28 px boxes (#481) still fit.</summary>
    public const double MaxSize = 16;

    /// <summary>Fluent's size for normal text, used while neither the theme nor the user sets one.</summary>
    public const double DefaultSize = 14;

    /// <summary>The app's own font, bundled with it, used while neither the theme nor the user sets one.</summary>
    public const string DefaultFamily = "Inter";

    /// <summary>Fluent's resource for its controls' font family.</summary>
    internal const string FamilyKey = "ContentControlThemeFontFamily";

    /// <summary>Fluent's resource for its controls' font size.</summary>
    internal const string SizeKey = "ControlContentThemeFontSize";

    private readonly Application _app;
    private readonly Func<string, bool> _isInstalled;
    private readonly ILogger _logger;
    private readonly Func<IEnumerable<TopLevel>> _openWindows;

    /// <param name="app">The application whose font is set.</param>
    /// <param name="isInstalled">Whether a font family is installed; null to ask Avalonia's font manager.</param>
    /// <param name="logger">Gets the font in use, and why a font couldn't be used.</param>
    /// <param name="openWindows">The windows to lay out again after a change; null for the app's open windows.</param>
    public InterfaceFont(Application app, Func<string, bool>? isInstalled = null, ILogger? logger = null,
        Func<IEnumerable<TopLevel>>? openWindows = null)
    {
        _app = app;
        _isInstalled = isInstalled ?? IsInstalled;
        _logger = logger ?? NullLogger.Instance;
        _openWindows = openWindows ?? OpenWindows;
    }

    /// <summary>The family in use: <see cref="DefaultFamily"/> or an installed font's name.</summary>
    public string Family { get; private set; } = DefaultFamily;

    /// <summary>The size of normal text in use.</summary>
    public double Size { get; private set; } = DefaultSize;

    /// <summary>
    /// Whether <paramref name="name"/> can only mean one installed font. A comma would make it a list of fonts,
    /// and <c>#</c>, <c>:</c>, <c>/</c> and <c>\</c> could make it a font file or resource to load.
    /// </summary>
    public static bool IsUsableFamilyName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Length <= IconSetLoader.MaxNameLength
        && name.IndexOfAny([',', '#', ':', '/', '\\']) < 0
        && !name.EnumerateRunes().Any(rune => Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    /// <summary>Whether <paramref name="size"/> is one a theme or the user may choose.</summary>
    public static bool IsUsableSize(double? size) => size is >= MinSize and <= MaxSize;

    /// <summary>
    /// Sets the font: the user's family and size where they have chosen one, the theme's where it sets one, and
    /// the default for the rest. A family that isn't installed, or a size out of range, falls back with a log line.
    /// </summary>
    /// <param name="theme">The theme in use's font, or null.</param>
    /// <param name="userFamily">The user's own family, or null for the theme's.</param>
    /// <param name="userSize">The user's own size, or null for the theme's.</param>
    public void Apply(ThemeFont? theme, string? userFamily, double? userSize)
    {
        var family = Usable(userFamily, "your choice") ?? Usable(theme?.Family, "the theme's") ?? DefaultFamily;
        var size = IsUsableSize(userSize) ? userSize!.Value
            : IsUsableSize(theme?.Size) ? theme!.Size!.Value
            : DefaultSize;

        if (family == DefaultFamily)
            _app.Resources.Remove(FamilyKey);
        else
            _app.Resources[FamilyKey] = FontFamilyFor(family);

        if (size == DefaultSize)
            _app.Resources.Remove(SizeKey);
        else
            _app.Resources[SizeKey] = size;

        if (family != Family || size != Size)
        {
            _logger.LogInformation("Interface font {Family} at {Size} in use.", family, size);
            // Once the new font has reached every control.
            Dispatcher.UIThread.Post(() => Remeasure(_openWindows()), DispatcherPriority.Loaded);
        }
        Family = family;
        Size = size;
    }

    /// <summary>
    /// Lays out everything in <paramref name="windows"/> again. Some controls keep the size they measured in the old
    /// font, such as a tab's header: on the Linux test VM, Manage Themes' "Installed" was cut short after a switch to
    /// a wider font, and was whole in a window opened afterwards.
    /// </summary>
    internal static void Remeasure(IEnumerable<TopLevel> windows)
    {
        foreach (var window in windows)
        {
            foreach (var layoutable in window.GetVisualDescendants().OfType<Layoutable>())
                layoutable.InvalidateMeasure();
            window.InvalidateMeasure();
        }
    }

    private IEnumerable<TopLevel> OpenWindows() =>
        (_app.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows ?? [];

    /// <summary>
    /// The font family text is drawn in for <paramref name="family"/>: Fluent's own for the default, and otherwise
    /// the font, then the colour emoji font, then the system's default. The emoji font comes before the system's
    /// default so that emoji in labels stay in colour whatever fonts Avalonia has already loaded (issue #514).
    /// </summary>
    public static FontFamily FontFamilyFor(string family) =>
        family == DefaultFamily
            ? FontFamily.Parse("fonts:Inter#Inter, $Default")
            : new FontFamily($"{family}, {IconPresenter.EmojiFontName}, $Default");

    /// <summary>The installed font <paramref name="name"/> names, or null for none or one that can't be used.</summary>
    private string? Usable(string? name, string whose)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        if (name.Equals(DefaultFamily, StringComparison.OrdinalIgnoreCase)) return DefaultFamily;
        if (IsUsableFamilyName(name) && _isInstalled(name)) return name;
        _logger.LogWarning("Interface font \"{Family}\" ({Whose}) isn't installed, so it isn't used.", name, whose);
        return null;
    }

    /// <summary>The installed font families, sorted by name, for the user to choose from.</summary>
    public static IReadOnlyList<string> Installed() =>
        [.. FontManager.Current.SystemFonts.Select(f => f.Name)
            .Where(IsUsableFamilyName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Whether <paramref name="family"/> is an installed font, by Avalonia's font manager.</summary>
    internal static bool IsInstalled(string family) =>
        FontManager.Current.SystemFonts.Any(f => f.Name.Equals(family, StringComparison.OrdinalIgnoreCase));
}
