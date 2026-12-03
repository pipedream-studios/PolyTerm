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
        var second = monitor.RefreshAsync();
        keePass.Gate.SetResult();
        await Task.WhenAll(first, second);

        keePass.Checks.Should().Be(1);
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
}
