using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace PolyTerm.App.Views;

/// <summary>The main window's broadcast bar: a command box that sends to the sessions its target picker says.</summary>
public partial class BroadcastBar : UserControl
{
    public BroadcastBar()
    {
        InitializeComponent();
        // A focused picker takes the mouse wheel as "the next one", which is too easy a way to change the target.
        TargetPicker.AddHandler(PointerWheelChangedEvent, (_, e) => e.Handled |= !TargetPicker.IsDropDownOpen,
            RoutingStrategies.Tunnel);
    }

    // Clicking Send moves focus to the button; put it back so the next command can be typed straight away.
    private void Send_Click(object? sender, RoutedEventArgs e) => BroadcastInput.Focus();
}
