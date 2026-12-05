using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// Applies themes to the running app (issue #452). A theme variant that changes colours becomes a custom
/// <see cref="ThemeVariant"/> that inherits Dark or Light, with its colours and icon colours in that
/// variant's theme dictionary, so everything bound with <c>DynamicResource</c> follows a switch by itself.
/// The user's Dark, Light or System Default choice picks between a theme's two variants. UI thread only.
/// </summary>
internal sealed class ThemeManager
{
    /// <summary>The saved appearance values: <see cref="AppSettings.ThemeVariant"/>. Anything else counts as system.</summary>
    public const string Dark = "Dark";
    public const string Light = "Light";
    public const string FollowSystem = "Default";

    /// <summary>The Fluent resource behind a ListBox's background.</summary>
    private const string ListBackgroundKey = "SystemControlBackgroundChromeMediumLowBrush";

    // Fluent looks these up from inside its own resources, which a theme dictionary of the app's doesn't
    // reach: an accent only takes effect as a plain application resource, so it is set and removed on each
    // switch. The darker and lighter shades are what its controls use under the pointer and while pressed.
    private static readonly (string Key, double TowardsWhite)[] s_accentKeys =
    [
        ("SystemAccentColor", 0),
        ("SystemAccentColorDark1", -0.25), ("SystemAccentColorDark2", -0.45), ("SystemAccentColorDark3", -0.65),
        ("SystemAccentColorLight1", 0.2), ("SystemAccentColorLight2", 0.4), ("SystemAccentColorLight3", 0.6),
    ];

    private readonly Application _app;
    private readonly Func<bool> _systemIsDark;
    private readonly ILogger _logger;
    private readonly Dictionary<(string Id, bool Dark), ThemeVariant> _variants = [];
    private readonly Dictionary<(string Id, bool Dark), ColorPaletteResources> _palettes = [];
    private readonly Dictionary<string, FluentTheme> _fluents = [];
    private readonly ThemeDefinition _default;

    // Fluent works out its controls' colours when it is first asked for them, and doesn't redo that when its
    // base palette changes. So each theme with colours of its own gets a Fluent of its own, with the palette
    // set before it is used, and the app's Fluent is swapped on each switch. The stock one is kept for the
    // themes that leave Fluent's colours alone, so those look as they always did.
    private readonly FluentTheme? _stockFluent;
    private FluentTheme? _activeFluent;

    /// <summary>The themes there are to choose from, in menu order.</summary>
    public IReadOnlyList<ThemeDefinition> Themes { get; }

    /// <summary>The theme in use.</summary>
    public ThemeDefinition Current { get; private set; }

    /// <summary>The user's choice: <see cref="Dark"/>, <see cref="Light"/> or <see cref="FollowSystem"/>.</summary>
    public string Appearance { get; private set; } = FollowSystem;

    /// <summary>
    /// The terminal colour scheme the variant on show suggests (issue #456), or null if it names none. It is for
    /// terminals that have no scheme chosen; the loader has already checked that the name is a built-in scheme.
    /// </summary>
    public string? SuggestedTerminalScheme
    {
        get
        {
            var dark = Current.HasBothVariants
                ? Appearance switch { Dark => true, Light => false, _ => _systemIsDark() }
                : Current.Dark is not null;
            return (dark ? Current.Dark : Current.Light)?.SuggestedTerminalScheme;
        }
    }

    /// <summary>Raised after <see cref="Apply"/>, so menus can show what is chosen.</summary>
    public event EventHandler? Changed;

    /// <param name="app">The application to theme.</param>
    /// <param name="themes">The themes to offer. IDs are unique.</param>
    /// <param name="systemIsDark">Whether the system is set to Dark now.</param>
    /// <param name="logger">Where each switch is logged, or null not to log.</param>
    public ThemeManager(Application app, IReadOnlyList<ThemeDefinition> themes, Func<bool> systemIsDark, ILogger? logger = null)
    {
        _app = app;
        _systemIsDark = systemIsDark;
        _logger = logger ?? NullLogger.Instance;
        Themes = themes;
        // Only if the built-in default couldn't be loaded: plain Dark and Light with the default icons.
        _default = themes.FirstOrDefault(t => t.Id == BuiltInThemes.DefaultId)
            ?? new ThemeDefinition(BuiltInThemes.DefaultId, "PolyTerm", null,
                ThemeVariantDefinition.Unchanged, ThemeVariantDefinition.Unchanged);
        Current = _default;
        _stockFluent = _activeFluent = app.Styles.OfType<FluentTheme>().FirstOrDefault();

        foreach (var theme in themes)
        {
            Register(theme, theme.Dark, dark: true);
            Register(theme, theme.Light, dark: false);
        }
    }

    /// <summary>The theme with this ID, or the default one if there is none.</summary>
    public ThemeDefinition Find(string? themeId) => Themes.FirstOrDefault(t => t.Id == themeId) ?? _default;

