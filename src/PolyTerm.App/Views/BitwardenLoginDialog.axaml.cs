using Avalonia.Controls;
using Avalonia.Interactivity;
using PolyTerm.App.Vault;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App.Views;

/// <summary>
/// Collects a Bitwarden master password (plus email, if the vault isn't logged in at all yet) and
/// drives <see cref="BitwardenApiClient"/> to log in or unlock, retrying in place if the account
/// turns out to need a two-factor code. Closes with <c>true</c> once login/unlock actually succeeded
/// — issue #78's in-app replacement for having to run <c>bw login</c>/<c>bw unlock</c>/<c>bw serve</c>
/// yourself in an external terminal (now a direct API client, no CLI dependency at all).
/// </summary>
public sealed partial class BitwardenLoginDialog : Window
{
    private BitwardenApiClient _controller = null!; // set by the real (non-XAML-loader) constructor below
    private bool _needsEmail;
    private string? _rememberedEmail;
    private bool _rememberClicked;

    /// <summary>
    /// Whether the account had a remembered device when the dialog opened (issue #553). It's checked in the background:
    /// a found one ticks "Remember this device", unless the box has been clicked by then.
    /// </summary>
    internal Task<bool> RememberedAtOpen { get; private set; } = Task.FromResult(false);

    public BitwardenLoginDialog() => InitializeComponent();

    public BitwardenLoginDialog(BitwardenApiClient controller, BitwardenAuthStatus initialStatus) : this()
    {
        _controller = controller;
        _needsEmail = initialStatus == BitwardenAuthStatus.Unauthenticated;

        EmailPanel.IsVisible = _needsEmail;
        HeadingText.Text = initialStatus switch
        {
            BitwardenAuthStatus.Unauthenticated => "Not logged in. Enter your Bitwarden account email and master password.",
            BitwardenAuthStatus.Locked => "Vault is locked. Enter your master password to unlock it.",
            _ => "The vault is already unlocked. To log in again, enter your master password.",
        };

        if (_needsEmail && App.Settings.Get(BitwardenVault.LastEmail) is { Length: > 0 } lastEmail)
            EmailBox.Text = lastEmail;

        // The account the dialog is for: the prefilled one when the email is asked for (after a refused auto-unlock
        // at start-up, say), otherwise the one already logged in.
        _rememberedEmail = _needsEmail ? App.Settings.Get(BitwardenVault.LastEmail) : controller.AccountEmail;
        if (!string.IsNullOrWhiteSpace(_rememberedEmail))
            RememberedAtOpen = TickRememberIfRememberedAsync(_rememberedEmail);
    }

    private async Task<bool> TickRememberIfRememberedAsync(string email)
    {
        var remembered = await _controller.IsDeviceRememberedAsync(email).ConfigureAwait(true);
        if (remembered && !_rememberClicked)
            RememberDeviceCheckBox.IsChecked = true;
        return remembered;
    }

    private void RememberDevice_Click(object? sender, RoutedEventArgs e) => _rememberClicked = true;

    /// <summary>
    /// Carries out "Remember this device" after a successful login or unlock (issue #553). Ticked, the session is saved,
    /// which also replaces an entry whose token the server has revoked. Unticked, a device remembered when the dialog
    /// opened is forgotten, so later start-ups don't keep trying it. Best-effort both ways: the login has already worked.
    /// </summary>
    internal async Task ApplyRememberChoiceAsync()
    {
        if (RememberDeviceCheckBox.IsChecked == true)
            await _controller.RememberThisDeviceAsync().ConfigureAwait(true);
        else if (await RememberedAtOpen.ConfigureAwait(true) && _rememberedEmail is { } email)
            await _controller.TryForgetDeviceAsync(email).ConfigureAwait(true);
    }

    private async void Login_Click(object? sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Text ?? "";
        if (password.Length == 0)
        {
            ShowError("Enter your master password.");
            return;
        }
        if (_needsEmail && string.IsNullOrWhiteSpace(EmailBox.Text))
        {
            ShowError("Enter your account email.");
            return;
        }

        ErrorText.IsVisible = false; // clear any previous attempt's error before retrying
        SetBusy(true);
        try
        {
            var twoFactorCode = TwoFactorPanel.IsVisible ? TwoFactorBox.Text?.Trim() : null;

            // Unlike bw CLI's local-only "unlock" (which never touched the server), UnlockAsync now
            // re-runs the full login against the real API using the cached email - which can itself
            // trigger a fresh 2FA challenge, so it needs the same code the login path does.
            var result = _needsEmail
                ? await _controller.LoginAsync(EmailBox.Text!.Trim(), password, twoFactorCode).ConfigureAwait(true)
                : await _controller.UnlockAsync(password, twoFactorCode).ConfigureAwait(true);

            if (result.Success)
            {
                if (_needsEmail)
                    App.Settings.Set(BitwardenVault.LastEmail, EmailBox.Text!.Trim());

                // Best-effort - a failure here shouldn't block a login that already succeeded. Logged
                // internally by BitwardenApiClient itself, not surfaced as an error in this dialog.
                await ApplyRememberChoiceAsync().ConfigureAwait(true);

                App.Settings.Save();
                Close(true);
                return;
            }

            if (result.TwoFactorRequired)
                TwoFactorPanel.IsVisible = true;

            ShowError(result.ErrorMessage ?? "Login failed.");
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>
    /// Only toggles the busy/enabled state of the buttons - must NOT touch ErrorText.IsVisible here.
    /// This used to reset it to false unconditionally, which ran in Login_Click's `finally` block right
    /// after ShowError had just made it visible on the failure path, instantly hiding the very error it
    /// had just shown - the exact "no feedback on login or failure" bug reported after testing #78.
    /// </summary>
    private void SetBusy(bool busy)
    {
        LoginButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
}
