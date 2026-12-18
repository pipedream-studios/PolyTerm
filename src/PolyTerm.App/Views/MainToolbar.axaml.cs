using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's toolbar: a button for each action in a <see cref="ToolbarLayout"/> (issue #449). What doesn't
/// fit the window's width moves into a <c>⋯</c> menu (issue #455), see <see cref="OverflowPanel"/>.
/// </summary>
public sealed partial class MainToolbar : UserControl
{
    public MainToolbar()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, OnClick);
        ApplyLook(ToolbarOptions.Default);
    }

    /// <summary>
    /// Shows <paramref name="layout"/>, looking as <paramref name="options"/> say (the default look if null). Each
    /// button then follows its action's state.
    /// </summary>
    public void Show(ToolbarLayout layout, ToolbarOptions? options = null)
    {
        ApplyLook(options ?? ToolbarOptions.Default);
        Items.ItemsSource = new List<object>([.. layout.Left, new OverflowMarker(), new SpacerMarker(), .. layout.Right]);
    }

    /// <summary>
    /// Sets the classes the styles in <c>MainToolbar.axaml</c> look for, and the room round the buttons, which comes
    /// from <see cref="ToolbarMetrics"/> through the root's resources (issue #478).
    /// </summary>
    private void ApplyLook(ToolbarOptions options)
    {
        Root.Classes.Set("noLabels", !options.ShowLabels);
        Root.Classes.Set("iconSmall", options.IconSize == ToolbarIconSize.Small);
        Root.Classes.Set("iconLarge", options.IconSize == ToolbarIconSize.Large);
        var gap = ToolbarMetrics.RibbonSeparatorGap(options.Spacing);
        Root.Resources["MainToolbar.ButtonPadding"]   = ToolbarMetrics.RibbonPadding(options);
        Root.Resources["MainToolbar.ButtonMinWidth"]  = ToolbarMetrics.RibbonMinWidth(options);
        Root.Resources["MainToolbar.OverflowPadding"] = ToolbarMetrics.OverflowPadding(options.Spacing);
        Root.Resources["MainToolbar.SeparatorMargin"] = new Avalonia.Thickness(gap, 6);
    }

    private ToolbarEditStrip? _strip;

    /// <summary>Whether the toolbar is being edited by dragging (<see cref="BeginEdit"/>).</summary>
    public bool IsEditing => _strip is not null;

    /// <summary>
    /// Swaps the buttons for tiles that edit <paramref name="editor"/> (issue #473): the buttons stay as they were,
    /// and can't be clicked while the tiles stand in for them. <see cref="EndEdit"/> brings them back.
    /// </summary>
    public void BeginEdit(ToolbarEditor editor)
    {
        EndEdit();
        _strip = new ToolbarEditStrip(editor);
        Root.Children.Add(_strip);
        Items.IsVisible = false;
    }

    /// <summary>Puts the buttons back. Saving the result is up to the caller, and the buttons follow it when the layout changes.</summary>
    public void EndEdit()
    {
        if (_strip is null) return;
        Root.Children.Remove(_strip);
        _strip = null;
        Items.IsVisible = true;
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: OverflowMarker } button || Items.ItemsPanelRoot is not OverflowPanel panel) return;
        e.Handled = true;
        BuildMenu(panel.Overflowed).ShowAt(button);
    }

    /// <summary>
    /// A menu with an entry for each overflowed action, built as it opens so it shows the actions' state then. Each
    /// entry runs its action's command and follows whether the action is enabled. Lines that would lead or trail
    /// the menu, or double up, are left out.
    /// </summary>
    internal static MenuFlyout BuildMenu(IEnumerable<object> overflowed)
    {
        var flyout = new MenuFlyout();
        var items = (System.Collections.IList)flyout.Items;
        foreach (var item in overflowed)
        {
            if (item is UiAction { IsVisible: true } action)
            {
                var entry = new MenuItem
                {
                    // An underscore in a name is doubled so that it isn't taken for an access key.
                    Header = action.Label.Replace("_", "__", StringComparison.Ordinal),
                    Command = action.Command,
                    Icon = new IconPresenter { IconId = action.IconId, FallbackText = action.Glyph, Size = 16 },
                    ToggleType = action.IsChecked ? MenuItemToggleType.CheckBox : MenuItemToggleType.None,
                    IsChecked = action.IsChecked,
                };
                entry.Bind(IsEnabledProperty, new Binding(nameof(UiAction.IsEnabled)) { Source = action });
                Avalonia.Automation.AutomationProperties.SetAutomationId(entry,
                    action.Parameter is null ? $"OverflowItem.{action.Id}" : $"OverflowItem.{action.Id}.{action.Parameter}");
                ToolTip.SetTip(entry, action.ToolTip);
                ToolTip.SetShowOnDisabled(entry, action.ShowToolTipWhenDisabled);
                items.Add(entry);
            }
            else if (item is ToolbarSeparator { IsVisible: true } && items.Count > 0 && items[items.Count - 1] is not Separator)
                items.Add(new Separator());
        }
        if (items.Count > 0 && items[items.Count - 1] is Separator) items.RemoveAt(items.Count - 1);
        return flyout;
    }
}
