using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Views;

/// <summary>
/// Drives a real KeePassRPC SRP pairing handshake (issue #120's MVP scope) in-app. Unlike
/// <see cref="BitwardenLoginDialog"/>, this never collects a password from the user directly — opening
/// the dialog immediately makes KeePass pop up its own "authorise a new connection" window showing a
/// randomly-generated code, and the human's only job here is to read that and type it in. Closes with
/// <c>true</c> only once pairing has actually succeeded and been persisted to
/// <see cref="KeePassPairingStore"/>.
/// </summary>
public sealed partial class KeePassPairingDialog : Window, IAsyncDisposable
{
    // KeePassRPC stores its persisted shared key keyed by this identity - reused for every future
    // re-authentication, so it must stay stable across app runs rather than being freshly generated
    // per pairing attempt.
    private const string ClientId = "PolyTerm";

    private int _port;
    private KeePassPairingStore _pairingStore = null!; // set by the real (non-XAML-loader) constructor below
    private ILogger<KeePassRpcClient> _clientLogger = null!;
    private KeePassRpcClient? _client;
    private KeePassRpcClient.PendingPairing? _pending;

    public KeePassPairingDialog() => InitializeComponent();

    public KeePassPairingDialog(int port, KeePassPairingStore pairingStore, ILogger<KeePassRpcClient> clientLogger) : this()
    {
        _port = port;
        _pairingStore = pairingStore;
        _clientLogger = clientLogger;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await StartPairingAsync().ConfigureAwait(true);
    }

    private async Task StartPairingAsync()
    {
        StatusText.Text = "Connecting to KeePass…";
        ErrorText.IsVisible = false;
        OriginHelpPanel.IsVisible = false;
        RetryButton.IsVisible = false;
        ConfirmButton.IsVisible = true;
        ConfirmButton.IsEnabled = true;
        try
        {
            _client = new KeePassRpcClient(_port, _clientLogger);
            try
            {
                await _client.ConnectAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Refused outright: nothing is listening, so KeePass or its KeePassRPC plugin isn't running (or uses another port).
                ShowStartFailure("Could not reach KeePass.",
                    $"Nothing answered on port {_port}. Start KeePass with the KeePassRPC plugin, check that KeePassRPC uses port {_port} " +
                    "(Tools → KeePassRPC (Kee) Options in KeePass), then click Try Again.");
                return;
            }

            StatusText.Text = "Requesting pairing — check KeePass for a popup asking to authorise this connection…";
            _pending = await _client.BeginPairingAsync(ClientId, "PolyTerm", "PolyTerm remote connections manager").ConfigureAwait(true);

            StatusText.Text = "KeePass should now be showing a popup with a code. Enter that code below and click Confirm.";
            CodePanel.IsVisible = true;
            CodeBox.Focus();
        }
        catch (KeePassOriginNotPermittedException)
        {
            ShowStartFailure("KeePass refused PolyTerm's connection.", null);
            ConfigFileText.Text = ConfigFileStep;
            ConfigPathBox.Text = ConfigFilePath;
            ConfigItemBox.Text = KeePassRpcClient.PermittedOriginsConfigItem;
            OriginHelpPanel.IsVisible = true;
        }
        catch (Exception ex)
        {
            ShowStartFailure("Could not start pairing.", $"{ex.Message} Click Try Again to start over.");
        }
    }

    /// <summary>Step 2's text. <see cref="ConfigFilePath"/> is shown below it, selectable, with a button to open it.</summary>
    internal static string ConfigFileStep => OperatingSystem.IsWindows()
        ? "2. Open KeePass's settings file in a text editor. For an installed KeePass it's the file below; for a portable one, it's KeePass.config.xml next to KeePass.exe. If it isn't there yet, start and close KeePass once."
        : "2. Open KeePass's settings file, below, in a text editor. If it isn't there yet, start and close KeePass once.";

    /// <summary>
    /// The config file of an installed KeePass, in full (keepass.info's configuration help): <c>%APPDATA%\KeePass</c> on
    /// Windows, the XDG config folder elsewhere.
    /// </summary>
    internal static string ConfigFilePath
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KeePass", "KeePass.config.xml");
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var configHome = string.IsNullOrEmpty(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                : xdg;
            return Path.Combine(configHome, "KeePass", "KeePass.config.xml");
        }
    }

    /// <summary>
    /// How to open <paramref name="path"/> in a text editor. Windows: the file type's "edit" command if it has one,
    /// otherwise Notepad, since <c>.xml</c> often opens in a browser (it does on the Windows test VM: Edge, with no "edit"
    /// command). macOS: <c>open -t</c>, the default text editor. Linux: <c>xdg-open</c>.
    /// </summary>
    internal static System.Diagnostics.ProcessStartInfo TextEditorStartInfo(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var shell = new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true };
            if (shell.Verbs.Contains("edit", StringComparer.OrdinalIgnoreCase))
            {
                shell.Verb = "edit";
                return shell;
            }
            return new System.Diagnostics.ProcessStartInfo("notepad.exe") { ArgumentList = { path } };
        }
        return OperatingSystem.IsMacOS()
            ? new System.Diagnostics.ProcessStartInfo("open") { ArgumentList = { "-t", path } }
            : new System.Diagnostics.ProcessStartInfo("xdg-open") { ArgumentList = { path } };
    }

    private void OpenConfigFile_Click(object? sender, RoutedEventArgs e)
    {
        var path = ConfigFilePath;
        if (!File.Exists(path))
        {
            ShowError($"{path} isn't there yet. Start KeePass once and close it, then open it again. A portable KeePass keeps it next to KeePass.exe instead.");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(TextEditorStartInfo(path))?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowError($"Couldn't open a text editor ({ex.Message}). Open {path} by hand.");
        }
    }

    private void ShowStartFailure(string status, string? error)
    {
        StatusText.Text = status;
        if (error is not null) ShowError(error);
        ConfirmButton.IsVisible = false;
        RetryButton.IsVisible = true;
    }

    private async void Retry_Click(object? sender, RoutedEventArgs e)
    {
        await DisposeAsync().ConfigureAwait(true);
        _pending = null;
        await StartPairingAsync().ConfigureAwait(true);
    }

    private async void CopyConfigItem_Click(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(ConfigItemBox.Text) || GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(ConfigItemBox.Text).ConfigureAwait(true);
        CopyConfigItemButton.Content = "Copied";
    }

    private async void Confirm_Click(object? sender, RoutedEventArgs e)
    {
        if (_client is null || _pending is null) return;

        var code = CodeBox.Text?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            ShowError("Enter the code shown in KeePass.");
            return;
        }

        ErrorText.IsVisible = false;
        SetBusy(true);
        try
        {
            var result = await _client.CompletePairingAsync(_pending, code).ConfigureAwait(true);
            if (!result.Success)
            {
                ShowError(result.ErrorMessage ?? "Pairing failed.");
                return;
            }

            await _pairingStore.SaveAsync(new KeePassPairingRecord(_pending.ClientId, result.SharedKeyHex!, DateTimeOffset.UtcNow)).ConfigureAwait(true);
            Close(true);
        }
        catch (Exception ex)
        {
            ShowError($"Pairing failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        ConfirmButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        await DisposeAsync().ConfigureAwait(true);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is null) return;
        await _client.DisposeAsync().ConfigureAwait(true);
        _client = null;
    }
}