    /// <summary>
    /// Switches to a theme. A theme with both variants shows the one <paramref name="appearance"/> asks for;
    /// a theme with one shows that one, whatever the choice is.
    /// </summary>
    public void Apply(string? themeId, string? appearance)
    {
        Current = Find(themeId);
        Appearance = appearance is Dark or Light ? appearance : FollowSystem;
        Show();
        // At Information, so a report of the wrong look can be matched to the theme in use (issue #514).
        _logger.LogInformation("Theme {Theme} ({Appearance}) in use, with the {IconSet} icon set.",
            Current.Id, Appearance, IconLibrary.Current?.Id ?? "(none)");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Call when the system's Dark or Light setting may have changed.</summary>
    public void SystemColoursChanged()
    {
        if (Appearance == FollowSystem && Current.HasBothVariants) Show();
    }

    private void Show()
    {
        IconLibrary.Use(Current.Icons);
        UseFluentOf(Current);

        bool? dark = Current switch
        {
            { HasBothVariants: false } => Current.Dark is not null,
            _ => Appearance switch { Dark => true, Light => false, _ => null },
        };
        if (dark is null)
        {
            // With neither variant changing anything, Avalonia can follow the system by itself.
            if (!Current.Dark!.ChangesColours && !Current.Light!.ChangesColours)
            {
                SetAccent(null);
                _app.RequestedThemeVariant = ThemeVariant.Default;
                return;
            }
            dark = _systemIsDark();
        }

        var variant = dark.Value ? Current.Dark! : Current.Light!;
        SetAccent(variant.Overrides.TryGetValue(ThemeBase.Accent, out var accent) ? accent : null);
        _app.RequestedThemeVariant = _variants.GetValueOrDefault((Current.Id, dark.Value))
            ?? (dark.Value ? ThemeVariant.Dark : ThemeVariant.Light);
    }

    private void Register(ThemeDefinition theme, ThemeVariantDefinition? definition, bool dark)
    {
        if (definition?.ChangesColours != true) return;

        var dictionary = new ResourceDictionary();
        foreach (var (name, color) in definition.Overrides)
        {
            if (name == ThemeBase.Accent) continue;
            dictionary[ThemeBase.FluentNames.GetValueOrDefault(name) ?? name] = new SolidColorBrush(color);
        }
        // A list's background is a Fluent grey of its own, which would sit oddly in the theme's panels, such
        // as the SFTP browser's.
        if (definition.Overrides.TryGetValue(ThemeBase.PanelBackground, out var panel))
            dictionary[ListBackgroundKey] = new SolidColorBrush(panel);
        foreach (var (iconId, color) in definition.IconColors)
            dictionary[IconPresenter.OwnColourKey(iconId)] = new SolidColorBrush(color);

        var variant = new ThemeVariant($"PolyTerm.{theme.Id}.{(dark ? Dark : Light)}",
            dark ? ThemeVariant.Dark : ThemeVariant.Light);
        _app.Resources.ThemeDictionaries[variant] = dictionary;
        _variants[(theme.Id, dark)] = variant;

        if (FluentPalette.For(definition.Overrides) is { } palette) _palettes[(theme.Id, dark)] = palette;
    }

    /// <summary>Puts in the app the Fluent that goes with <paramref name="theme"/>: the stock one, or one with its palette.</summary>
    private void UseFluentOf(ThemeDefinition theme)
    {
        if (_stockFluent is null || _activeFluent is null) return;

        var wanted = _stockFluent;
        if (_palettes.ContainsKey((theme.Id, true)) || _palettes.ContainsKey((theme.Id, false)))
        {
            if (!_fluents.TryGetValue(theme.Id, out wanted))
            {
                wanted = new FluentTheme();
                foreach (var dark in new[] { true, false })
                {
                    if (_palettes.TryGetValue((theme.Id, dark), out var palette))
                        wanted.Palettes[dark ? ThemeVariant.Dark : ThemeVariant.Light] = palette;
                }
                _fluents[theme.Id] = wanted;
            }
        }
        if (wanted == _activeFluent) return;

        var index = _app.Styles.IndexOf(_activeFluent);
        if (index < 0) return;
        _app.Styles[index] = wanted;
        _activeFluent = wanted;
    }

    private void SetAccent(Color? accent)
    {
        foreach (var (key, towardsWhite) in s_accentKeys)
        {
            if (accent is { } color) _app.Resources[key] = Shade(color, towardsWhite);
            else _app.Resources.Remove(key);
        }
    }

    /// <summary><paramref name="color"/> mixed with white, or with black for a negative amount.</summary>
    private static Color Shade(Color color, double towardsWhite)
    {
        var target = towardsWhite > 0 ? 255.0 : 0.0;
        var amount = Math.Abs(towardsWhite);
        byte Mix(byte value) => (byte)Math.Round(value + (target - value) * amount);
        return new Color(color.A, Mix(color.R), Mix(color.G), Mix(color.B));
    }
}
