using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.App.Views;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="VaultSettingsWindow"/> (issue #73's GUI on-switch for the external vaults), which builds its
/// list and each vault's panel from the vault definitions (issue #646). Deliberately never exercises
/// <c>Save_Click</c> — it calls the real <see cref="App.Settings"/>.Save(), which writes the real per-user
/// settings.json on disk with no test-isolation seam (matching this file's own
/// <see cref="AppSettingsTestCollection"/> convention).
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

    /// <summary>The window as on Windows, which offers every vault, wherever the tests run.</summary>
    private static VaultSettingsWindow NewWindow() => new(VaultRegistry.All, p => p == OSPlatform.Windows);

    /// <summary>Issue #503: KeePass isn't offered here, so a saved KeePass choice shows KeePassXC's note.</summary>
    [AvaloniaTheory]
    [InlineData("OSX")]
    [InlineData("LINUX")]
    public void ASavedKeePassChoice_SelectsKeePassXc_WhereKeePassIsNotOffered(string platform)
    {
        App.Settings.VaultProvider = "keepass";
        try
        {
            var window = new VaultSettingsWindow(VaultRegistry.All, p => p == OSPlatform.Create(platform));
            var combo = window.FindControl<ComboBox>("ProviderCombo")!;

            ((IEnumerable<string>)combo.ItemsSource!).Should().Equal("None (OS keychain only)", "KeePassXC", "Bitwarden");
            combo.SelectedIndex.Should().Be(1);
            ShownPanels(window).Should().Equal(true, false);
            App.Settings.VaultProvider.Should().Be("keepass", "nothing changes until Save");
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaTheory]
    [InlineData("keepass.docs", "https://github.com/pipedream-studios/PolyTerm/blob/main/docs/keepass.md")]
    [InlineData("keepassxc.docs", "https://github.com/pipedream-studios/PolyTerm/blob/main/docs/keepassxc.md")]
    public void EachKeePassNote_LinksToItsSetUpGuide(string name, string url)
    {
        var window = NewWindow();

        Named<HyperlinkButton>(window, name).NavigateUri.Should().Be(new Uri(url));
    }

    /// <summary>A control the window made in code, by name.</summary>
    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetLogicalDescendants().OfType<T>().Single(c => c.Name == name);

    private static bool Has(Window window, string name) =>
        window.GetLogicalDescendants().OfType<Control>().Any(c => c.Name == name);

    /// <summary>Which vault panels show, in the order of the list after "None".</summary>
    private static IEnumerable<bool> ShownPanels(Window window) =>
        window.FindControl<Panel>("VaultPanels")!.Children.Select(c => c.IsVisible);

    private static void Click(Window window, string name) =>
        Named<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void Constructor_PopulatesFieldsFromCurrentSettings_WhenKeePassIsSelected()
    {
        App.Settings.VaultProvider = "keepass";
        App.Settings.Set(KeePassVault.Port, 12345);
        try
        {
            var window = NewWindow();

            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex.Should().Be(1);
            Named<TextBox>(window, "keepass.port").Text.Should().Be("12345");
            ShownPanels(window).Should().Equal(true, false, false);
            Has(window, "keepass.pair").Should().BeTrue("pairing works without save and restart, unlike Bitwarden's log-in");
            Has(window, "keepass.forgetPairing").Should().BeTrue();
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue();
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
            var window = NewWindow();

            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex.Should().Be(3);
            Named<TextBox>(window, "bitwarden.baseUrl").Text.Should().Be("http://localhost:9999");
            ShownPanels(window).Should().Equal(false, false, true);
            Has(window, "bitwarden.logIn").Should().BeTrue();
            Has(window, "bitwarden.forgetDevice").Should().BeTrue();
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void Constructor_ShowsNoVaultPanel_WhenNoProviderIsSelected()
    {
        App.Settings.VaultProvider = "None";
        try
        {
            var window = NewWindow();

            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex.Should().Be(0);
            ShownPanels(window).Should().Equal(false, false, false);
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeFalse("nothing to test when the OS keychain — which has no reachability concept — is the only thing selected");
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void BitwardenButtons_AreOnlyOffered_WhenBitwardenIsTheSavedChoice()
    {
        App.Settings.VaultProvider = "keepass";
        try
        {
            var window = NewWindow();

            Has(window, "bitwarden.logIn").Should().BeFalse("its client isn't registered until saved and restarted");
            Has(window, "bitwarden.forgetDevice").Should().BeFalse();
        }
        finally { RestoreSettings(); }
    }

    [AvaloniaFact]
    public void ChangingProviderSelection_ShowsTheMatchingPanel()
    {
        try
        {
            var window = NewWindow();
            var combo = window.FindControl<ComboBox>("ProviderCombo")!;

            combo.SelectedIndex = 1;
            ShownPanels(window).Should().Equal(true, false, false);
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue();

            combo.SelectedIndex = 3;
            ShownPanels(window).Should().Equal(false, false, true);
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeTrue();

            combo.SelectedIndex = 0;
            ShownPanels(window).Should().Equal(false, false, false);
            window.FindControl<StackPanel>("TestConnectionPanel")!.IsVisible.Should().BeFalse();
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

            var window = NewWindow();
            var closeTcs = new TaskCompletionSource();
            window.Closed += (_, _) => closeTcs.TrySetResult();
            window.Show(owner);

            // Change the selection without saving — Cancel must discard it.
            window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 3;

            var cancelButton = window.GetVisualDescendants().OfType<Button>().First(b => b.Content?.ToString() == "Cancel");
            cancelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            closeTcs.Task.IsCompleted.Should().BeTrue();
            App.Settings.VaultProvider.Should().Be("keepass", "Cancel must not persist the changed selection");
        }
        finally { RestoreSettings(); }
    }

    /// <summary>Issue #367: a keychain failure used to escape the async void click handler. It must be shown, not reported as success.</summary>
    [AvaloniaFact]
    public async Task AButtonThatThrows_ShowsTheErrorInsteadOfThrowing()
    {
        var window = NewWindow();
        var button = new Button();

        await window.RunAsync(new VaultWindowAction("x", "Forget This Device",
            () => throw new InvalidOperationException("keychain broke")) { Failure = "Couldn't forget this device" }, button);

        var error = window.FindControl<TextBlock>("ActionError")!;
        error.IsVisible.Should().BeTrue();
        error.Text.Should().Be("Couldn't forget this device: keychain broke");
        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().BeNullOrEmpty("a failure must not be reported as success");
        button.IsEnabled.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task AButtonThatSucceeds_ClearsAnEarlierErrorAndSaysSo()
    {
        var window = NewWindow();
        await window.RunAsync(new VaultWindowAction("x", "Pair…", () => throw new InvalidOperationException("broke")));
        window.FindControl<TextBlock>("ActionError")!.Text.Should().Be("Pair failed: broke");

        await window.RunAsync(new VaultWindowAction("x", "Pair…",
            () => Task.FromResult<VaultReport?>(new VaultReport(true, "Done."))));

        window.FindControl<TextBlock>("ActionError")!.IsVisible.Should().BeFalse();
        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Be("Done.");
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
        var window = NewWindow();
        window.IsStatusPollingActive.Should().BeFalse("a constructed-but-never-shown window must not poll");

        window.Show();
        window.IsStatusPollingActive.Should().BeTrue("polling starts once the window is opened");

        window.Close();
        window.IsStatusPollingActive.Should().BeFalse("closing disposes the timer");
    }

    /// <summary>Issue #646: a new vault shows up with no edits to the window.</summary>
    [AvaloniaFact]
    public async Task AnotherVault_GetsItsNoteSettingsButtonsAndStatusFromItsDefinition()
    {
        var window = new VaultSettingsWindow([KeePassVault.Instance, new ExampleVault()], p => p == OSPlatform.Windows);
        var combo = window.FindControl<ComboBox>("ProviderCombo")!;

        ((IEnumerable<string>)combo.ItemsSource!).Should().Equal("None (OS keychain only)", "KeePass", "Example");
        combo.SelectedIndex = 2;

        ShownPanels(window).Should().Equal(false, true);
        window.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text)
            .Should().Contain("Turn the example on.").And.Contain("Folder");
        var box = Named<TextBox>(window, "example.folder");
        box.Text.Should().Be("vault");

        Click(window, "example.hello");
        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Be("Hello.");

        box.Text = " typed ";
        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var result = await WaitForResultAsync(window);
        result.Should().Be("typed, asked by the user");
    }

    [AvaloniaFact]
    public void AVaultForAnotherPlatform_IsNotOffered()
    {
        var window = new VaultSettingsWindow([new ExampleVault(OSPlatform.Create("NOWHERE"))]);

        ((IEnumerable<string>)window.FindControl<ComboBox>("ProviderCombo")!.ItemsSource!)
            .Should().Equal("None (OS keychain only)");
    }

    [Fact]
    public void AVaultSetting_KeepsItsValue_WhenWhatIsTypedIsNotOne()
    {
        var settings = new AppSettings();

        KeePassVault.Port.Store(settings, "2345");
        KeePassVault.Port.Store(settings, "not a port");
        KeePassVault.Port.Store(settings, "-1");
        BitwardenVault.BaseUrl.Store(settings, "  http://example.invalid  ");
        BitwardenVault.BaseUrl.Store(settings, "   ");

        KeePassVault.Port.Format(settings).Should().Be("2345");
        BitwardenVault.BaseUrl.Format(settings).Should().Be("http://example.invalid");
    }

    private sealed class ExampleVault(params OSPlatform[] platforms) : VaultDefinition
    {
        private static VaultSetting<string> Folder { get; } = new("example", "folder", () => "vault")
        {
            Label = "Folder",
            Parser = (string text, out string folder) =>
            {
                folder = text.Trim();
                return folder.Length > 0;
            },
        };

        public override string Id => "example";

        public override string DisplayName => "Example";

        public override IReadOnlyList<OSPlatform> Platforms { get; } =
            platforms.Length > 0 ? platforms : [OSPlatform.Windows, OSPlatform.OSX, OSPlatform.Linux];

        public override string SetupNote => "Turn the example on.";

        public override IReadOnlyList<VaultSetting> Settings { get; } = [Folder];

        public override void AddProvider(IServiceCollection services, AppSettings settings) =>
            throw new NotSupportedException();

        public override ActiveVault Activate(IServiceProvider services, AppSettings settings) =>
            throw new NotSupportedException();

        public override IReadOnlyList<VaultWindowAction> WindowActions(VaultWindowContext context) =>
            [new("example.hello", "Say Hello", () => Task.FromResult<VaultReport?>(new VaultReport(true, "Hello.")))];

        public override Task<VaultReport> CheckWindowAsync(VaultWindowContext context, bool verify)
        {
            context.TryRead(Folder, out var typed);
            return Task.FromResult(new VaultReport(true, $"{typed}, asked by the {(verify ? "user" : "poll")}"));
        }
    }

    private static async Task<string> WaitForResultAsync(Window window, int seconds = 5)
    {
        var resultText = window.FindControl<TextBlock>("TestConnectionResult")!;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (resultText.Text is null or "" or "Checking…" && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        return resultText.Text ?? "";
    }

    /// <summary>
    /// Real local HTTP server (no mocking) so Test Connection's diagnostic logic is verified against
    /// actual request/response bytes, matching this repo's general testing convention. Starts the
    /// listener first (so its port is known before the window/fields are configured), triggers Test
    /// Connection, and polls for a result.
    /// </summary>
    private static async Task<string> TestConnectionAgainstFakeServerAsync(int statusCode, string body)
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

        var window = NewWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 3;
        Named<TextBox>(window, "bitwarden.baseUrl").Text = $"http://localhost:{port}";

        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var result = await WaitForResultAsync(window);

        await serveTask;
        listener.Stop();
        return result;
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
    /// before ever saving+restarting with Bitwarden enabled: a raw reachability probe against
    /// whatever URL is typed, via the vault server's own <c>prelogin</c> endpoint - which always
    /// answers 200 regardless of whether the account exists (avoids email enumeration), making it a
    /// safe, harmless "is this even a vault server" check.
    /// </summary>
    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsReachable_WhenPreloginSucceeds()
    {
        var result = await TestConnectionAgainstFakeServerAsync(
            200, """{"kdf":0,"kdfIterations":600000,"kdfMemory":null,"kdfParallelism":null}""");

        result.Should().Contain("reachable");
    }

    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsServerError_WhenPreloginFails()
    {
        var result = await TestConnectionAgainstFakeServerAsync(500, "");

        result.Should().Contain("500");
    }

    [AvaloniaFact]
    public async Task TestConnection_Bitwarden_ReportsUnreachable_WhenNothingIsListening()
    {
        // 127.0.0.1, not localhost: GetFreeTcpPort only proves the port is free on IPv4 loopback, and
        // "localhost" makes HttpClient try ::1 first and then 127.0.0.1. On Windows a refused loopback
        // connect isn't instant (the stack retries the SYN), so two attempts ate most of the budget (#312).
        var unusedPort = GetFreeTcpPort(); // freed immediately — guaranteed nothing is listening there
        var window = NewWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 3;
        Named<TextBox>(window, "bitwarden.baseUrl").Text = $"http://127.0.0.1:{unusedPort}";

        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // The check's HttpClient gives up after 3s, but that timeout doesn't cover everything before the request
        // starts (first-use HttpClient/proxy setup on a cold Windows runner), so the deadline is well past 3s: it
        // only bounds how long a real hang takes to fail (#312).
        var result = await WaitForResultAsync(window, seconds: 15);

        result.Should().Contain("Not reachable");
    }

    /// <summary>
    /// No DI container is built in this headless-test context — <c>App.Services</c> is null, so
    /// <c>KeePassPairingStore</c> isn't reachable. The SRP handshake itself is covered independently by
    /// <c>KeePassRpcClientTests</c> against a real fake WebSocket server.
    /// </summary>
    [AvaloniaFact]
    public async Task TestConnection_KeePass_ReportsUnavailable_WhenNoDiContainerIsBuilt()
    {
        var window = NewWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        Named<TextBox>(window, "keepass.port").Text = "12546";

        window.FindControl<Button>("TestConnectionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var result = await WaitForResultAsync(window);

        result.Should().Contain("isn't available in this running instance");
    }

    [AvaloniaTheory]
    [InlineData("keepass.pair")]
    [InlineData("keepass.forgetPairing")]
    public async Task KeePassButtons_ReportUnavailable_WhenNoDiContainerIsBuilt(string button)
    {
        var window = NewWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        Named<TextBox>(window, "keepass.port").Text = "12546";

        Click(window, button);
        var result = await WaitForResultAsync(window);

        result.Should().Contain("isn't available in this running instance");
    }

    [AvaloniaFact]
    public void KeePassPair_AsksForAPort_WhenWhatIsTypedIsNotOne()
    {
        var window = NewWindow();
        window.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        Named<TextBox>(window, "keepass.port").Text = "abc";

        Click(window, "keepass.pair");

        window.FindControl<TextBlock>("TestConnectionResult")!.Text.Should().Be("Enter a valid port number first.");
    }

    /// <summary>Issue #500: Refresh Status in Vault Provider used to only read in-memory status, wrongly showing "unlocked" after the server expired the session.</summary>
    [Fact]
    public async Task DescribeClientAsync_WhenVerifyingWithServer_DetectsExpiredSessionAndServerErrors()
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
            var (okOn503, msgOn503) = await BitwardenVault.DescribeClientAsync(client, verify: true, TestContext.Current.CancellationToken);
            okOn503.Should().BeFalse();
            msgOn503.Should().Contain("Could not reach");
            client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);

            // Server 401 + refused refresh: locks the vault and reports locked, never "unlocked".
            revisionStatus = 401;
            var (okOn401, msgOn401) = await BitwardenVault.DescribeClientAsync(client, verify: true, TestContext.Current.CancellationToken);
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
