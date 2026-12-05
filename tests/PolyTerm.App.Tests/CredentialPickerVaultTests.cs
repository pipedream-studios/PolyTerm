using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.Vault;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The credential picker's vault state (issue #491): the status bar item's state, colour and fitting action above the
/// list while the vault's provider is selected, and the list filling once an action from there makes the vault usable.
/// </summary>
public sealed class CredentialPickerVaultTests
{
    private static readonly CredentialSummary Entry =
        new() { ProviderId = "keepass", ItemRef = "1", DisplayName = "prod-server", Username = "root" };

    /// <summary>A KeePass that answers its state check with <see cref="State"/>, and whose provider is usable once connected.</summary>
    private sealed class FakeKeePass
    {
        public KeePassConnectionState State { get; set; }
        public int Checks { get; private set; }
        public Mock<ICredentialProvider> Provider { get; } = new();

        public FakeKeePass(KeePassConnectionState state)
        {
            State = state;
            Provider.Setup(p => p.ProviderId).Returns("keepass");
            Provider.Setup(p => p.DisplayName).Returns("KeePass (KeePassRPC)");
            Provider.Setup(p => p.IsAvailableAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => State is KeePassConnectionState.Connected or KeePassConnectionState.DatabaseLocked);
            Provider.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => State == KeePassConnectionState.Connected ? [Entry] : []);
        }

