using Avalonia.Controls;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// The right-click menu on a tab group's name (issue #723): Rename Group…, Group Colour, Ungroup and Close All Tabs.
/// It acts on whichever group the tab is in when an entry is chosen, as the name moves to another tab
/// when the first one closes, and a tab can change group.
/// </summary>
internal static class TabGroupMenu
{
    public static ContextMenu Build(
        SessionTabViewModel tab, Action<TabGroup> rename, Action<TabGroup> ungroup, Action<TabGroup> closeAll)
    {
        var colour = new MenuItem { Header = "Group Colour" };
        // Filled now as well as on opening, as an item with nothing under it isn't shown as a submenu.
        void ShowColours()
        {
            colour.Items.Clear();
            foreach (var name in TabColors.All)
                colour.Items.Add(TabHeaderMenu.ColourItem("GroupColour", name, name, tab.Group?.Color == name,
                    () => { if (tab.Group is { } group) group.Color = name; }));
        }
        ShowColours();

        var menu = new ContextMenu();
        menu.Items.Add(Item("Rename Group…", rename));
        menu.Items.Add(colour);
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Ungroup", ungroup));
        menu.Items.Add(Item("Close All Tabs", closeAll));
        menu.Opening += (_, _) => ShowColours();
        return menu;

        MenuItem Item(string header, Action<TabGroup> act)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => { if (tab.Group is { } group) act(group); };
            return item;
        }
    }
}
