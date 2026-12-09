using System.Net;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Vault;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The status bar's vault item (issue #487): the text, colour and actions for each provider state, and when the
/// monitor checks KeePass. The item itself is in <see cref="VaultStatusItemTests"/>.
/// </summary>
public sealed class VaultStatusTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static VaultStatus Bitwarden(BitwardenAuthStatus state) => VaultStatusDescriber.Describe(new VaultStatusInput(
        "Bitwarden", "Bitwarden", state, state == BitwardenAuthStatus.Unauthenticated ? null : "me@example.com",
        "https://vault.example.com", CheckedAt: s_now))!;

    private static VaultStatus KeePass(KeePassConnectionState? state, string? database = null, string? error = null) =>
        VaultStatusDescriber.Describe(new VaultStatusInput(
            "KeePass", "KeePass",
            KeePass: state is { } s ? new KeePassStatus(s, 12546, database, error) : null,
            KeePassPort: 12546, CheckedAt: s_now))!;

    // ----- Bitwarden -----

    [Theory]
    [InlineData(BitwardenAuthStatus.Unlocked, "Bitwarden: Unlocked", VaultSeverity.Success, "vault.unlocked", VaultAction.OpenVaultProvider)]
    [InlineData(BitwardenAuthStatus.Locked, "Bitwarden: Locked", VaultSeverity.Warning, "vault.locked", VaultAction.BitwardenUnlock)]
    [InlineData(BitwardenAuthStatus.Unauthenticated, "Bitwarden: Logged out", VaultSeverity.Warning, "vault.locked", VaultAction.BitwardenLogIn)]
    public void Bitwarden_EachState_HasItsText_Colour_Icon_AndClickAction(
        BitwardenAuthStatus state, string text, VaultSeverity severity, string icon, VaultAction click)
    {
        var status = Bitwarden(state);

        status.Text.Should().Be(text);
        status.Severity.Should().Be(severity);
        status.IconId.Should().Be(icon);
        status.PrimaryAction.Should().Be(click);
        status.AccessibleName.Should().Contain(text);
    }

    [Fact]
    public void Bitwarden_Menus_OfferLockWhenUnlocked_UnlockWhenLocked_AndLogInWhenLoggedOut()
    {
        Bitwarden(BitwardenAuthStatus.Unlocked).MenuActions.Should().Equal(
            VaultAction.BitwardenLock, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        Bitwarden(BitwardenAuthStatus.Locked).MenuActions.Should().Equal(
            VaultAction.BitwardenUnlock, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        Bitwarden(BitwardenAuthStatus.Unauthenticated).MenuActions.Should().Equal(
            VaultAction.BitwardenLogIn, VaultAction.Refresh, VaultAction.OpenVaultProvider);
    }

    [Fact]
    public void Bitwarden_Tooltip_NamesTheServer_TheAccount_AndWhenItWasChecked()
    {
        var tooltip = Bitwarden(BitwardenAuthStatus.Locked).Tooltip;

        tooltip.Should().Contain("https://vault.example.com").And.Contain("me@example.com")
            .And.Contain($"Last checked {s_now.ToLocalTime():T}");
    }

    // ----- KeePass -----

    [Theory]
    [InlineData(null, "KeePass: Checking…", VaultSeverity.Neutral, "vault.locked", VaultAction.OpenVaultProvider)]
    [InlineData(KeePassConnectionState.NotPaired, "KeePass: Not paired", VaultSeverity.Warning, "vault.locked", VaultAction.KeePassPair)]
    [InlineData(KeePassConnectionState.NotRunning, "KeePass: Not running", VaultSeverity.Danger, "vault.problem", VaultAction.OpenVaultProvider)]
    [InlineData(KeePassConnectionState.PairingRejected, "KeePass: Pairing rejected", VaultSeverity.Danger, "vault.problem", VaultAction.KeePassPair)]
    [InlineData(KeePassConnectionState.DatabaseLocked, "KeePass: Locked", VaultSeverity.Warning, "vault.locked", VaultAction.OpenVaultProvider)]
    [InlineData(KeePassConnectionState.Connected, "KeePass: Connected", VaultSeverity.Success, "vault.unlocked", VaultAction.OpenVaultProvider)]
    public void KeePass_EachState_HasItsText_Colour_Icon_AndClickAction(
        KeePassConnectionState? state, string text, VaultSeverity severity, string icon, VaultAction click)
    {
        var status = KeePass(state);

        status.Text.Should().Be(text);
        status.Severity.Should().Be(severity);
        status.IconId.Should().Be(icon);
        status.PrimaryAction.Should().Be(click);
        status.AccessibleName.Should().Contain(text);
    }

    [Fact]
    public void KeePass_Menus_OfferPairingOnlyWhenItWouldHelp_AndForgetOnlyWhenPaired()
    {
        KeePass(null).MenuActions.Should().Equal(VaultAction.Refresh, VaultAction.OpenVaultProvider);
        KeePass(KeePassConnectionState.NotPaired).MenuActions.Should().Equal(
            VaultAction.KeePassPair, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        KeePass(KeePassConnectionState.PairingRejected).MenuActions.Should().Equal(
            VaultAction.KeePassPair, VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        foreach (var state in new[] { KeePassConnectionState.NotRunning, KeePassConnectionState.DatabaseLocked, KeePassConnectionState.Connected })
        {
            KeePass(state).MenuActions.Should().Equal(
                [VaultAction.KeePassForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider], state.ToString());
        }
    }

    [Fact]
    public void KeePass_Tooltip_NamesThePort_TheDatabase_AndAnyConnectionError()
    {
        KeePass(KeePassConnectionState.Connected, database: "Work").Tooltip.Should()
            .Contain("port 12546").And.Contain("Work").And.Contain("Last checked");
        KeePass(KeePassConnectionState.NotRunning, error: "Connection refused").Tooltip.Should().Contain("Connection refused");
        KeePass(null).Tooltip.Should().NotContain("Last checked", "nothing has been checked yet");
    }

    // ----- no vault, and waiting for a restart -----

    [Theory]
    [InlineData("None")]
    [InlineData("")]
    [InlineData("Something else")]
    public void NoExternalVault_HidesTheItem(string provider)
    {
        VaultStatusDescriber.Describe(new VaultStatusInput(provider, provider)).Should().BeNull();
    }

    [Theory]
    [InlineData("None", "Bitwarden", "Bitwarden: restart to use")]
    [InlineData("None", "KeePass", "KeePass: restart to use")]
    [InlineData("KeePass", "Bitwarden", "Bitwarden: restart to use")]
    [InlineData("Bitwarden", "None", "Bitwarden: restart to turn off")]
    [InlineData("KeePass", "None", "KeePass: restart to turn off")]
    public void AChangedProvider_SaysARestartIsNeeded_AndOpensVaultProvider(string active, string saved, string text)
    {
        var status = VaultStatusDescriber.Describe(new VaultStatusInput(active, saved, BitwardenAuthStatus.Unlocked))!;

        status.Text.Should().Be(text);
        status.Severity.Should().Be(VaultSeverity.Neutral);
        status.PrimaryAction.Should().Be(VaultAction.OpenVaultProvider);
        status.MenuActions.Should().Equal(VaultAction.OpenVaultProvider);
    }

    [Fact]
    public void EveryAction_HasAMenuLabel()
    {
        foreach (var action in Enum.GetValues<VaultAction>())
            VaultStatusDescriber.Label(action).Should().NotBe(action.ToString(), action.ToString());
    }

    // ----- the monitor: when KeePass is checked -----

    private sealed class FakeKeePass
    {
        public int Checks { get; private set; }
        public KeePassStatus Result { get; set; } = new(KeePassConnectionState.Connected, 12546, "Work");
        public TaskCompletionSource? Gate { get; set; }

        public async Task<KeePassStatus> CheckAsync(CancellationToken ct)
        {
            Checks++;
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            return Result;
        }
    }

    private DateTimeOffset _clock = s_now;
    private string _saved = "KeePass";

    private VaultStatusMonitor KeePassMonitor(FakeKeePass keePass) =>
        new("KeePass", () => _saved, null, keePass.CheckAsync, 12546, () => _clock, action => action());

    [Fact]
    public async Task Monitor_ChecksKeePassAtStartUp_AndShowsTheResult()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        monitor.Status!.Text.Should().Be("KeePass: Checking…");

        await monitor.StartAsync();

        keePass.Checks.Should().Be(1);
        monitor.Status!.Text.Should().Be("KeePass: Connected");
    }

    [Fact]
    public async Task Monitor_OnFocus_ChecksKeePassAtMostEvery30Seconds()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();

        _clock += TimeSpan.FromSeconds(29);
        await monitor.OnWindowActivatedAsync();
        keePass.Checks.Should().Be(1, "the start-up check was less than 30 s ago");

        _clock += TimeSpan.FromSeconds(1);
        keePass.Result = new KeePassStatus(KeePassConnectionState.NotRunning, 12546);
        await monitor.OnWindowActivatedAsync();
        keePass.Checks.Should().Be(2);
        monitor.Status!.Text.Should().Be("KeePass: Not running");
    }

    [Fact]
    public async Task Monitor_RefreshAndAFailedConnection_CheckKeePassAtOnce_WhateverTheTime()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();

        await monitor.RefreshAsync();
        await monitor.OnConnectionFailedAsync();

        keePass.Checks.Should().Be(3);
    }

    [Fact]
    public async Task Monitor_JoinsACheckAlreadyRunning_InsteadOfStartingAnother()
    {
        var keePass = new FakeKeePass { Gate = new TaskCompletionSource() };
        using var monitor = KeePassMonitor(keePass);

        var first = monitor.StartAsync();
        var second = monitor.OnConnectionFailedAsync();
        keePass.Gate.SetResult();
        await Task.WhenAll(first, second);

        keePass.Checks.Should().Be(1);
    }

    [Fact]
    public async Task Monitor_Refresh_WhileACheckIsRunning_ChecksAgainAfterIt()
    {
        // The running check may have started before the user's action, so its result could predate it.
        var keePass = new FakeKeePass { Gate = new TaskCompletionSource() };
        using var monitor = KeePassMonitor(keePass);

        var first = monitor.StartAsync();
        var refresh = monitor.RefreshAsync();
        keePass.Gate.SetResult();
        await Task.WhenAll(first, refresh);

        keePass.Checks.Should().Be(2);
    }

    // ----- the monitor: notices for changes the user didn't make (issue #488) -----

    private static KeePassStatus KeePassIn(KeePassConnectionState state) => new(state, 12546, "Work");

    [Fact]
    public async Task Notices_KeePassStoppingAndComingBack_EachGiveOneNotice_FromAutomaticChecks()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);
        await monitor.StartAsync();
        notices.Should().BeEmpty("the first check only says where things start");

        keePass.Result = KeePassIn(KeePassConnectionState.NotRunning);
        await monitor.OnConnectionFailedAsync();
        await monitor.OnConnectionFailedAsync();
        _clock += TimeSpan.FromMinutes(1);
        await monitor.OnWindowActivatedAsync();
        notices.Should().Equal(["KeePass stopped responding"], "one notice per change, not one per check");

        keePass.Result = KeePassIn(KeePassConnectionState.Connected);
        _clock += TimeSpan.FromMinutes(1);
        await monitor.OnWindowActivatedAsync();
        notices.Should().Equal("KeePass stopped responding", "KeePass is responding again");
    }

    [Fact]
    public async Task Notices_None_ForWhatARefreshFinds()
    {
        // Refresh runs after the user's own actions (pairing, forgetting, the Vault Provider window) and for
        // Refresh Status: the item already shows the result.
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);
        await monitor.StartAsync();

        keePass.Result = KeePassIn(KeePassConnectionState.DatabaseLocked);
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("KeePass: Locked");

        keePass.Result = KeePassIn(KeePassConnectionState.Connected);
        await monitor.RefreshAsync();

        notices.Should().BeEmpty();
    }

    [Fact]
    public async Task Notices_AutomaticCheckAfterARefresh_ComparesWithWhatTheRefreshFound()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);
        await monitor.StartAsync();

        keePass.Result = KeePassIn(KeePassConnectionState.DatabaseLocked);
        await monitor.RefreshAsync();
        await monitor.OnConnectionFailedAsync();
        notices.Should().BeEmpty("nothing changed since the refresh");

        keePass.Result = KeePassIn(KeePassConnectionState.Connected);
        await monitor.OnConnectionFailedAsync();
        notices.Should().Equal("KeePass database unlocked");
    }

    [Fact]
    public async Task Notices_RaisedBeforeTheStatusBarIsAttached_AreShownWhenItIs()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();
        keePass.Result = KeePassIn(KeePassConnectionState.NotRunning);
        await monitor.OnConnectionFailedAsync();

        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);
        monitor.AttachNotices(notices.Add);

        notices.Should().Equal("KeePass stopped responding");
    }

    [Theory]
    [InlineData(KeePassConnectionState.Connected, KeePassConnectionState.NotRunning, "KeePass stopped responding")]
    [InlineData(KeePassConnectionState.DatabaseLocked, KeePassConnectionState.NotRunning, "KeePass stopped responding")]
    [InlineData(KeePassConnectionState.NotRunning, KeePassConnectionState.Connected, "KeePass is responding again")]
    [InlineData(KeePassConnectionState.NotRunning, KeePassConnectionState.DatabaseLocked, "KeePass is responding again, but its database is locked")]
    [InlineData(KeePassConnectionState.Connected, KeePassConnectionState.DatabaseLocked, "KeePass database locked")]
    [InlineData(KeePassConnectionState.DatabaseLocked, KeePassConnectionState.Connected, "KeePass database unlocked")]
    [InlineData(KeePassConnectionState.Connected, KeePassConnectionState.PairingRejected, "KeePass rejected PolyTerm's pairing. Pair again to use KeePass.")]
    [InlineData(KeePassConnectionState.PairingRejected, KeePassConnectionState.Connected, "KeePass connected")]
    [InlineData(KeePassConnectionState.Connected, KeePassConnectionState.Connected, null)]
    [InlineData(KeePassConnectionState.NotRunning, KeePassConnectionState.NotRunning, null)]
    [InlineData(KeePassConnectionState.NotPaired, KeePassConnectionState.Connected, null)]
    [InlineData(KeePassConnectionState.Connected, KeePassConnectionState.NotPaired, null)]
    public void KeePassChangeNotice_SaysWhatChanged_AndNothingForPairingOrNoChange(
        KeePassConnectionState before, KeePassConnectionState after, string? notice) =>
        VaultStatusDescriber.KeePassChangeNotice(before, after).Should().Be(notice);

    [Theory]
    [InlineData(KeePassConnectionState.NotRunning,
        "KeePass isn't answering on port 12546. Start KeePass, with the KeePassRPC plugin installed, and unlock its database. Then choose Retry.")]
    [InlineData(KeePassConnectionState.DatabaseLocked, "KeePass has no open database. Open or unlock it in KeePass, then choose Retry.")]
    [InlineData(KeePassConnectionState.NotPaired, null)]
    [InlineData(KeePassConnectionState.PairingRejected, null)]
    [InlineData(KeePassConnectionState.Connected, null)]
    public void KeePassRetryPrompt_OnlyForWhatPolyTermCantFixItself(KeePassConnectionState state, string? prompt) =>
        VaultStatusDescriber.KeePassRetryPrompt(state, 12546).Should().Be(prompt);

    [Theory]
    [InlineData(BitwardenAutoUnlockResult.Unlocked, "Bitwarden unlocked automatically")]
    [InlineData(BitwardenAutoUnlockResult.ServerUnavailable, "Bitwarden couldn't unlock automatically: the vault server isn't available")]
    [InlineData(BitwardenAutoUnlockResult.Refused, "Bitwarden couldn't unlock automatically: the saved login has expired. Log in again.")]
    [InlineData(BitwardenAutoUnlockResult.Unreadable, "Bitwarden couldn't unlock automatically: the saved login is unreadable. Log in again.")]
    [InlineData(BitwardenAutoUnlockResult.NothingToTry, null)]
    [InlineData(BitwardenAutoUnlockResult.AlreadyUnlocked, null)]
    public async Task Notices_AutoUnlock_SaysHowItWent_UnlessThereWasNothingToTry(BitwardenAutoUnlockResult result, string? notice)
    {
        using var monitor = new VaultStatusMonitor("Bitwarden", () => "Bitwarden", null, null, 0, () => _clock, action => action());
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);

        await monitor.ReportAutoUnlockAsync(Task.FromResult(result));

        if (notice is null) notices.Should().BeEmpty();
        else notices.Should().Equal(notice);
    }

    [Fact]
    public async Task Notices_AutoUnlockThatThrows_SaysWhy()
    {
        using var monitor = new VaultStatusMonitor("Bitwarden", () => "Bitwarden", null, null, 0, () => _clock, action => action());
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);

        await monitor.ReportAutoUnlockAsync(Task.FromException<BitwardenAutoUnlockResult>(new InvalidOperationException("keychain broke")));

        notices.Should().Equal("Bitwarden couldn't unlock automatically: keychain broke");
    }

    [Fact]
    public async Task Monitor_ReadsACheckThatThrows_AsNotRunning()
    {
        using var monitor = new VaultStatusMonitor("KeePass", () => "KeePass", null,
            _ => throw new InvalidOperationException("boom"), 12546, () => _clock, action => action());

        await monitor.StartAsync();

        monitor.Status!.Text.Should().Be("KeePass: Not running");
        monitor.Status.Tooltip.Should().Contain("boom");
    }

    [Fact]
    public async Task Monitor_NeverChecksKeePass_WhenItIsntTheActiveProvider()
    {
        var keePass = new FakeKeePass();
        _saved = "None";
        using var monitor = new VaultStatusMonitor("None", () => _saved, null, keePass.CheckAsync, 12546, () => _clock, action => action());

        await monitor.StartAsync();
        await monitor.RefreshAsync();
        await monitor.OnConnectionFailedAsync();

        keePass.Checks.Should().Be(0);
        monitor.HasStatus.Should().BeFalse();
    }

    [Fact]
    public async Task Monitor_ShowsAPendingRestart_OnceSettingsChange_WhenTheWindowRegainsFocus()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();

        _saved = "Bitwarden";
        await monitor.OnWindowActivatedAsync();

        monitor.Status!.Text.Should().Be("Bitwarden: restart to use");
    }

    // ----- The credential picker (issue #491) -----

    [Theory]
    [InlineData(BitwardenAuthStatus.Unlocked, null)]
    [InlineData(BitwardenAuthStatus.Locked, VaultAction.BitwardenUnlock)]
    [InlineData(BitwardenAuthStatus.Unauthenticated, VaultAction.BitwardenLogIn)]
    public void PickerAction_ForBitwarden_IsUnlockOrLogIn_AndNoneWhenUnlocked(BitwardenAuthStatus state, VaultAction? action) =>
        VaultStatusDescriber.PickerAction(Bitwarden(state)).Should().Be(action);

    [Theory]
    [InlineData(null, null)]
    [InlineData(KeePassConnectionState.NotPaired, VaultAction.KeePassPair)]
    [InlineData(KeePassConnectionState.PairingRejected, VaultAction.KeePassPair)]
    [InlineData(KeePassConnectionState.NotRunning, VaultAction.Refresh)]
    [InlineData(KeePassConnectionState.DatabaseLocked, VaultAction.Refresh)]
    [InlineData(KeePassConnectionState.Connected, null)]
    public void PickerAction_ForKeePass_IsPair_OrCheckAgainForWhatsFixedInKeePass(KeePassConnectionState? state, VaultAction? action) =>
        VaultStatusDescriber.PickerAction(KeePass(state, "Work")).Should().Be(action);

    [Fact]
    public void PickerLabel_IsTheMenusText_ButCheckAgainForRefresh()
    {
        VaultStatusDescriber.PickerLabel(VaultAction.Refresh).Should().Be("Check Again");
        VaultStatusDescriber.PickerLabel(VaultAction.BitwardenUnlock).Should().Be("Unlock…");
        VaultStatusDescriber.PickerLabel(VaultAction.KeePassPair).Should().Be("Pair with KeePass…");
    }

    [Theory]
    [InlineData("Bitwarden", "bitwarden")]
    [InlineData("KeePass", "keepass")]
    [InlineData("None", null)]
    [InlineData(null, null)]
    public void ProviderIdFor_IsTheRegisteredProvidersId(string? provider, string? id) =>
        VaultStatusDescriber.ProviderIdFor(provider).Should().Be(id);

    [Fact]
    public async Task Monitor_ProviderStatus_IsTheVaultsOwnState_EvenWhileARestartIsPending()
    {
        var keePass = new FakeKeePass();
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();

        _saved = "None";
        monitor.Update();

        monitor.Status!.Text.Should().Be("KeePass: restart to turn off");
        monitor.ProviderStatus!.Text.Should().Be("KeePass: Connected");
        monitor.ProviderId.Should().Be("keepass");
    }

    [Fact]
    public void Monitor_ProviderStatus_IsNull_WithNoExternalVault()
    {
        _saved = "Bitwarden";
        using var monitor = new VaultStatusMonitor("None", () => _saved, null, null, 0, () => _clock, action => action());

        monitor.Status!.Text.Should().Be("Bitwarden: restart to use");
        monitor.ProviderStatus.Should().BeNull();
        monitor.ProviderId.Should().BeNull();
    }

    [Fact]
    public void Monitor_ForBitwarden_ReadsTheClientsState()
    {
        using var client = new BitwardenApiClient(
            new BitwardenProviderOptions { BaseUrl = "https://vault.example.com" },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);
        using var monitor = new VaultStatusMonitor("Bitwarden", () => "Bitwarden", client, null, 0, () => _clock, action => action());

        monitor.Bitwarden.Should().BeSameAs(client);
        monitor.Status!.Text.Should().Be("Bitwarden: Logged out");
        monitor.Status.Tooltip.Should().Contain("https://vault.example.com");
    }

    // ----- Bitwarden session verification on Refresh (issue #500) -----

    [Fact]
    public async Task Monitor_Refresh_VerifiesBitwardenSession_AndLocksWhenServerRefusesRefresh()
    {
        using var server = new MiniBitwardenServer();
        using var client = new BitwardenApiClient(
            new BitwardenProviderOptions { BaseUrl = server.BaseUrl },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);
        using var monitor = new VaultStatusMonitor("Bitwarden", () => "Bitwarden", client, null, 0, () => _clock, action => action());

        (await client.LoginAsync(MiniBitwardenServer.Email, MiniBitwardenServer.Password, null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");

        // Expire the access token while allowing refresh: Refresh Status refreshes silently and stays Unlocked.
        server.RequiredAccessToken = "refreshed-token";
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");

        // Now revoke the session so refresh is refused: Refresh Status detects it and transitions to Locked.
        server.RequiredAccessToken = "never-matches";
        server.RefreshStatusCode = (int)HttpStatusCode.BadRequest;
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Locked");
    }

    /// <summary>Minimal local HTTP server for Bitwarden login/refresh/revision-date in status-bar tests (issue #500).</summary>
    private sealed class MiniBitwardenServer : IDisposable
    {
        public const string Email = "me@example.com";
        public const string Password = "test-master-password";
        private static readonly BitwardenKdfConfig Kdf = new(0, 5, null, null);

        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly string _tokenBody;

        public string BaseUrl { get; }
        public string? RequiredAccessToken { get; set; }
        public int RefreshStatusCode { get; set; } = 200;

        public MiniBitwardenServer()
        {
            var port = GetFreeTcpPort();
            BaseUrl = $"http://localhost:{port}";
            _tokenBody = $$"""{"access_token":"initial-token","refresh_token":"initial-refresh","Key":"{{BuildKeyEncString()}}"}""";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or HttpListenerException)
                {
                    return;
                }

                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync(_cts.Token).ConfigureAwait(false);
                var (status, response) = ctx.Request.Url!.AbsolutePath switch
                {
                    "/identity/accounts/prelogin" => (200, """{"kdf":0,"kdfIterations":5,"kdfMemory":null,"kdfParallelism":null}"""),
                    "/identity/connect/token" when body.Contains("grant_type=refresh_token") =>
                        (RefreshStatusCode, RefreshStatusCode == 200 ? """{"access_token":"refreshed-token","refresh_token":"rotated-refresh"}""" : """{"error":"invalid_grant"}"""),
                    "/identity/connect/token" => (200, _tokenBody),
                    "/api/accounts/revision-date" => RequiredAccessToken is null || ctx.Request.Headers["Authorization"] == $"Bearer {RequiredAccessToken}"
                        ? (200, """{"RevisionDate":1700000000000}""")
                        : (401, ""),
                    _ => (404, ""),
                };

                ctx.Response.StatusCode = status;
                var bytes = Encoding.UTF8.GetBytes(response);
                // Content-Length, and no zero-length write: see FakeVaultwardenServer.RespondAsync (issue #584).
                ctx.Response.ContentLength64 = bytes.Length;
                if (bytes.Length > 0)
                    await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                ctx.Response.Close();
            }
        }

        private static string BuildKeyEncString()
        {
            var stretchedKey = BitwardenCrypto.StretchKey(BitwardenCrypto.DeriveMasterKey(Password, Email, Kdf));
            var userKey = RandomNumberGenerator.GetBytes(64);
            using var aes = Aes.Create();
            aes.Key = stretchedKey[..32];
            aes.GenerateIV();
            using var enc = aes.CreateEncryptor();
            var cipher = enc.TransformFinalBlock(userKey, 0, userKey.Length);
            var macInput = new byte[aes.IV.Length + cipher.Length];
            aes.IV.CopyTo(macInput, 0);
            cipher.CopyTo(macInput, aes.IV.Length);
            var mac = HMACSHA256.HashData(stretchedKey[32..], macInput);
            return $"2.{Convert.ToBase64String(aes.IV)}|{Convert.ToBase64String(cipher)}|{Convert.ToBase64String(mac)}";
        }

        private static int GetFreeTcpPort()
        {
            var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();
            return port;
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _listener.Close();
            _cts.Dispose();
        }
    }
}
