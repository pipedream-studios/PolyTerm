using System.Net;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.App.Views;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="VaultSettingsWindow"/> (issue #73's GUI on-switch for the KeePass/Bitwarden
/// providers). Deliberately never exercises <c>Save_Click</c> — it calls the real
/// <see cref="App.Settings"/>.Save(), which writes the real per-user settings.json on disk with no
/// test-isolation seam (matching this file's own <see cref="AppSettingsTestCollection"/> convention:
/// every existing test that touches <see cref="App.Settings"/> mutates the in-memory singleton only,
/// never calls <c>.Save()</c>). Covers the read side (populating from current settings) and the pure
/// UI toggle (provider selection showing/hiding the matching options panel) instead.
/// </summary>
[Collection("AppSettings")]
public sealed class VaultSettingsWindowTests
{
    private readonly string _originalProvider;
    private readonly int _originalKeePassPort;
    private readonly string _originalBitwardenUrl;

    public VaultSettingsWindowTests()
    {
        _originalProvider = App.Settings.VaultProvider;
        _originalKeePassPort = App.Settings.Get(KeePassVault.Port);
        _originalBitwardenUrl = App.Settings.Get(BitwardenVault.BaseUrl);
    }

    private void RestoreSettings()
    {
        App.Settings.VaultProvider = _originalProvider;
        App.Settings.Set(KeePassVault.Port, _originalKeePassPort);
        App.Settings.Set(BitwardenVault.BaseUrl, _originalBitwardenUrl);
    }

    [AvaloniaFact]
    public void Constructor_PopulatesFieldsFromCurrentSettings_WhenKeePassIsSelected()
    {
        App.Settings.VaultProvider = "keepass";
        App.Settings.Set(KeePassVault.Port, 12345);
        try
        {
            var window = new VaultSettingsWindow();

            var combo = window.FindControl<ComboBox>("ProviderCombo");
            combo!.SelectedIndex.Should().Be(1, "KeePass is index 1 in the ComboBox");

            var portBox = window.FindControl<TextBox>("KeePassPortBox");
            portBox!.Text.Should().Be("12345");

            var keePassPanel = window.FindControl<StackPanel>("KeePassPanel");
            keePassPanel!.IsVisible.Should().BeTrue("the KeePass options panel must be visible when KeePass is the current provider");
            window.FindControl<Button>("KeePassPairButton")!.IsVisible.Should().BeTrue(
                "pairing works immediately without save+restart, unlike Bitwarden's login button");
            window.FindControl<Button>("KeePassForgetPairingButton")!.IsVisible.Should().BeTrue();

            var bitwardenPanel = window.FindControl<StackPanel>("BitwardenPanel");
            bitwardenPanel!.IsVisible.Should().BeFalse();

            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue("Test Connection is offered for any real provider, not just None");
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void Constructor_PopulatesFieldsFromCurrentSettings_WhenBitwardenIsSelected()
    {
        App.Settings.VaultProvider = "bitwarden";
        App.Settings.Set(BitwardenVault.BaseUrl, "http://localhost:9999");
        try
        {
            var window = new VaultSettingsWindow();

            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex.Should().Be(2, "Bitwarden is index 2 in the ComboBox");
            window.FindControl<TextBox>("BitwardenUrlBox")!.Text.Should().Be("http://localhost:9999");
            window.FindControl<StackPanel>("BitwardenPanel")!.IsVisible.Should().BeTrue();
            window.FindControl<StackPanel>("KeePassPanel")!.IsVisible.Should().BeFalse();
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void Constructor_ShowsNeitherPanel_WhenNoProviderIsSelected()
    {
        App.Settings.VaultProvider = "None";
        try
        {
            var window = new VaultSettingsWindow();

            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex.Should().Be(0);
            window.FindControl<StackPanel>("KeePassPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("BitwardenPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeFalse("nothing to test when the OS keychain — which has no reachability concept — is the only thing selected");
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void ChangingProviderSelection_TogglesTheMatchingOptionsPanel()
    {
        try
        {
            var window = new VaultSettingsWindow();
            var combo = window.FindControl<ComboBox>("ProviderCombo")!;

            combo.SelectedIndex = 1; // KeePass
            window.FindControl<StackPanel>("KeePassPanel")!.IsVisible.Should().BeTrue();
            window.FindControl<StackPanel>("BitwardenPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue();
            window.FindControl<Button>("KeePassPairButton")!.IsVisible.Should().BeTrue();
            window.FindControl<Button>("KeePassForgetPairingButton")!.IsVisible.Should().BeTrue();

            combo.SelectedIndex = 2; // Bitwarden
            window.FindControl<StackPanel>("KeePassPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("BitwardenPanel")!.IsVisible.Should().BeTrue();
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue();
            window.FindControl<Button>("KeePassPairButton")!.IsVisible.Should().BeFalse();
            window.FindControl<Button>("KeePassForgetPairingButton")!.IsVisible.Should().BeFalse();

            combo.SelectedIndex = 0; // None
            window.FindControl<StackPanel>("KeePassPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("BitwardenPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeFalse();
            window.FindControl<Button>("KeePassPairButton")!.IsVisible.Should().BeFalse();
            window.FindControl<Button>("KeePassForgetPairingButton")!.IsVisible.Should().BeFalse();
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void ClickingCancel_ClosesWithoutTouchingSettings()
    {
        App.Settings.VaultProvider = "keepass";
        try
        {
            var owner = new Window();
            owner.Show();

            var window = new VaultSettingsWindow();
            var closeTcs = new TaskCompletionSource();
            window.Closed += (_, _) => closeTcs.TrySetResult();
            window.Show(owner);

            // Change the selection without saving — Cancel must discard it.
            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 2;

            var cancelButton = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Cancel");
            cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            closeTcs.Task.IsCompleted.Should().BeTrue();
            App.Settings.VaultProvider.Should().Be("keepass", "Cancel must not persist the changed selection");
        }
        finally { RestoreSettings(); }
    }

    /// <summary>Issue #367: a keychain failure used to escape the async void click handler. It must be shown, not reported as success.</summary>
    [AvaloniaFact]
    public async Task ForgetDevice_WhenTheKeychainFails_ShowsTheErrorInsteadOfThrowing()
    {
        var window = new VaultSettingsWindow();

        await window.ForgetDeviceAndReportAsync(() => throw new InvalidOperationException("keychain broke"));

        var error = window.FindControl<TextBlock>("ForgetDeviceError")!;
        error.IsVisible.Should().BeTrue();
        error.Text.Should().Contain("keychain broke");
        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().BeNullOrEmpty("a failure must not be reported as success");
        window.FindControl<Button>("BitwardenForgetDeviceButton")!.IsEnabled.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task ForgetDevice_WhenItSucceeds_ClearsAnEarlierErrorAndSaysSo()
    {
        var window = new VaultSettingsWindow();
        await window.ForgetDeviceAndReportAsync(() => throw new InvalidOperationException("keychain broke"));

        await window.ForgetDeviceAndReportAsync(() => Task.CompletedTask);

        window.FindControl<TextBlock>("ForgetDeviceError")!.IsVisible.Should().BeFalse();
        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Contain("has been forgotten");
    }

    /// <summary>
    /// Issue #289: the status-poll timer used to start in the constructor, so a window that was
    /// constructed but never shown (most tests in this file) kept a thread-pool timer alive after the
    /// test's headless app was torn down, and its next tick crashed the run. Polling must only run
    /// while the window is open.
    /// </summary>
    [AvaloniaFact]
    public void StatusPolling_RunsOnlyWhileTheWindowIsOpen()
    {
        var window = new VaultSettingsWindow();
        window.IsStatusPollingActive.Should().BeFalse("a constructed-but-never-shown window must not poll");

        window.Show();
        window.IsStatusPollingActive.Should().BeTrue("polling starts once the window is opened");

        window.Close();
        window.IsStatusPollingActive.Should().BeFalse("closing disposes the timer");
    }

    /// <summary>
    /// Real local HTTP server (no mocking) so Test Connection's diagnostic logic is verified against
    /// actual request/response bytes, matching this repo's general testing convention. Starts the
    /// listener first (so its port is known before the window/fields are configured), triggers Test
    /// Connection, and polls for a result.
    /// </summary>
    private static async Task<string> TestConnectionAgainstFakeServerAsync(
        int statusCode, string body, Action<VaultSettingsWindow, int> configure)
    {
        using var listener = new System.Net.HttpListener();
        var port = GetFreeTcpPort();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var serveTask = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            ctx.Response.StatusCode = statusCode;
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            // Content-Length, and no zero-length write: see FakeVaultwardenServer.RespondAsync (issue #584).
            ctx.Response.ContentLength64 = bytes.Length;
            if (bytes.Length > 0)
                await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        });

        var window = new VaultSettingsWindow();
        configure(window, port);

        var testButton = window.FindControl<Button>("TestConnectionButton")!;
        testButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var resultText = window.FindControl<TextBlock>("TestConnectionResult")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (resultText.Text is null or "" or "Checking…" && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        await serveTask;
        listener.Stop();
        return resultText.Text ?? "";
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// No <see cref="BitwardenApiClient"/> is registered in this headless-test context (no DI
    /// container built, matching every other test in this file) — the same path a real user hits
    /// before ever saving+restarting with Bitwarden enabled. CheckBitwardenAsync (issue #78's rewrite:
    /// no more <c>bw serve</c> HTTP status check) falls back to a raw reachability probe against
    /// whatever URL is typed, via the vault server's own <c>prelogin</c> endpoint - which always
    /// answers 200 regardless of whether the account exists (avoids email enumeration), making it a
    /// safe, harmless "is this even a vault server" check.
    /// </summary>
    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsReachable_WhenPreloginSucceeds()
    {
        var result = await TestConnectionAgainstFakeServerAsync(
            200, """{"kdf":0,"kdfIterations":600000,"kdfMemory":null,"kdfParallelism":null}""",
            (window, port) =>
            {
                window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 2;
                window.FindControl<TextBox>("BitwardenUrlBox")!.Text = $"http://localhost:{port}";
            });

        result.Should().Contain("reachable");
    }

    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsServerError_WhenPreloginFails()
    {
        var result = await TestConnectionAgainstFakeServerAsync(
            500, "",
            (window, port) =>
            {
                window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 2;
                window.FindControl<TextBox>("BitwardenUrlBox")!.Text = $"http://localhost:{port}";
            });

        result.Should().Contain("500");
    }

    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsUnreachable_WhenNothingIsListening()
    {
        // 127.0.0.1, not localhost: GetFreeTcpPort only proves the port is free on IPv4 loopback, and
        // "localhost" makes HttpClient try ::1 first and then 127.0.0.1. On Windows a refused loopback
        // connect isn't instant (the stack retries the SYN), so two attempts ate most of the budget (#312).
        var unusedPort = GetFreeTcpPort(); // freed immediately — guaranteed nothing is listening there
        var window = new VaultSettingsWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 2;
        window.FindControl<TextBox>("BitwardenUrlBox")!.Text = $"http://127.0.0.1:{unusedPort}";

        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // CheckBitwardenAsync's HttpClient gives up after 3s, but that timeout doesn't cover everything
        // before the request starts (first-use HttpClient/proxy setup on a cold Windows runner), so the
        // deadline is well past 3s: it only bounds how long a real hang takes to fail (#312).
        var resultText = window.FindControl<TextBlock>("TestConnectionResult")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (resultText.Text is null or "" or "Checking…" && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        resultText.Text.Should().Contain("Not reachable");
    }

    /// <summary>
    /// No DI container is built in this headless-test context (see this file's own doc comment) —
    /// <c>App.Services</c> is null, so <c>KeePassPairingStore</c> (unlike the old bare-HTTP-ping stub
    /// this replaced) isn't reachable. This is the same real path a genuinely broken/misconfigured
    /// running instance would hit, and it's the only KeePass path this harness can exercise without a
    /// live app startup — the SRP handshake itself is covered independently by
    /// <c>KeePassRpcClientTests</c> against a real fake WebSocket server.
    /// </summary>
    [AvaloniaFact]
    public async Task TestConnection_KeePass_ReportsUnavailable_WhenNoDiContainerIsBuilt()
    {
        var window = new VaultSettingsWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        window.FindControl<TextBox>("KeePassPortBox")!.Text = "12546";

        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        var resultText = window.FindControl<TextBlock>("TestConnectionResult")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (resultText.Text is null or "" or "Checking…" && DateTime.UtcNow < deadline)
            await Task.Delay(20);

        resultText.Text.Should().Contain("isn't available in this running instance");
    }

    [AvaloniaFact]
    public async Task KeePassPair_ReportsUnavailable_WhenNoDiContainerIsBuilt()
    {
        var window = new VaultSettingsWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        window.FindControl<TextBox>("KeePassPortBox")!.Text = "12546";

        window.FindControl<Button>("KeePassPairButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(20); // async void handler - give it a tick to run

        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Contain("isn't available in this running instance");
    }

    [AvaloniaFact]
    public async Task KeePassForgetPairing_ReportsUnavailable_WhenNoDiContainerIsBuilt()
    {
        var window = new VaultSettingsWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;

        window.FindControl<Button>("KeePassForgetPairingButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(20); // async void handler - give it a tick to run

        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Contain("isn't available in this running instance");
    }

    /// <summary>Issue #500: Refresh Status in Vault Provider used to only read in-memory status, wrongly showing "unlocked" after the server expired the session.</summary>
    [Fact]
    public async Task DescribeBitwardenClientAsync_WhenVerifyingWithServer_DetectsExpiredSessionAndServerErrors()
    {
        const string email = "me@example.com";
        const string password = "test-master-password";
        var stretchedKey = BitwardenCrypto.StretchKey(BitwardenCrypto.DeriveMasterKey(password, email, new BitwardenKdfConfig(0, 5, null, null)));
        var userKey = RandomNumberGenerator.GetBytes(64);
        using var aes = Aes.Create();
        aes.Key = stretchedKey[..32];
        aes.GenerateIV();
        using var enc = aes.CreateEncryptor();
        var cipher = enc.TransformFinalBlock(userKey, 0, userKey.Length);
        var macInput = new byte[aes.IV.Length + cipher.Length];
        aes.IV.CopyTo(macInput, 0);
        cipher.CopyTo(macInput, aes.IV.Length);
        var keyEnc = $"2.{Convert.ToBase64String(aes.IV)}|{Convert.ToBase64String(cipher)}|{Convert.ToBase64String(HMACSHA256.HashData(stretchedKey[32..], macInput))}";

        var port = GetFreeTcpPort();
        var revisionStatus = 200;
        var refreshStatus = 400;
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var serve = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().WaitAsync(cts.Token).ConfigureAwait(false); }
                catch { return; }
                using var r = new StreamReader(ctx.Request.InputStream);
                var body = await r.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                var (status, resp) = ctx.Request.Url!.AbsolutePath switch
                {
                    "/identity/accounts/prelogin" => (200, """{"kdf":0,"kdfIterations":5,"kdfMemory":null,"kdfParallelism":null}"""),
                    "/identity/connect/token" when body.Contains("grant_type=refresh_token") => (refreshStatus, """{"error":"invalid_grant"}"""),
                    "/identity/connect/token" => (200, $$"""{"access_token":"tok","refresh_token":"ref","Key":"{{keyEnc}}"}"""),
                    "/api/accounts/revision-date" => (revisionStatus, """{"RevisionDate":1700000000000}"""),
                    _ => (404, ""),
                };
                ctx.Response.StatusCode = status;
                var bytes = Encoding.UTF8.GetBytes(resp);
                // Content-Length, and no zero-length write: see FakeVaultwardenServer.RespondAsync (issue #584).
                ctx.Response.ContentLength64 = bytes.Length;
                if (bytes.Length > 0)
                    await ctx.Response.OutputStream.WriteAsync(bytes, cts.Token).ConfigureAwait(false);
                ctx.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        try
        {
            using var client = new BitwardenApiClient(
                new BitwardenProviderOptions { BaseUrl = $"http://localhost:{port}" },
                new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
                NullLogger<BitwardenApiClient>.Instance);
            (await client.LoginAsync(email, password, null, TestContext.Current.CancellationToken)).Success.Should().BeTrue();

            // Server 503 on verify: reports failure without locking the vault.
            revisionStatus = 503;
            var (okOn503, msgOn503) = await VaultSettingsWindow.DescribeBitwardenClientAsync(client, verifyWithServer: true, TestContext.Current.CancellationToken);
            okOn503.Should().BeFalse();
            msgOn503.Should().Contain("Could not reach");
            client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);

            // Server 401 + refused refresh: locks the vault and reports locked, never "unlocked".
            revisionStatus = 401;
            var (okOn401, msgOn401) = await VaultSettingsWindow.DescribeBitwardenClientAsync(client, verifyWithServer: true, TestContext.Current.CancellationToken);
            okOn401.Should().BeFalse();
            msgOn401.Should().Contain("locked");
            client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serve; } catch { }
        }
    }
}
