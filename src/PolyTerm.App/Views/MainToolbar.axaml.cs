using Avalonia.Controls;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>The main window's toolbar: a button for each action in a <see cref="ToolbarLayout"/> (issue #449).</summary>
public sealed partial class MainToolbar : UserControl
{
    public MainToolbar() => InitializeComponent();

    /// <summary>Shows <paramref name="layout"/>. Each button then follows its action's state.</summary>
    public void Show(ToolbarLayout layout)
    {
        LeftItems.ItemsSource  = layout.Left;
        RightItems.ItemsSource = layout.Right;
    }
}
