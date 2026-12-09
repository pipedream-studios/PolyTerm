using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// Builds an Avalonia <see cref="Menu"/> from a <see cref="MenuBarLayout"/> and an <see cref="ActionRegistry"/>
/// (issue #529). Each registry-backed item binds its enabled state, visibility, header, tooltip, shortcut and
/// checked state to its <see cref="UiAction"/> so menus cannot drift from the toolbar or command palette.
/// </summary>
internal sealed class MenuBarBuilder
{
    /// <summary>Attached property recording the <see cref="UiAction.Id"/> a <see cref="MenuItem"/> was built from.</summary>
    public static readonly AttachedProperty<string?> ActionIdProperty =
        AvaloniaProperty.RegisterAttached<MenuBarBuilder, MenuItem, string?>("ActionId");

    /// <summary>The <see cref="UiAction.Id"/> that <paramref name="item"/> was built from, or null for submenus and menu-only items.</summary>
    public static string? GetActionId(MenuItem item) => item.GetValue(ActionIdProperty);

    /// <summary>
    /// Clears <paramref name="menu"/> and fills it from <paramref name="layout"/>. Unknown action IDs are skipped
    /// and orphaned separators are dropped.
    /// </summary>
    /// <param name="menu">The menu bar to populate.</param>
    /// <param name="registry">The action registry supplying handlers and live state.</param>
    /// <param name="layout">The top-level menus to build.</param>
    /// <param name="onCustom">Invoked when a <see cref="MenuCustomEntry"/> is clicked, with its key and parameter.</param>
    /// <param name="fillSlot">Invoked for each <see cref="MenuSlotEntry"/> to populate its submenu <see cref="MenuItem"/>.</param>
    public static void Populate(
        Menu menu,
        ActionRegistry registry,
        IReadOnlyList<MenuSubmenuEntry> layout,
        Action<string, string?>? onCustom = null,
        Action<string, MenuItem>? fillSlot = null)
    {
        menu.Items.Clear();
        foreach (var top in layout)
        {
            var submenu = BuildSubmenu(top, registry, onCustom, fillSlot);
            if (submenu is not null)
                menu.Items.Add(submenu);
        }
    }

    private static MenuItem? BuildSubmenu(
        MenuSubmenuEntry entry,
        ActionRegistry registry,
        Action<string, string?>? onCustom,
        Action<string, MenuItem>? fillSlot)
    {
        var item = new MenuItem { Header = entry.Header };
        foreach (var child in entry.Items)
        {
            switch (child)
            {
                case MenuSeparatorEntry:
                    item.Items.Add(new Separator());
                    break;
                case MenuActionEntry actionEntry:
                    if (BuildActionItem(actionEntry, registry) is { } actionItem)
                        item.Items.Add(actionItem);
                    break;
                case MenuCustomEntry customEntry:
                    item.Items.Add(BuildCustomItem(customEntry, onCustom));
                    break;
                case MenuSlotEntry slotEntry:
                    var slotItem = new MenuItem { Header = slotEntry.Header };
                    fillSlot?.Invoke(slotEntry.SlotId, slotItem);
                    item.Items.Add(slotItem);
                    break;
                case MenuSubmenuEntry nested:
                    if (BuildSubmenu(nested, registry, onCustom, fillSlot) is { } nestedItem)
                        item.Items.Add(nestedItem);
                    break;
            }
        }

        TidySeparators(item.Items);
        return item.ItemCount > 0 ? item : null;
    }

    private static MenuItem? BuildActionItem(MenuActionEntry entry, ActionRegistry registry)
    {
        if (registry.Find(entry.ActionId) is not { } action)
            return null;

        var item = new MenuItem
        {
            Command = action.Command,
        };
        item.SetValue(ActionIdProperty, action.Id);

        if (entry.Header is not null)
            item.Header = entry.Header;
        else
            item.Bind(MenuItem.HeaderProperty, new Binding(nameof(UiAction.MenuText)) { Source = action });

        item.Bind(InputElement.IsEnabledProperty, new Binding(nameof(UiAction.IsEnabled)) { Source = action });

        if (!entry.AlwaysVisible)
            item.Bind(Visual.IsVisibleProperty, new Binding(nameof(UiAction.IsVisible)) { Source = action });

        if (action.Gesture is { } gesture)
            item.InputGesture = gesture;

        if (action.ShowToolTipInMenu)
            item.Bind(ToolTip.TipProperty, new Binding(nameof(UiAction.ToolTip)) { Source = action });
        else if (action.ShowToolTipWhenDisabled)
            item.Bind(ToolTip.TipProperty, new Binding(nameof(UiAction.DisabledToolTip)) { Source = action });

        if (action.ShowToolTipWhenDisabled)
            ToolTip.SetShowOnDisabled(item, true);

        if (entry.Checkable)
        {
            item.ToggleType = MenuItemToggleType.CheckBox;
            item.Bind(MenuItem.IsCheckedProperty, new Binding(nameof(UiAction.IsChecked))
            {
                Source = action,
                Mode = BindingMode.OneWay,
            });
        }

        return item;
    }

    private static MenuItem BuildCustomItem(MenuCustomEntry entry, Action<string, string?>? onCustom)
    {
        var item = new MenuItem
        {
            Header = entry.Header,
            Tag = entry.Parameter,
        };
        item.Click += (_, _) => onCustom?.Invoke(entry.Key, entry.Parameter);
        return item;
    }

    /// <summary>Drops leading, trailing and consecutive separators.</summary>
    private static void TidySeparators(ItemCollection items)
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not Separator) continue;

            var isTrailing = i == items.Count - 1;
            var nextIsSeparator = i + 1 < items.Count && items[i + 1] is Separator;
            if (isTrailing || nextIsSeparator)
                items.RemoveAt(i);
        }

        while (items.Count > 0 && items[0] is Separator)
            items.RemoveAt(0);
    }
}
