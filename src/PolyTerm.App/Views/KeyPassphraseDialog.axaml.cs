using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// Asks for the passphrase of an SSH key file (issue #858). It's separate from <see cref="LoginDialog"/> because that
/// one's password goes to the server, and it doesn't offer to save: decided on the issue. Closes with a
/// <see cref="KeyPassphraseAnswer"/>, or null if cancelled or closed any other way.
/// </summary>
public sealed partial class KeyPassphraseDialog : Window
{
    public KeyPassphraseDialog()
    {
        InitializeComponent();
        PassphraseBox.TextChanged += (_, _) => UpdateUnlockButton();
        UpdateUnlockButton();
    }

    public KeyPassphraseDialog(KeyPassphraseRequest request) : this()
    {
        HeadingText.Text = $"Unlock an SSH key for {request.ConnectionName}";
        MessageText.Text = request.Message;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PassphraseBox.Focus();
    }

    // A disabled default button also ignores Enter.
    private void UpdateUnlockButton() => UnlockButton.IsEnabled = !string.IsNullOrEmpty(PassphraseBox.Text);

    private void Unlock_Click(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(PassphraseBox.Text)) Close(new KeyPassphraseAnswer(PassphraseBox.Text));
    }

    private void Skip_Click(object? sender, RoutedEventArgs e) => Close(new KeyPassphraseAnswer(null));

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
