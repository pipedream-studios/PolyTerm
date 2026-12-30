using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// The right-click menu on a session tab's header: Rename…, Tab Colour (theme default plus every
/// <see cref="TabColors"/> entry, current one ticked), Add to Group (every known group, the tab's own ticked, and
/// New Group…), Remove from Group (only while it is in one), Clear Status (only while it shows one), Copy Error (only while the tab has an error) and Close.
/// Built in code so the colour list comes from <see cref="TabColors.All"/> rather than being repeated in XAML.
/// </summary>
internal static class TabHeaderMenu
{
    public static ContextMenu Build(SessionTabViewModel tab, TabGroups groups,
        Action<SessionTabViewModel> rename, Action<SessionTabViewModel> newGroup, Action<SessionTabViewModel> copyError)
    {
        var renameItem = new MenuItem { Header = "Rename…" };
        renameItem.Click += (_, _) => rename(tab);

        var colour = new MenuItem { Header = "Tab Colour" };
        colour.Items.Add(ColourItem(tab, "Default", null));
        colour.Items.Add(new Separator());
        foreach (var name in TabColors.All)
            colour.Items.Add(ColourItem(tab, name, name));

        var addToGroup = new MenuItem { Header = "Add to Group" };

        var removeFromGroup = new MenuItem { Header = "Remove from Group" };
        removeFromGroup.Click += (_, _) => groups.SetGroup(tab, null);

        var copyErrorItem = new MenuItem { Header = "Copy Error" };
        copyErrorItem.Click += (_, _) => copyError(tab);

        var clearStatusItem = new MenuItem { Header = "Clear Status" };
        clearStatusItem.Click += (_, _) => tab.Status.Clear();

        var close = new MenuItem { Header = "Close", Command = tab.CloseCommand };

        var menu = new ContextMenu();
        menu.Items.Add(renameItem);
        menu.Items.Add(colour);
        menu.Items.Add(addToGroup);
        menu.Items.Add(removeFromGroup);
        menu.Items.Add(clearStatusItem);
        menu.Items.Add(copyErrorItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(close);

        // The menu is built once per tab header but the error, the status and the groups come and go, so check each time it opens.
        void Refresh()
        {
            copyErrorItem.IsVisible   = !string.IsNullOrEmpty(tab.LastErrorMessage);
            clearStatusItem.IsVisible = tab.Status.HasStatus;
            removeFromGroup.IsVisible = tab.Group is not null;
            ShowGroups();
        }
        Refresh();
        menu.Opening += (_, _) => Refresh();
        return menu;

        void ShowGroups()
        {
            addToGroup.Items.Clear();
            foreach (var group in groups.All)
                addToGroup.Items.Add(ColourItem("TabGroup", group.Name, group.Color, tab.Group == group,
                    () => groups.SetGroup(tab, group)));
            if (groups.All.Count > 0) addToGroup.Items.Add(new Separator());

            var newGroupItem = new MenuItem { Header = "New Group…" };
            newGroupItem.Click += (_, _) => newGroup(tab);
            addToGroup.Items.Add(newGroupItem);
        }
    }

    private static MenuItem ColourItem(SessionTabViewModel tab, string header, string? name)
    {
        var item = ColourItem("TabColour", header, name,
            string.Equals(tab.TabColor, name, StringComparison.OrdinalIgnoreCase), choose: null);
        item.Command          = tab.SetTabColorCommand;
        item.CommandParameter = name;
        return item;
    }

    /// <summary>A radio entry with a swatch of <paramref name="color"/>, a <see cref="TabColors"/> name; null has no swatch.</summary>
    internal static MenuItem ColourItem(string radioGroup, string header, string? color, bool isChecked, Action? choose)
    {
        var item = new MenuItem
        {
            // A TextBlock, not a string: a string would lose its first underscore, as a menu's access key.
            Header = header.Contains('_') ? new TextBlock { Text = header } : header,
            ToggleType = MenuItemToggleType.Radio,
            GroupName = radioGroup,
            IsChecked = isChecked,
        };
        AutomationProperties.SetName(item, header);
        if (choose is not null) item.Click += (_, _) => choose();
        if (TabColors.ResourceKey(color) is { } key)
        {
            var swatch = new Ellipse { Width = 10, Height = 10 };
            swatch.Bind(Shape.FillProperty, swatch.GetResourceObservable(key, r => r as IBrush));
            item.Icon = swatch;
        }
        return item;
    }
}
