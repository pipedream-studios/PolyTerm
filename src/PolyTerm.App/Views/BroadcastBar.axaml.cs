using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PolyTerm.App.Views;

/// <summary>The main window's broadcast bar: a command box that sends to every session accepting broadcast input.</summary>
public partial class BroadcastBar : UserControl
{
    public BroadcastBar() => InitializeComponent();

    // Clicking Send moves focus to the button; put it back so the next command can be typed straight away.
    private void Send_Click(object? sender, RoutedEventArgs e) => BroadcastInput.Focus();
}
