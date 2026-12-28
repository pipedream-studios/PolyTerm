using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// Picks all terminals or one tab group for the <see cref="TabScope"/> it is bound to. Typing letters mustn't change it,
/// for someone who thinks they are in a command box or a terminal; the arrow keys do.
/// </summary>
public partial class TabScopePicker : ComboBox
{
    protected override Type StyleKeyOverride => typeof(ComboBox);

    public TabScopePicker()
    {
        InitializeComponent();
        // A focused picker takes the mouse wheel as "the next one", which is too easy a way to change it.
        AddHandler(PointerWheelChangedEvent, (_, e) => e.Handled |= !IsDropDownOpen, RoutingStrategies.Tunnel);
    }
}