        public Task<KeePassStatus> CheckAsync(CancellationToken ct)
        {
            Checks++;
            return Task.FromResult(new KeePassStatus(State, 12546, State == KeePassConnectionState.Connected ? "Work" : null));
        }
    }

    private static VaultStatusMonitor KeePassMonitor(FakeKeePass keePass, string saved = "KeePass") =>
        new("KeePass", () => saved, null, keePass.CheckAsync, 12546, () => DateTimeOffset.Now, action => action());

    private static Mock<ICredentialProvider> Keychain()
    {
        var keychain = new Mock<ICredentialProvider>();
        keychain.Setup(p => p.ProviderId).Returns("os-keychain");
        keychain.Setup(p => p.DisplayName).Returns("OS keychain");
        keychain.Setup(p => p.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        keychain.Setup(p => p.BrowseAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        return keychain;
    }

    private static async Task<CredentialPickerDialog> OpenAsync(
        VaultStatusMonitor monitor, Func<VaultAction, Window, Task<bool>>? runAction, params ICredentialProvider[] providers)
    {
        var picker = new CredentialPickerDialog(providers, vault: new CredentialPickerVault(monitor, runAction ?? ((_, _) => Task.FromResult(false))));
        await SettleAsync();
        return picker;
    }

    private static async Task SettleAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Dispatcher.UIThread.RunJobs();
    }

    private static Grid Strip(CredentialPickerDialog picker) => picker.FindControl<Grid>("VaultStrip")!;
    private static string? StateText(CredentialPickerDialog picker) => picker.FindControl<TextBlock>("VaultText")!.Text;
    private static Button ActionButton(CredentialPickerDialog picker) => picker.FindControl<Button>("VaultActionButton")!;
    private static IReadOnlyList<CredentialSummary> Listed(CredentialPickerDialog picker) =>
        (picker.FindControl<ListBox>("ItemsList")!.ItemsSource as IEnumerable<CredentialSummary>)?.ToList() ?? [];

    private static async Task ClickActionAsync(CredentialPickerDialog picker)
    {
        ActionButton(picker).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await SettleAsync();
    }

    [AvaloniaTheory]
    [InlineData(KeePassConnectionState.NotPaired, "KeePass: Not paired", "warning", "Pair with KeePass…")]
    [InlineData(KeePassConnectionState.PairingRejected, "KeePass: Pairing rejected", "danger", "Pair with KeePass…")]
    [InlineData(KeePassConnectionState.NotRunning, "KeePass: Not running", "danger", "Check Again")]
    [InlineData(KeePassConnectionState.DatabaseLocked, "KeePass: Locked", "warning", "Check Again")]
    [InlineData(KeePassConnectionState.Connected, "KeePass: Connected", "success", null)]
    public async Task EachKeePassState_ShowsTheItemsText_Colour_AndTheActionThatFits(
        KeePassConnectionState state, string text, string colour, string? action)
    {
        var keePass = new FakeKeePass(state);
        using var monitor = KeePassMonitor(keePass);

        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);

        Strip(picker).IsVisible.Should().BeTrue();
        StateText(picker).Should().Be(text);
        picker.FindControl<ContentControl>("VaultState")!.Classes.Should().Contain(colour);
        ActionButton(picker).IsVisible.Should().Be(action is not null);
        if (action is not null) ActionButton(picker).Content.Should().Be(action);
    }

    [AvaloniaFact]
    public async Task LoggedOutBitwarden_ShowsLogIn()
    {
        using var client = new BitwardenApiClient(
            new BitwardenProviderOptions { BaseUrl = "https://vault.example.com" },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);
        using var monitor = new VaultStatusMonitor("Bitwarden", () => "Bitwarden", client, null, 0, () => DateTimeOffset.Now, action => action());
        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns("bitwarden");
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        provider.Setup(p => p.IsAvailableAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var picker = await OpenAsync(monitor, null, provider.Object);

        StateText(picker).Should().Be("Bitwarden: Logged out");
        picker.FindControl<ContentControl>("VaultState")!.Classes.Should().Contain("warning");
        ActionButton(picker).Content.Should().Be("Log In…");
        picker.FindControl<TextBlock>("StatusText")!.Text.Should().Be("Bitwarden is not reachable or unlocked right now.");
    }

    [AvaloniaFact]
    public async Task OpeningOnKeePass_ChecksIt_SoTheStateIsCurrent()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotRunning);
        using var monitor = KeePassMonitor(keePass);
        await monitor.StartAsync();
        keePass.State = KeePassConnectionState.Connected;

        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);

        keePass.Checks.Should().Be(2);
        StateText(picker).Should().Be("KeePass: Connected");
        Listed(picker).Should().ContainSingle();
    }

    [AvaloniaFact]
    public async Task TheStrip_ShowsOnlyForTheVaultsProvider()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.Connected);
        using var monitor = KeePassMonitor(keePass);

        var picker = await OpenAsync(monitor, null, Keychain().Object, keePass.Provider.Object);
        Strip(picker).IsVisible.Should().BeFalse();

        picker.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 1;
        await SettleAsync();
        Strip(picker).IsVisible.Should().BeTrue();

        picker.FindControl<ComboBox>("ProviderCombo")!.SelectedIndex = 0;
        await SettleAsync();
        Strip(picker).IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task WithNoVault_ThereIsNoStrip()
    {
        var picker = new CredentialPickerDialog([Keychain().Object]);
        await SettleAsync();

        Strip(picker).IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task APendingRestart_StillShowsTheVaultsOwnState()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.Connected);
        using var monitor = KeePassMonitor(keePass, saved: "None");

        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);

        StateText(picker).Should().Be("KeePass: Connected");
    }

    [AvaloniaFact]
    public async Task PairingFromThePicker_OpensOverIt_AndFillsTheList()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotPaired);
        using var monitor = KeePassMonitor(keePass);
        var asked = new List<(VaultAction Action, Window Owner)>();
        CredentialPickerDialog? picker = null;
        picker = await OpenAsync(monitor, async (action, owner) =>
        {
            asked.Add((action, owner));
            keePass.State = KeePassConnectionState.Connected; // paired
            await monitor.RefreshAsync(); // as MainWindow.RunVaultActionAsync does
            return true;
        }, keePass.Provider.Object);
        Listed(picker).Should().BeEmpty();

        await ClickActionAsync(picker);

        asked.Should().Equal((VaultAction.KeePassPair, (Window)picker));
        StateText(picker).Should().Be("KeePass: Connected");
        ActionButton(picker).IsVisible.Should().BeFalse();
        Listed(picker).Should().ContainSingle().Which.DisplayName.Should().Be("prod-server");
    }

    [AvaloniaFact]
    public async Task CheckAgain_AfterKeePassStarts_FillsTheList()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotRunning);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, async (action, _) =>
        {
            action.Should().Be(VaultAction.Refresh);
            await monitor.RefreshAsync();
            return true;
        }, keePass.Provider.Object);
        picker.FindControl<TextBlock>("StatusText")!.Text.Should().Be("KeePass (KeePassRPC) is not reachable or unlocked right now.");

        keePass.State = KeePassConnectionState.Connected; // started in KeePass
        await ClickActionAsync(picker);

        StateText(picker).Should().Be("KeePass: Connected");
        Listed(picker).Should().ContainSingle();
    }

    /// <summary>A locked KeePass database still accepts PolyTerm's pairing, so the list loads, empty, before the unlock.</summary>
    [AvaloniaFact]
    public async Task CheckAgain_AfterTheDatabaseIsUnlocked_FillsTheEmptyList()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.DatabaseLocked);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, async (_, _) =>
        {
            await monitor.RefreshAsync();
            return true;
        }, keePass.Provider.Object);
        picker.FindControl<TextBlock>("StatusText")!.Text.Should().Be("No entries found.");

        keePass.State = KeePassConnectionState.Connected; // unlocked in KeePass
        await ClickActionAsync(picker);

        Listed(picker).Should().ContainSingle();
    }

    /// <summary>Found testing on Windows: Locked to Not running used to leave "No entries found." under the list.</summary>
    [AvaloniaFact]
    public async Task TheLineUnderTheList_FollowsAStateChange_ThatDoesntMakeTheVaultUsable()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.DatabaseLocked);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, async (_, _) =>
        {
            await monitor.RefreshAsync();
            return true;
        }, keePass.Provider.Object);
        picker.FindControl<TextBlock>("StatusText")!.Text.Should().Be("No entries found.");

        keePass.State = KeePassConnectionState.NotRunning; // KeePass closed
        await ClickActionAsync(picker);

        StateText(picker).Should().Be("KeePass: Not running");
        picker.FindControl<TextBlock>("StatusText")!.Text.Should().Be("KeePass (KeePassRPC) is not reachable or unlocked right now.");
    }

    [AvaloniaFact]
    public async Task ACheckThatFindsNoChange_DoesntLoadTheListAgain()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.Connected);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);
        Listed(picker).Should().ContainSingle();

        await monitor.OnConnectionFailedAsync();
        await SettleAsync();

        keePass.Provider.Verify(p => p.BrowseAsync(It.IsAny<CancellationToken>()), Times.Once);
        Listed(picker).Should().ContainSingle();
    }

    /// <summary>Opening checks KeePass alongside asking the provider; the check moving "Checking…" on doesn't load the list twice.</summary>
    [AvaloniaFact]
    public async Task Opening_LoadsTheListOnce()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotRunning);
        using var monitor = KeePassMonitor(keePass);

        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);

        StateText(picker).Should().Be("KeePass: Not running");
        keePass.Provider.Verify(p => p.IsAvailableAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [AvaloniaFact]
    public async Task ACancelledAction_LeavesThePickerAsItWas()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotPaired);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, (_, _) => Task.FromResult(false), keePass.Provider.Object);

        await ClickActionAsync(picker);

        StateText(picker).Should().Be("KeePass: Not paired");
        ActionButton(picker).IsEnabled.Should().BeTrue();
        keePass.Provider.Verify(p => p.IsAvailableAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Bitwarden's start-up unlock, or KeePass found connected by a check, while the picker is open.</summary>
    [AvaloniaFact]
    public async Task TheVaultBecomingUsableWhileOpen_FillsTheList()
    {
        var keePass = new FakeKeePass(KeePassConnectionState.NotRunning);
        using var monitor = KeePassMonitor(keePass);
        var picker = await OpenAsync(monitor, null, keePass.Provider.Object);
        Listed(picker).Should().BeEmpty();

        keePass.State = KeePassConnectionState.Connected;
        await monitor.OnConnectionFailedAsync();
        await SettleAsync();

        StateText(picker).Should().Be("KeePass: Connected");
        Listed(picker).Should().ContainSingle();
    }
}
