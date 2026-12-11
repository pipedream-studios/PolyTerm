using Avalonia.Controls;
using Avalonia.Interactivity;

namespace PolyTerm.App.Views;

/// <summary>A theme's licence text (issue #576), as plain text that can be selected. It is shown from Manage Themes.</summary>
public sealed partial class LicenseWindow : Window
{
    /// <summary>For the XAML loader.</summary>
    public LicenseWindow() => InitializeComponent();

    /// <param name="title">The window's title.</param>
    /// <param name="text">The licence text, which the theme checks already passed.</param>
    public LicenseWindow(string title, string text) : this()
    {
        Title = title;
        LicenseText.Text = text;
    }

    private void Close_Click(object? sender, RoutedEventArgs e) => Close();
}
