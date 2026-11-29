using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// Asks for a username, password and domain after a connect was missing a login or had it rejected
/// (issue #412), optionally offering to save them (issue #413). Closes with a <see cref="LoginPromptResult"/>,
/// or null if cancelled or closed any other way.
/// </summary>
public sealed partial class LoginDialog : Window
{
    public LoginDialog()
    {
        InitializeComponent();
        UsernameBox.TextChanged += (_, _) => UpdateConnectButton();
        UpdateConnectButton();
    }

    public LoginDialog(LoginPromptRequest request) : this()
    {
        HeadingText.Text = $"Sign in to {request.ConnectionName}";
        MessageText.Text = request.Message;
        UsernameBox.Text = request.Username ?? "";
        DomainBox.Text   = request.Domain ?? "";
        SaveBox.IsVisible = request.CanSave;
        SaveBox.IsChecked = request.CanSave && request.Save;
        UpdateConnectButton();
    }

    /// <summary>Puts the cursor in the first box the user is likely to need: the password, unless there's no username yet.</summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        (string.IsNullOrWhiteSpace(UsernameBox.Text) ? UsernameBox : PasswordBox).Focus();
    }

    // A disabled default button also ignores Enter.
    private void UpdateConnectButton() => ConnectButton.IsEnabled = !string.IsNullOrWhiteSpace(UsernameBox.Text);

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(UsernameBox.Text)) return;
        var domain = DomainBox.Text?.Trim();
        var login = new TypedLogin
        {
            Username = UsernameBox.Text.Trim(),
            Password = PasswordBox.Text ?? "",
            Domain   = string.IsNullOrEmpty(domain) ? null : domain,
        };
        Close(new LoginPromptResult(login, Save: SaveBox.IsVisible && SaveBox.IsChecked == true));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
