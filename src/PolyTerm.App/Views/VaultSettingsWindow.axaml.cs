using System.Globalization;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;

namespace PolyTerm.App.Views;

/// <summary>
/// Lets the user turn on the KeePass or Bitwarden credential provider (issue #73) — previously there
/// was no config path, GUI or otherwise, to enable either. Takes effect on the next launch: the DI
/// container (and therefore which <c>ICredentialProvider</c>s are registered) is built once at
/// startup in <see cref="AppCompositionRoot.BuildServiceProvider"/>, before this window can exist.
///
/// Also hosts the Bitwarden in-app login/unlock flow and a persistent, auto-refreshing status
/// indicator for both providers (issue #78) — previously the only signal was a one-shot "Test
/// Connection" button, and Bitwarden had no in-app way to get unlocked at all.
/// </summary>
public sealed partial class VaultSettingsWindow : Window, IDisposable
{
    private const string OkColorKey = "PolyTerm.Status.Success.Text";
    private const string FailColorKey = "PolyTerm.Status.Danger.Text";
    private static readonly TimeSpan s_statusPollInterval = TimeSpan.FromSeconds(5);

    private Timer? _statusTimer;
    private int _statusCheckInFlight; // 0/1 guard so overlapping ticks are skipped, not queued — same convention as ComPortWatcherService.
    private volatile bool _disposed; // a tick already queued on the thread pool when Dispose runs must not post to the UI thread.

    public VaultSettingsWindow()
    {
        InitializeComponent();

        ProviderCombo.SelectedIndex = App.Settings.VaultProvider switch
        {
            KeePassVault.VaultId => 1,
            BitwardenVault.VaultId => 2,
            _ => 0,
        };
        KeePassPortBox.Text = App.Settings.Get(KeePassVault.Port).ToString(CultureInfo.InvariantCulture);
        BitwardenUrlBox.Text = App.Settings.Get(BitwardenVault.BaseUrl);
        UpdatePanelVisibility();
    }

    /// <summary>True while the status-poll timer is running: from <see cref="OnOpened"/> until close/dispose.</summary>
    internal bool IsStatusPollingActive => _statusTimer is not null;

