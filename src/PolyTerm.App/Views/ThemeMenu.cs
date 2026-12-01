using Avalonia.Controls;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// View → Theme (issue #452): the themes, then the Dark, Light or System Default choice, each ticked to show
/// what is in use. Built in code because the list comes from the themes there are. It also gives the command
/// palette its entries for the themes.
/// </summary>
internal sealed class ThemeMenu
{
    private readonly ThemeManager _themes;
    private readonly Action<string> _chooseTheme;
    private readonly List<(string Id, MenuItem Item)> _themeItems = [];
    private readonly List<(string Appearance, MenuItem Item)> _appearanceItems = [];

    /// <summary>
    /// Fills <paramref name="menu"/>. It must be filled before the macOS menu bar mirrors it, because the
    /// mirror follows changes to items but not new ones.
    /// </summary>
    public ThemeMenu(MenuItem menu, ThemeManager themes, Action<string> chooseTheme, Action<string> chooseAppearance)
    {
        _themes = themes;
        _chooseTheme = chooseTheme;

        foreach (var theme in themes.Themes)
        {
            // An underscore in a name is doubled so that it isn't taken for an access key.
            var item = Radio(theme.Name.Replace("_", "__", StringComparison.Ordinal), "Theme", () => chooseTheme(theme.Id));
            _themeItems.Add((theme.Id, item));
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        foreach (var (header, appearance) in new[]
                 {
                     ("_Dark", ThemeManager.Dark), ("_Light", ThemeManager.Light), ("_System Default", ThemeManager.FollowSystem),
                 })
        {
            var item = Radio(header, "ThemeAppearance", () => chooseAppearance(appearance));
            _appearanceItems.Add((appearance, item));
            menu.Items.Add(item);
        }
        Refresh();
    }

    /// <summary>The command palette's entry for each theme.</summary>
    public IEnumerable<PaletteCommand> PaletteCommands() => _themes.Themes
        .Select(theme => new PaletteCommand($"Theme: {theme.Name}", "Theme", null, () => _chooseTheme(theme.Id)));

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
