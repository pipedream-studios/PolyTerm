using AwesomeAssertions;
using PolyTerm.App.Vault;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The status bar's vault item (issue #487): the text, colour and actions for each provider state, and when the
/// monitor checks KeePass. The item itself is in <see cref="VaultStatusItemTests"/>.
/// </summary>
public sealed class VaultStatusTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 3, 9, 30, 0, TimeSpan.Zero);

    private static VaultStatus Bitwarden(BitwardenAuthStatus state) => BitwardenActiveVault.Describe(
        state, state == BitwardenAuthStatus.Unauthenticated ? null : "me@example.com", "https://vault.example.com", s_now);

    private static VaultStatus KeePass(KeePassConnectionState? state, string? database = null, string? error = null) =>
        KeePassActiveVault.Describe(
            state is { } s ? new KeePassStatus(s, 12546, database, error) : null, 12546, s_now);

    // ----- Bitwarden -----

    [Theory]
    [InlineData(BitwardenAuthStatus.Unlocked, "Bitwarden: Unlocked", VaultSeverity.Success, "vault.unlocked", "vault.provider")]
    [InlineData(BitwardenAuthStatus.Locked, "Bitwarden: Locked", VaultSeverity.Warning, "vault.locked", "bitwarden.unlock")]
    [InlineData(BitwardenAuthStatus.Unauthenticated, "Bitwarden: Logged out", VaultSeverity.Warning, "vault.locked", "bitwarden.logIn")]
    public void Bitwarden_EachState_HasItsText_Colour_Icon_AndClickAction(
        BitwardenAuthStatus state, string text, VaultSeverity severity, string icon, string click)
    {
        var status = Bitwarden(state);

        status.Text.Should().Be(text);
        status.Severity.Should().Be(severity);
        status.IconId.Should().Be(icon);
        status.PrimaryAction.Id.Should().Be(click);
        status.AccessibleName.Should().Contain(text);
    }

    [Fact]
    public void Bitwarden_Menus_OfferLockWhenUnlocked_UnlockWhenLocked_AndLogInWhenLoggedOut()
    {
        Bitwarden(BitwardenAuthStatus.Unlocked).MenuActions.Should().Equal(
            BitwardenActiveVault.Lock, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        Bitwarden(BitwardenAuthStatus.Locked).MenuActions.Should().Equal(
            BitwardenActiveVault.Unlock, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        Bitwarden(BitwardenAuthStatus.Unauthenticated).MenuActions.Should().Equal(
            BitwardenActiveVault.LogIn, VaultAction.Refresh, VaultAction.OpenVaultProvider);
    }

    [Fact]
    public void Bitwarden_Tooltip_NamesTheServer_TheAccount_AndWhenItWasChecked()
    {
        var tooltip = Bitwarden(BitwardenAuthStatus.Locked).Tooltip;

        tooltip.Should().Contain("https://vault.example.com").And.Contain("me@example.com")
            .And.Contain($"Last checked {s_now.ToLocalTime():T}");
    }

    [Fact]
    public void Bitwarden_WhenUnlockedButServerUnreachable_ShowsDangerStatus_AndOffersCheckAgainInPicker()
    {
        var status = BitwardenActiveVault.Describe(
            BitwardenAuthStatus.Unlocked, "me@example.com", "https://vault.example.com", s_now,
            "Could not reach the Bitwarden server to verify the session.");

        status.Text.Should().Be("Bitwarden: Unreachable");
        status.Severity.Should().Be(VaultSeverity.Danger);
        status.IconId.Should().Be(VaultStatusDescriber.ProblemIcon);
        status.PrimaryAction.Should().Be(VaultAction.OpenVaultProvider);
        status.MenuActions.Should().Equal(BitwardenActiveVault.Lock, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        status.Tooltip.Should().Contain("https://vault.example.com").And.Contain("me@example.com")
            .And.Contain("Could not reach");
        VaultStatusDescriber.PickerAction(status).Should().Be(VaultAction.Refresh);
    }

    // ----- KeePass -----

    [Theory]
    [InlineData(null, "KeePass: Checking…", VaultSeverity.Neutral, "vault.locked", "vault.provider")]
    [InlineData(KeePassConnectionState.NotPaired, "KeePass: Not paired", VaultSeverity.Warning, "vault.locked", "keepass.pair")]
    [InlineData(KeePassConnectionState.NotRunning, "KeePass: Not running", VaultSeverity.Danger, "vault.problem", "vault.provider")]
    [InlineData(KeePassConnectionState.PairingRejected, "KeePass: Pairing rejected", VaultSeverity.Danger, "vault.problem", "keepass.pair")]
    [InlineData(KeePassConnectionState.DatabaseLocked, "KeePass: Locked", VaultSeverity.Warning, "vault.locked", "vault.provider")]
    [InlineData(KeePassConnectionState.Connected, "KeePass: Connected", VaultSeverity.Success, "vault.unlocked", "vault.provider")]
    public void KeePass_EachState_HasItsText_Colour_Icon_AndClickAction(
        KeePassConnectionState? state, string text, VaultSeverity severity, string icon, string click)
    {
        var status = KeePass(state);

        status.Text.Should().Be(text);
        status.Severity.Should().Be(severity);
        status.IconId.Should().Be(icon);
        status.PrimaryAction.Id.Should().Be(click);
        status.AccessibleName.Should().Contain(text);
    }

    [Fact]
    public void KeePass_Menus_OfferPairingOnlyWhenItWouldHelp_AndForgetOnlyWhenPaired()
    {
        KeePass(null).MenuActions.Should().Equal(VaultAction.Refresh, VaultAction.OpenVaultProvider);
        KeePass(KeePassConnectionState.NotPaired).MenuActions.Should().Equal(
            KeePassActiveVault.Pair, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        KeePass(KeePassConnectionState.PairingRejected).MenuActions.Should().Equal(
            KeePassActiveVault.Pair, KeePassActiveVault.ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider);
        foreach (var state in new[] { KeePassConnectionState.NotRunning, KeePassConnectionState.DatabaseLocked, KeePassConnectionState.Connected })
        {
            KeePass(state).MenuActions.Should().Equal(
                [KeePassActiveVault.ForgetPairing, VaultAction.Refresh, VaultAction.OpenVaultProvider], state.ToString());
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
    public async Task NoExternalVault_HidesTheItem_AndHasNothingToDo(string provider)
    {
        using var monitor = TestVaults.Monitor(null, () => provider);

        await monitor.StartAsync();
        await monitor.RefreshAsync();
        await monitor.OnConnectionFailedAsync();
        await monitor.ReportStartUpAsync();

        monitor.HasStatus.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, "Bitwarden", "Bitwarden: restart to use")]
    [InlineData(null, "KeePass", "KeePass: restart to use")]
    [InlineData("KeePass", "Bitwarden", "Bitwarden: restart to use")]
    [InlineData("Bitwarden", null, "Bitwarden: restart to turn off")]
    [InlineData("KeePass", null, "KeePass: restart to turn off")]
    public void AChangedProvider_SaysARestartIsNeeded_AndOpensVaultProvider(string? active, string? saved, string text)
    {
        var status = VaultStatusDescriber.PendingRestart(active, saved);

        status.Text.Should().Be(text);
        status.Severity.Should().Be(VaultSeverity.Neutral);
        status.PrimaryAction.Should().Be(VaultAction.OpenVaultProvider);
        status.MenuActions.Should().Equal(VaultAction.OpenVaultProvider);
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
        TestVaults.KeePass(keePass.CheckAsync, () => _saved, () => _clock);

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
        KeePassActiveVault.ChangeNotice(before, after).Should().Be(notice);

    [Theory]
    [InlineData(KeePassConnectionState.NotRunning,
        "KeePass isn't answering on port 12546. Start KeePass, with the KeePassRPC plugin installed, and unlock its database. Then choose Retry.")]
    [InlineData(KeePassConnectionState.DatabaseLocked, "KeePass has no open database. Open or unlock it in KeePass, then choose Retry.")]
    [InlineData(KeePassConnectionState.NotPaired, null)]
    [InlineData(KeePassConnectionState.PairingRejected, null)]
    [InlineData(KeePassConnectionState.Connected, null)]
    public void KeePassRetryPrompt_OnlyForWhatPolyTermCantFixItself(KeePassConnectionState state, string? prompt) =>
        KeePassActiveVault.RetryPrompt(state, 12546).Should().Be(prompt);

    [Theory]
    [InlineData(BitwardenAutoUnlockResult.Unlocked, "Bitwarden unlocked automatically")]
    [InlineData(BitwardenAutoUnlockResult.ServerUnavailable, "Bitwarden couldn't unlock automatically: the vault server isn't available")]
    [InlineData(BitwardenAutoUnlockResult.Refused, "Bitwarden couldn't unlock automatically: the saved login has expired. Log in again.")]
    [InlineData(BitwardenAutoUnlockResult.Unreadable, "Bitwarden couldn't unlock automatically: the saved login is unreadable. Log in again.")]
    [InlineData(BitwardenAutoUnlockResult.NothingToTry, null)]
    [InlineData(BitwardenAutoUnlockResult.AlreadyUnlocked, null)]
    public async Task Notices_AutoUnlock_SaysHowItWent_UnlessThereWasNothingToTry(BitwardenAutoUnlockResult result, string? notice)
    {
        using var client = TestVaults.BitwardenClient();
        using var bitwarden = new BitwardenActiveVault(client, () => "me@example.com");

        (await bitwarden.ReportAutoUnlockAsync(Task.FromResult(result))).Should().Be(notice);
    }

    [Fact]
    public async Task Notices_AutoUnlockThatThrows_SaysWhy()
    {
        using var client = TestVaults.BitwardenClient();
        using var bitwarden = new BitwardenActiveVault(client, () => "me@example.com");

        var notice = await bitwarden.ReportAutoUnlockAsync(
            Task.FromException<BitwardenAutoUnlockResult>(new InvalidOperationException("keychain broke")));

        notice.Should().Be("Bitwarden couldn't unlock automatically: keychain broke");
    }

    [Fact]
    public async Task Bitwarden_StartUp_DoesNothing_BeforeTheFirstLogin()
    {
        using var client = TestVaults.BitwardenClient();
        using var bitwarden = new BitwardenActiveVault(client, () => "");

        (await bitwarden.StartUpAsync()).Should().BeNull();
    }

    [Theory]
    [InlineData("Unlocked by itself", null, "Unlocked by itself")]
    [InlineData(null, "keychain broke", "Bitwarden: keychain broke")]
    [InlineData(null, null, null)]
    public async Task Monitor_ReportsTheVaultsStartUp(string? result, string? error, string? notice)
    {
        var vault = new FakeActiveVault
        {
            StartUp = () => error is null ? Task.FromResult(result) : throw new InvalidOperationException(error),
        };
        using var monitor = TestVaults.Monitor(vault);
        var notices = new List<string>();
        monitor.AttachNotices(notices.Add);

        await monitor.ReportStartUpAsync();

        if (notice is null) notices.Should().BeEmpty();
        else notices.Should().Equal(notice);
    }

    [Fact]
    public void Monitor_ReadsTheVaultAgain_WhenItSaysItChanged_AndStopsOnDispose()
    {
        var vault = new FakeActiveVault();
        var monitor = TestVaults.Monitor(vault);
        vault.Text = "Bitwarden: Changed";
        monitor.Status!.Text.Should().Be("Bitwarden: As made");

        vault.SayChanged();
        monitor.Status!.Text.Should().Be("Bitwarden: Changed");

        monitor.Dispose();
        vault.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task Monitor_ReadsACheckThatThrows_AsNotRunning()
    {
        using var monitor = TestVaults.KeePass(_ => throw new InvalidOperationException("boom"), now: () => _clock);

        await monitor.StartAsync();

        monitor.Status!.Text.Should().Be("KeePass: Not running");
        monitor.Status.Tooltip.Should().Contain("boom");
    }

    // ----- unlock at connect (issue #490) -----

    private static readonly VaultUnavailableException s_problem = new(VaultProblem.Locked, "the provider's message");

    [Theory]
    [InlineData(KeePassConnectionState.Connected, null, null, true)]
    [InlineData(KeePassConnectionState.NotPaired, "keepass.pair", null, true)]
    [InlineData(KeePassConnectionState.PairingRejected, "keepass.pair", null, true)]
    [InlineData(KeePassConnectionState.NotRunning, null, "KeePass isn't answering on port 12546.", true)]
    [InlineData(KeePassConnectionState.DatabaseLocked, null, "KeePass has no open database.", true)]
    public async Task KeePass_Fix_PairsWhereThatHelps_AndOtherwiseAsksToRetry(
        KeePassConnectionState state, string? ran, string? asked, bool retry)
    {
        var keePass = new FakeKeePass { Result = KeePassIn(state) };
        using var vault = new KeePassActiveVault(12546, keePass.CheckAsync);
        var actions = new List<string>();
        var prompts = new List<string>();

        var result = await vault.FixAsync(s_problem,
            action => { actions.Add(action.Id); return Task.FromResult(true); },
            message => { prompts.Add(message); return Task.FromResult(true); });

        result.Should().Be(retry);
        actions.Should().Equal(ran is null ? [] : [ran]);
        if (asked is null) prompts.Should().BeEmpty();
        else prompts.Should().ContainSingle().Which.Should().StartWith(asked);
    }

    [Fact]
    public async Task Bitwarden_Fix_LogsInWhenLoggedOut_AndGivesUpIfThatDidNotWork()
    {
        using var client = TestVaults.BitwardenClient();
        using var vault = new BitwardenActiveVault(client, () => "");
        var actions = new List<VaultAction>();

        var result = await vault.FixAsync(s_problem,
            action => { actions.Add(action); return Task.FromResult(false); },
            _ => throw new InvalidOperationException("Bitwarden shouldn't ask to retry when logged out"));

        result.Should().BeFalse();
        actions.Should().Equal(BitwardenActiveVault.LogIn);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bitwarden_Fix_WhenServerIsUnreachable_AsksRetryNamingTheServer_WithoutCallingServerAgain(bool retry)
    {
        using var server = new FakeVaultwardenServer();
        server.AddAccount("me@example.com", "test-master-password");
        using var client = TestVaults.BitwardenClient(server.BaseUrl);
        using var vault = new BitwardenActiveVault(client, () => "");
        (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();

        // Fail /api/sync only while /api/accounts/revision-date stays 200: FixAsync must still prompt and not hit revision-date.
        server.SyncStatusCode = 503;
        await FluentActions.Awaiting(() => client.SyncAsync(TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>();

        var prompts = new List<string>();
        var result = await vault.FixAsync(
            new VaultUnavailableException(VaultProblem.NotRunning, "server down"),
            _ => throw new InvalidOperationException("No action was needed"),
            message => { prompts.Add(message); return Task.FromResult(retry); });

        result.Should().Be(retry);
        prompts.Should().ContainSingle().Which.Should().Contain(server.BaseUrl).And.Contain("Retry");
        server.RevisionDateCallCount.Should().Be(0, "FixAsync uses the recorded error without waiting on another request");
        vault.Describe(s_now).Text.Should().Be("Bitwarden: Unreachable");
    }

    [Fact]
    public async Task Bitwarden_Fix_WhenServerErrorWasAlreadyCleared_RetriesWithoutAsking()
    {
        using var server = new FakeVaultwardenServer();
        server.AddAccount("me@example.com", "test-master-password");
        using var client = TestVaults.BitwardenClient(server.BaseUrl);
        using var vault = new BitwardenActiveVault(client, () => "");
        (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();

        var result = await vault.FixAsync(
            new VaultUnavailableException(VaultProblem.NotRunning, "server down"),
            _ => throw new InvalidOperationException("No action was needed"),
            _ => throw new InvalidOperationException("No question was needed"));

        result.Should().BeTrue();
        vault.Describe(s_now).Text.Should().Be("Bitwarden: Unlocked");
    }

    [Fact]
    public async Task Bitwarden_Fix_WhenVaultLockedMeanwhile_OffersUnlockInsteadOfRetry()
    {
        using var server = new FakeVaultwardenServer();
        server.AddAccount("me@example.com", "test-master-password");
        using var client = TestVaults.BitwardenClient(server.BaseUrl);
        using var vault = new BitwardenActiveVault(client, () => "");
        (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();
        client.Lock();

        var actions = new List<VaultAction>();
        var result = await vault.FixAsync(
            new VaultUnavailableException(VaultProblem.NotRunning, "server down"),
            action => { actions.Add(action); return Task.FromResult(false); },
            _ => throw new InvalidOperationException("No retry prompt was needed"));

        result.Should().BeFalse();
        actions.Should().Equal(BitwardenActiveVault.Unlock);
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Locked);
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
    [InlineData(BitwardenAuthStatus.Locked, "bitwarden.unlock")]
    [InlineData(BitwardenAuthStatus.Unauthenticated, "bitwarden.logIn")]
    public void PickerAction_ForBitwarden_IsUnlockOrLogIn_AndNoneWhenUnlocked(BitwardenAuthStatus state, string? action) =>
        VaultStatusDescriber.PickerAction(Bitwarden(state))?.Id.Should().Be(action);

    [Theory]
    [InlineData(null, null)]
    [InlineData(KeePassConnectionState.NotPaired, "keepass.pair")]
    [InlineData(KeePassConnectionState.PairingRejected, "keepass.pair")]
    [InlineData(KeePassConnectionState.NotRunning, "vault.refresh")]
    [InlineData(KeePassConnectionState.DatabaseLocked, "vault.refresh")]
    [InlineData(KeePassConnectionState.Connected, null)]
    public void PickerAction_ForKeePass_IsPair_OrCheckAgainForWhatsFixedInKeePass(KeePassConnectionState? state, string? action)
    {
        var picked = VaultStatusDescriber.PickerAction(KeePass(state, "Work"));

        (picked?.Id).Should().Be(action);
    }

    [Fact]
    public void PickerLabel_IsTheMenusText_ButCheckAgainForRefresh()
    {
        VaultStatusDescriber.PickerLabel(VaultAction.Refresh).Should().Be("Check Again");
        VaultStatusDescriber.PickerLabel(BitwardenActiveVault.Unlock).Should().Be("Unlock…");
        VaultStatusDescriber.PickerLabel(KeePassActiveVault.Pair).Should().Be("Pair with KeePass…");
    }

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
        using var monitor = TestVaults.Monitor(null, () => _saved, () => _clock);

        monitor.Status!.Text.Should().Be("Bitwarden: restart to use");
        monitor.ProviderStatus.Should().BeNull();
        monitor.ProviderId.Should().BeNull();
    }

    [Fact]
    public void Monitor_ForBitwarden_ReadsTheClientsState()
    {
        using var client = TestVaults.BitwardenClient();
        using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => ""), now: () => _clock);

        monitor.ProviderId.Should().Be("bitwarden");
        monitor.Status!.Text.Should().Be("Bitwarden: Logged out");
        monitor.Status.Tooltip.Should().Contain("https://vault.example.com");
    }

    // ----- Bitwarden session verification on Refresh (issue #500) -----

    [Fact]
    public async Task Monitor_Refresh_VerifiesBitwardenSession_AndLocksWhenServerRefusesRefresh()
    {
        using var server = new FakeVaultwardenServer();
        server.AddAccount("me@example.com", "test-master-password");
        using var client = TestVaults.BitwardenClient(server.BaseUrl);
        using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => ""), now: () => _clock);

        (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");

        // Expire the access token while allowing refresh: Refresh Status refreshes silently and stays Unlocked.
        server.RequiredAccessToken = "refreshed-access-token";
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");

        // Now revoke the session so refresh is refused: Refresh Status detects it and transitions to Locked.
        server.Deauthorise();
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Locked");
    }

    [Fact]
    public async Task Monitor_Refresh_MarksBitwardenUnreachableOnServerError_AndRecoversOnceServerAnswers()
    {
        using var server = new FakeVaultwardenServer();
        server.AddAccount("me@example.com", "test-master-password");
        using var client = TestVaults.BitwardenClient(server.BaseUrl);
        using var monitor = TestVaults.Monitor(new BitwardenActiveVault(client, () => ""), now: () => _clock);

        (await client.LoginAsync("me@example.com", "test-master-password", null, TestContext.Current.CancellationToken))
            .Success.Should().BeTrue();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");

        server.RevisionDateStatusCode = 503;
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Unreachable");
        monitor.Status.IsDanger.Should().BeTrue();
        client.CheckStatus().Should().Be(BitwardenAuthStatus.Unlocked);

        server.RevisionDateStatusCode = 200;
        await monitor.RefreshAsync();
        monitor.Status!.Text.Should().Be("Bitwarden: Unlocked");
        monitor.Status.IsSuccess.Should().BeTrue();
    }
}
