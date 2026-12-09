using Avalonia.Controls;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// View → Theme (issue #452): the built-in themes, any installed ones, then the Dark, Light or System Default
/// choice, each ticked to show what is in use. Built in code because the list comes from the themes there are,
/// and built again when those change (issue #561). It also gives the command palette its entries for the themes.
/// </summary>
internal sealed class ThemeMenu
{
    private readonly MenuItem _menu;
    private readonly ThemeManager _themes;
    private readonly Action<string> _chooseTheme;
    private readonly Action<string> _chooseAppearance;
    private readonly Action? _manageThemes;
    private readonly Action? _interfaceFont;
    private readonly List<(string Id, MenuItem Item)> _themeItems = [];
    private readonly List<(string Appearance, MenuItem Item)> _appearanceItems = [];

    /// <summary>
    /// Fills <paramref name="menu"/>. It must be filled before the macOS menu bar mirrors it, because the
    /// mirror only follows the items of a menu that had some to begin with. Manage Themes… is only offered if
    /// <paramref name="manageThemes"/>, which opens it, is given, and Interface Font… (issue #528) likewise.
    /// </summary>
    public ThemeMenu(MenuItem menu, ThemeManager themes, Action<string> chooseTheme, Action<string> chooseAppearance,
        Action? manageThemes = null, Action? interfaceFont = null)
    {
        _manageThemes = manageThemes;
        _interfaceFont = interfaceFont;
        _menu = menu;
        _themes = themes;
        _chooseTheme = chooseTheme;
        _chooseAppearance = chooseAppearance;
        Fill();
        themes.ThemesChanged += OnThemesChanged;
    }

    /// <summary>Stops following <see cref="ThemeManager.ThemesChanged"/> when the menu bar is rebuilt.</summary>
    public void Detach() => _themes.ThemesChanged -= OnThemesChanged;

    private void OnThemesChanged(object? sender, EventArgs e) => Fill();

    private void Fill()
    {
        _menu.Items.Clear();
        _themeItems.Clear();
        _appearanceItems.Clear();

        var inBuiltIn = true;
        foreach (var theme in _themes.Themes)
        {
            if (inBuiltIn && !BuiltInThemes.Ids.Contains(theme.Id))
            {
                inBuiltIn = false;
                _menu.Items.Add(new Separator());
            }
            // An underscore in a name is doubled so that it isn't taken for an access key.
            var item = Radio(theme.Name.Replace("_", "__", StringComparison.Ordinal), "Theme", () => _chooseTheme(theme.Id));
            _themeItems.Add((theme.Id, item));
            _menu.Items.Add(item);
        }
        _menu.Items.Add(new Separator());
        foreach (var (header, appearance) in new[]
                 {
                     ("_Dark", ThemeManager.Dark), ("_Light", ThemeManager.Light), ("_System Default", ThemeManager.FollowSystem),
                 })
        {
            var item = Radio(header, "ThemeAppearance", () => _chooseAppearance(appearance));
            _appearanceItems.Add((appearance, item));
            _menu.Items.Add(item);
        }
        if (_manageThemes is not null || _interfaceFont is not null)
            _menu.Items.Add(new Separator());
        if (_manageThemes is not null)
        {
            var manage = new MenuItem { Header = "_Manage Themes…" };
            manage.Click += (_, _) => _manageThemes();
            _menu.Items.Add(manage);
        }
        if (_interfaceFont is not null)
        {
            var font = new MenuItem { Header = "Interface _Font…" };
            font.Click += (_, _) => _interfaceFont();
            _menu.Items.Add(font);
        }
        Refresh();
    }

    /// <summary>The command palette's entry for each theme, and for Manage Themes… and Interface Font…</summary>
    public IEnumerable<PaletteCommand> PaletteCommands()
    {
        foreach (var theme in _themes.Themes)
            yield return new PaletteCommand($"Theme: {theme.Name}", "Theme", null, () => _chooseTheme(theme.Id));
        if (_manageThemes is not null)
            yield return new PaletteCommand("Manage Themes…", "Theme", null, _manageThemes);
        if (_interfaceFont is not null)
            yield return new PaletteCommand("Interface Font…", "Theme", null, _interfaceFont);
    }

    /// <summary>Ticks what is in use, and greys out Dark, Light and System Default for a theme with one variant.</summary>
    public void Refresh()
    {
        Tick(_themeItems, _themes.Current.Id);
        Tick(_appearanceItems, _themes.Appearance);
        foreach (var (_, item) in _appearanceItems)
            item.IsEnabled = _themes.Current.HasBothVariants;
    }

    // Every item's tick is set here, not left to the click: one forwarded from the macOS menu bar doesn't tick.
    private static void Tick(List<(string Key, MenuItem Item)> items, string chosen)
    {
        foreach (var (key, item) in items)
            if (key != chosen) item.IsChecked = false;
        foreach (var (key, item) in items)
            if (key == chosen) item.IsChecked = true;
    }

    private MenuItem Radio(string header, string group, Action choose)
    {
        var item = new MenuItem { Header = header, ToggleType = MenuItemToggleType.Radio, GroupName = group };
        item.Click += (_, _) =>
        {
            choose();
            // Also when nothing changed, so a click can't leave the wrong item ticked.
            Refresh();
        };
        return item;
    }
}
