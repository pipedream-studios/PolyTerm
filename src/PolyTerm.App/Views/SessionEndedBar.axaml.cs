using Avalonia.Controls;

namespace PolyTerm.App.Views;

/// <summary>Says why a kept tab's session ended (issue #351), with buttons to reconnect it or close the tab.</summary>
public partial class SessionEndedBar : UserControl
{
    public SessionEndedBar() => InitializeComponent();
}
