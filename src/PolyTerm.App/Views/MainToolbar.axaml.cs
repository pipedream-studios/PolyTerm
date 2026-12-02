using Avalonia.Controls;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>The main window's toolbar: a button for each action in a <see cref="ToolbarLayout"/> (issue #449).</summary>
public sealed partial class MainToolbar : UserControl
{
    public MainToolbar() => InitializeComponent();

    /// <summary>
    /// Shows <paramref name="layout"/>, looking as <paramref name="options"/> say (the default look if null). Each
    /// button then follows its action's state.
    /// </summary>
    public void Show(ToolbarLayout layout, ToolbarOptions? options = null)
    {
        options ??= ToolbarOptions.Default;
        Root.Classes.Set("noLabels", !options.ShowLabels);
        Root.Classes.Set("iconSmall", options.IconSize == ToolbarIconSize.Small);
        Root.Classes.Set("iconLarge", options.IconSize == ToolbarIconSize.Large);
        LeftItems.ItemsSource  = layout.Left;
        RightItems.ItemsSource = layout.Right;
    }
}
