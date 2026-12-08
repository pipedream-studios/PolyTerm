using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Views;

/// <summary>
/// Asks for a username, password and optional domain — or a password alone for protocols such as VNC
/// (issue #556) — after a connect was missing a login or had it rejected (issue #412), optionally
/// offering to save it (issue #413). Closes with a <see cref="LoginPromptResult"/>, or null if
/// cancelled or closed any other way.
/// </summary>
public sealed partial class LoginDialog : Window
{
    private readonly bool _passwordOnly;
    private readonly bool _showDomain = true;

    public LoginDialog()
    {
        InitializeComponent();
        UsernameBox.TextChanged += (_, _) => UpdateConnectButton();
        PasswordBox.TextChanged += (_, _) => UpdateConnectButton();
        UpdateConnectButton();
    }

    public LoginDialog(LoginPromptRequest request) : this()
    {
        _passwordOnly = request.PasswordOnly;
        _showDomain   = !request.PasswordOnly && request.ShowDomain;

        HeadingText.Text = $"Sign in to {request.ConnectionName}";
        MessageText.Text = request.Message;
        UsernameBox.Text = request.Username ?? "";
        DomainBox.Text   = request.Domain ?? "";

        UsernamePanel.IsVisible = !_passwordOnly;
        DomainPanel.IsVisible   = _showDomain;

        SaveBox.Content   = _passwordOnly ? "Save this password to the connection" : "Save this login to the connection";
        SaveBox.IsVisible = request.CanSave;
        SaveBox.IsChecked = request.CanSave && request.Save;
        UpdateConnectButton();
    }

    /// <summary>Puts the cursor in the first box the user is likely to need: the password when password-only or when a username is already present, otherwise the username.</summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        (_passwordOnly || !string.IsNullOrWhiteSpace(UsernameBox.Text) ? PasswordBox : UsernameBox).Focus();
    }

    // A disabled default button also ignores Enter.
    private void UpdateConnectButton() => ConnectButton.IsEnabled = _passwordOnly
        ? !string.IsNullOrEmpty(PasswordBox.Text)
        : !string.IsNullOrWhiteSpace(UsernameBox.Text);

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        TypedLogin login;
        if (_passwordOnly)
        {
            if (string.IsNullOrEmpty(PasswordBox.Text)) return;
            login = new TypedLogin
            {
                Username = "",
                Password = PasswordBox.Text,
                Domain   = null,
            };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(UsernameBox.Text)) return;
            var domain = _showDomain ? DomainBox.Text?.Trim() : null;
            login = new TypedLogin
            {
                Username = UsernameBox.Text.Trim(),
                Password = PasswordBox.Text ?? "",
                Domain   = string.IsNullOrEmpty(domain) ? null : domain,
            };
        }
        Close(new LoginPromptResult(login, Save: SaveBox.IsVisible && SaveBox.IsChecked == true));
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(null);
}