    /// <summary>
    /// Starts status polling only once the window is actually shown, not in the constructor. A window
    /// that's constructed but never opened (most headless tests) used to keep a thread-pool timer alive
    /// after its Avalonia app was torn down, and the next tick's <c>Dispatcher.UIThread.Post</c> crashed
    /// the process with an NRE (issue #289, the Windows variant of #221).
    /// </summary>
    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!_disposed && _statusTimer is null)
            _statusTimer = new Timer(_ => PollStatus(), null, s_statusPollInterval, s_statusPollInterval);
    }

    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    public void Dispose()
    {
        _disposed = true;
        _statusTimer?.Dispose();
        _statusTimer = null;
    }

    private void ProviderCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdatePanelVisibility();

    private void UpdatePanelVisibility()
    {
        KeePassPanel.IsVisible = ProviderCombo.SelectedIndex == 1;
        BitwardenPanel.IsVisible = ProviderCombo.SelectedIndex == 2;
        TestConnectionPanel.IsVisible = ProviderCombo.SelectedIndex != 0;
        // BitwardenApiClient is only registered when the *saved* provider is already "Bitwarden"
        // (see AppCompositionRoot) — a provider switched to just now in this still-open, unsaved combo
        // isn't wired into the running instance's DI container yet. Save + restart with Bitwarden
        // selected, then reopen, to log in.
        var bitwardenActive = ProviderCombo.SelectedIndex == 2 && App.Settings.VaultProvider == BitwardenVault.VaultId;
        BitwardenLoginButton.IsVisible = bitwardenActive;
        BitwardenForgetDeviceButton.IsVisible = bitwardenActive;
        // Unlike BitwardenApiClient, KeePassPairingStore is registered unconditionally (see
        // EngineServiceCollectionExtensions) — pairing works immediately without "save with KeePass
        // selected, then restart" first, so no extra "is this the active saved provider" gate here.
        KeePassPairButton.IsVisible = ProviderCombo.SelectedIndex == 1;
        KeePassForgetPairingButton.IsVisible = ProviderCombo.SelectedIndex == 1;
        TestConnectionResult.Text = "";
    }

    /// <summary>
    /// Ticks every <see cref="s_statusPollInterval"/> while this window is open, silently refreshing
    /// <see cref="TestConnectionResult"/> for whichever provider is currently selected. The timer
    /// callback itself runs on a thread-pool thread, so it only ever posts work onto the UI thread —
    /// <see cref="CheckKeePassAsync"/>/<see cref="CheckBitwardenAsync"/> read Avalonia TextBoxes and
    /// must not be called off-thread.
    /// </summary>
    private void PollStatus()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _statusCheckInFlight, 1, 0) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (ProviderCombo.SelectedIndex == 0) return; // "None" — no provider to check.

                var (ok, message) = ProviderCombo.SelectedIndex == 1
                    ? await CheckKeePassAsync().ConfigureAwait(true)
                    : await CheckBitwardenAsync(verifyWithServer: false).ConfigureAwait(true);

                ThemeResource.SetForegroundKey(TestConnectionResult, ok ? OkColorKey : FailColorKey);
                TestConnectionResult.Text = message;
            }
            finally
            {
                Interlocked.Exchange(ref _statusCheckInFlight, 0);
            }
        });
    }

    /// <summary>
    /// Opens <see cref="BitwardenLoginDialog"/> to log in or unlock the Bitwarden vault in-app
    /// (issue #78), then immediately refreshes the status line to reflect the result.
    /// </summary>
    private async void BitwardenLogin_Click(object? sender, RoutedEventArgs e)
    {
        var controller = App.Services?.GetService<BitwardenApiClient>();
        if (controller is null)
        {
            ThemeResource.SetForegroundKey(TestConnectionResult, FailColorKey);
            TestConnectionResult.Text = "Bitwarden isn't active in this running instance — save and restart first.";
            return;
        }

        BitwardenLoginButton.IsEnabled = false;
        try
        {
            var status = await controller.CheckStatusAsync().ConfigureAwait(true);
            // Opens even when already unlocked: logging in again is the way out of a session that's missing
            // something, e.g. organization keys (issue #384). Cancelling keeps the current session.
            var dialog = new BitwardenLoginDialog(controller, status);
            var loggedIn = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
            if (loggedIn)
            {
                ThemeResource.SetForegroundKey(TestConnectionResult, OkColorKey);
                TestConnectionResult.Text = "Logged in — the vault is unlocked.";
            }
        }
        finally
        {
            BitwardenLoginButton.IsEnabled = true;
        }
    }

    /// <summary>Removes a "Remember this device" OS-keychain entry, if one exists, for the current account (login persistence).</summary>
    private async void BitwardenForgetDevice_Click(object? sender, RoutedEventArgs e)
    {
        var controller = App.Services?.GetService<BitwardenApiClient>();
        if (controller is null || App.Settings.Get(BitwardenVault.LastEmail) is not { Length: > 0 } email)
        {
            ThemeResource.SetForegroundKey(TestConnectionResult, FailColorKey);
            TestConnectionResult.Text = "Nothing to forget — no remembered account for this instance.";
            return;
        }

        await ForgetDeviceAndReportAsync(() => controller.ForgetDeviceAsync(email)).ConfigureAwait(true);
    }

    /// <summary>Runs <paramref name="forget"/> and shows whether it worked.</summary>
    internal async Task ForgetDeviceAndReportAsync(Func<Task> forget)
    {
        BitwardenForgetDeviceButton.IsEnabled = false;
        ForgetDeviceError.IsVisible = false;
        try
        {
            await forget().ConfigureAwait(true);
            ThemeResource.SetForegroundKey(TestConnectionResult, OkColorKey);
            TestConnectionResult.Text = "This device has been forgotten — the master password will be required next launch.";
        }
        catch (Exception ex)
        {
            // Called from an async void click handler, where anything escaping terminates the app.
            ForgetDeviceError.Text = $"Couldn't forget this device: {ex.Message}";
            ForgetDeviceError.IsVisible = true;
        }
        finally
        {
            BitwardenForgetDeviceButton.IsEnabled = true;
        }
    }

    /// <summary>Opens <see cref="KeePassPairingDialog"/> to run a real SRP pairing handshake against KeePassRPC (issue #120), then refreshes the status line to reflect the result.</summary>
    private async void KeePassPair_Click(object? sender, RoutedEventArgs e)
    {
        if (!int.TryParse(KeePassPortBox.Text, out var port) || port <= 0)
        {
            ThemeResource.SetForegroundKey(TestConnectionResult, FailColorKey);
            TestConnectionResult.Text = "Enter a valid port number first.";
            return;
        }

        var pairingStore = App.Services?.GetService<KeePassPairingStore>();
        if (pairingStore is null)
        {
            ThemeResource.SetForegroundKey(TestConnectionResult, FailColorKey);
            TestConnectionResult.Text = "KeePass pairing isn't available in this running instance.";
            return;
        }

        var clientLogger = App.Services?.GetService<ILogger<KeePassRpcClient>>() ?? NullLogger<KeePassRpcClient>.Instance;

        KeePassPairButton.IsEnabled = false;
        try
        {
            var dialog = new KeePassPairingDialog(port, pairingStore, clientLogger);
            var paired = await dialog.ShowDialog<bool>(this).ConfigureAwait(true);
            if (paired)
            {
                ThemeResource.SetForegroundKey(TestConnectionResult, OkColorKey);
                TestConnectionResult.Text = "Paired successfully.";
            }
        }
        finally
        {
            KeePassPairButton.IsEnabled = true;
        }
    }

    /// <summary>Removes the persisted KeePassRPC pairing, if one exists.</summary>
    private async void KeePassForgetPairing_Click(object? sender, RoutedEventArgs e)
    {
        var pairingStore = App.Services?.GetService<KeePassPairingStore>();
        if (pairingStore is null)
        {
            ThemeResource.SetForegroundKey(TestConnectionResult, FailColorKey);
            TestConnectionResult.Text = "Nothing to forget — KeePass pairing isn't available in this running instance.";
            return;
        }

        KeePassForgetPairingButton.IsEnabled = false;
        try
        {
            await pairingStore.RemoveAsync().ConfigureAwait(true);
            ThemeResource.SetForegroundKey(TestConnectionResult, OkColorKey);
            TestConnectionResult.Text = "Pairing forgotten — use Pair with KeePass… again to reconnect.";
        }
        finally
        {
            KeePassForgetPairingButton.IsEnabled = true;
        }
    }

    private void Save_Click(object? sender, RoutedEventArgs e)
    {
        App.Settings.VaultProvider = ProviderCombo.SelectedIndex switch
        {
            1 => KeePassVault.VaultId,
            2 => BitwardenVault.VaultId,
            _ => VaultRegistry.NoneId,
        };
        if (int.TryParse(KeePassPortBox.Text, out var port) && port > 0)
            App.Settings.Set(KeePassVault.Port, port);
        if (!string.IsNullOrWhiteSpace(BitwardenUrlBox.Text))
            App.Settings.Set(BitwardenVault.BaseUrl, BitwardenUrlBox.Text.Trim());

        App.Settings.Save();
        Close();
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Checks reachability (and, for Bitwarden, unlocked-state) directly against whatever's currently
    /// typed in the field — not necessarily saved yet — so a user can verify before committing.
    /// Neither <c>KeePassProvider</c> nor <c>BitwardenProvider</c> (both <c>internal</c> to
    /// <c>PolyTerm.Engine</c>) is reachable from here, so this deliberately re-implements each
    /// provider's own <c>IsAvailableAsync</c> check byte-for-byte rather than exposing them — this is
    /// diagnostic-only, not a substitute for a real in-app unlock flow (which neither provider has at
    /// all; see the follow-up issue filed alongside this).
    /// </summary>
    private async void TestConnection_Click(object? sender, RoutedEventArgs e)
    {
        TestConnectionButton.IsEnabled = false;
        TestConnectionResult.Foreground = null;
        TestConnectionResult.Text = "Checking…";

        try
        {
            var (ok, message) = ProviderCombo.SelectedIndex == 1
                ? await CheckKeePassAsync().ConfigureAwait(true)
                : await CheckBitwardenAsync(verifyWithServer: true).ConfigureAwait(true);

            ThemeResource.SetForegroundKey(TestConnectionResult, ok ? OkColorKey : FailColorKey);
            TestConnectionResult.Text = message;
        }
        finally
        {
            TestConnectionButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// Checks the port typed in the window with <see cref="KeePassStatusChecker"/>, the same check the status
    /// bar's vault item uses (issue #487).
    /// </summary>
    private async Task<(bool Ok, string Message)> CheckKeePassAsync()
    {
        if (!int.TryParse(KeePassPortBox.Text, out var port) || port <= 0)
            return (false, "Enter a valid port number first.");

        var checker = App.Services?.GetService<KeePassStatusChecker>();
        if (checker is null)
            return (false, "KeePass pairing isn't available in this running instance.");

        var status = await checker.CheckAsync(port).ConfigureAwait(false);
        return status.State switch
        {
            KeePassConnectionState.Connected => (true, $"Paired and reachable, with the database {status.DatabaseName} open."),
            KeePassConnectionState.DatabaseLocked => (false, "Paired and reachable, but no database is open in KeePass, or it's locked."),
            KeePassConnectionState.NotPaired => (false, "Not paired yet — use Pair with KeePass…"),
            KeePassConnectionState.PairingRejected => (false, "Paired, but KeePass rejected re-authentication — the pairing may have been revoked. Try Pair with KeePass… again."),
            _ => (false, $"Not reachable — is KeePass running with the RPC plugin on port {port}? ({status.Error})"),
        };
    }

    /// <summary>
    /// If Bitwarden is already the active saved provider, reports the real, live session status from
    /// <see cref="BitwardenApiClient"/> (issue #78 — logging in/unlocking now happens entirely through
    /// this class, no external <c>bw serve</c> daemon anymore). When <paramref name="verifyWithServer"/> is
    /// true (an explicit Refresh Status click, issue #500), an unlocked session is verified against the
    /// server so an expired or revoked token is refreshed or detected instead of reporting "unlocked".
    /// Otherwise falls back to a raw reachability check against whatever URL is currently typed — a
    /// self-hosted Vaultwarden's <c>prelogin</c> endpoint always answers 200 without confirming or denying
    /// an account exists (avoids email enumeration), so it's a safe, harmless probe for "is this even a
    /// vault server".
    /// </summary>
    private async Task<(bool Ok, string Message)> CheckBitwardenAsync(bool verifyWithServer)
    {
        var client = App.Services?.GetService<BitwardenApiClient>();
        if (client is not null)
            return await DescribeBitwardenClientAsync(client, verifyWithServer).ConfigureAwait(false);

        var baseUrl = BitwardenUrlBox.Text?.Trim();
        if (string.IsNullOrEmpty(baseUrl))
            return (false, "Enter a base URL first.");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var resp = await http.PostAsJsonAsync(
                $"{baseUrl.TrimEnd('/')}/identity/accounts/prelogin",
                new { email = "polyterm-reachability-check@example.invalid" }).ConfigureAwait(false);
            return resp.IsSuccessStatusCode
                ? (true, "Server is reachable. Save and restart, then use Log In / Unlock to sign in.")
                : (false, $"Server responded with {(int)resp.StatusCode} — check the URL.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, "Not reachable — check the URL.");
        }
    }

    /// <summary>Describes an active <see cref="BitwardenApiClient"/>'s status for the settings line, optionally verifying an unlocked session with the server (issue #500).</summary>
    internal static async Task<(bool Ok, string Message)> DescribeBitwardenClientAsync(
        BitwardenApiClient client, bool verifyWithServer, CancellationToken ct = default)
    {
        var check = verifyWithServer
            ? await client.VerifySessionAsync(ct).ConfigureAwait(false)
            : new BitwardenSessionCheck(client.CheckStatus());

        if (check.Error is not null)
            return (false, check.Error);

        return check.Status switch
        {
            BitwardenAuthStatus.Unlocked => (true, "Logged in — the vault is unlocked."),
            BitwardenAuthStatus.Locked => (false, "Logged in earlier this session, but locked — use Log In / Unlock to re-enter your master password."),
            _ => (false, "Not logged in yet — use Log In / Unlock."),
        };
    }
}
