using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PolyTerm.App.Views;

/// <summary>
/// Says why PolyTerm can't start, in place of the main window. It's shown before the settings, themes and services
/// are loaded, so it uses none of them.
/// </summary>
public sealed partial class StartupErrorWindow : Window
{
    /// <summary>For the XAML loader.</summary>
    public StartupErrorWindow() => InitializeComponent();

    /// <param name="message">What went wrong and what to do about it, for the user.</param>
    public StartupErrorWindow(string message) : this() => MessageText.Text = message;

    private void Quit_Click(object? sender, RoutedEventArgs e) => Close();
}
