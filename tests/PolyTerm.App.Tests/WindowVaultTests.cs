using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using PolyTerm.App.Vault;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// What the main window does about the vault and the Linux keyring: their status bar items, the menu, the credential
/// picker and offering a fix when a connect fails. Above all, which window each dialog opens over.
/// </summary>
[Collection("AppSettings")]
public sealed class WindowVaultTests : IDisposable
{
    private static readonly VaultAction s_unlock = new("test.unlock", "Unlock…");

    private readonly LogLines _log = new();
    private readonly List<(VaultAction Action, Window Owner)> _ran = [];
    private VaultStatusMonitor? _vault;
    private KeyringStatusMonitor? _keyring;

    public void Dispose()
    {
        _vault?.Dispose();
        _keyring?.Dispose();
    }

    /// <summary>Keeps every line logged, with its category.</summary>
    private sealed class LogLines : ILoggerProvider
    {
        public List<string> Lines { get; } = [];
        public ILogger CreateLogger(string categoryName) => new Category(this, categoryName);
        public void Dispose() { }

        private sealed class Category(LogLines log, string name) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                log.Lines.Add($"{logLevel} {name}: {formatter(state, exception)} ({exception?.Message})");
        }
    }

    private sealed class FakeKeyring(KeyringProblem problem) : IKeyringService
    {
        public Func<Task<bool>> Unlock { get; init; } = () => Task.FromResult(true);
        public int Checks { get; private set; }

        public Task<KeyringState> CheckAsync(CancellationToken ct = default)
        {
            Checks++;
            return Task.FromResult(new KeyringState(problem));
        }

        public Task<bool> UnlockAsync(CancellationToken ct = default) => Unlock();
    }

    /// <summary>A vault that keeps the actions it's asked to run, and says each one went ahead unless told otherwise.</summary>
    private FakeActiveVault Vault(bool goesAhead = true, VaultAction? logIn = null, VaultAction? primary = null,
        Func<VaultUnavailableException, Func<VaultAction, Task<bool>>, Func<string, Task<bool>>, Task<bool>>? fix = null) => new()
    {
        LogIn = logIn,
        Primary = primary ?? VaultAction.OpenVaultProvider,
        Fix = fix ?? ((_, _, _) => Task.FromResult(false)),
        Run = (action, owner, notice) =>
        {
            _ran.Add((action, owner));
            notice("the vault's own notice");
            return Task.FromResult(goesAhead);
        },
    };

    private MainWindowHost Host(ActiveVault? vault = null, IKeyringService? keyring = null)
    {
        _vault = vault is null ? null : TestVaults.Monitor(vault);
        _keyring = keyring is null ? null : new KeyringStatusMonitor(keyring, () => DateTimeOffset.Now, action => action());

        var provider = new Mock<ICredentialProvider>();
        provider.Setup(p => p.ProviderId).Returns(BitwardenVault.Instance.Id);
        provider.Setup(p => p.DisplayName).Returns("Bitwarden");
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns(ConnectionEditor.RdpVncAndSsh);
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());

        var host = new MainWindowHost(services =>
        {
            services.AddLogging(logging => logging.AddProvider(_log));
            services.AddSingleton(store.Object);
            services.AddSingleton(registry.Object);
            services.AddSingleton(provider.Object);
            services.AddSingleton<IBundledX11ServerProvider>(NullBundledX11ServerProvider.Instance);
        }, _vault, _keyring);
        (vault as FakeActiveVault)?.Asked.Clear(); // The checks as the window opens.
        return host;
    }

    private static T Dialog<T>(MainWindowHost host, Window? over = null) where T : Window
    {
        host.Settle();
        return (over ?? host.Window).OwnedWindows.OfType<T>().Should().ContainSingle().Subject;
    }

    private static void Press(MainWindowHost host, Window dialog, string button)
    {
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == button)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Settle();
    }

    private static void ClickItem(MainWindowHost host, string item)
    {
        host.Window.FindControl<VaultStatusItem>(item)!.FindControl<Button>("ItemButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Settle();
    }

    /// <summary>Chooses from a status bar item's right-click menu.</summary>
    private static void ChooseFrom(MainWindowHost host, string item, VaultAction action)
    {
        var control = host.Window.FindControl<VaultStatusItem>(item)!;
        control.FillMenu().Should().BeTrue();
        var menu = control.FindControl<Button>("ItemButton")!.ContextMenu!;
        menu.Items.OfType<MenuItem>().Single(i => (string)i.Header! == action.Label).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        host.Settle();
    }

    // ----- The vault's status bar item and the menu -----

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void VaultProvider_OpensOverTheMainWindow_AndTheVaultIsCheckedOnceItCloses(bool fromTheMenu)
    {
        var vault = Vault();
        using var host = Host(vault);
        if (fromTheMenu) host.Choose("action.vault.settings");
        else ClickItem(host, "VaultStatus");

        var window = Dialog<VaultSettingsWindow>(host);
        window.IsDialog.Should().BeTrue();
        vault.Asked.Should().BeEmpty();

        window.Close();
        host.Settle();
        vault.Asked.Should().Equal("check");
        _ran.Should().BeEmpty("no vault owns this action");
    }

    [AvaloniaFact]
    public void VaultProvider_OpensWithNoVaultInUse()
    {
        using var host = Host();
        host.Choose("action.vault.settings");
        Dialog<VaultSettingsWindow>(host).Close();
        host.Settle();
        host.Vm.ConnectionError.Should().BeNull();
    }

    [AvaloniaFact]
    public void TheMenusLogIn_RunsTheVaultsOwn_OverTheMainWindow()
    {
        var vault = Vault(logIn: s_unlock);
        using var host = Host(vault);
        host.Choose("action.vault.bitwardenLogin");

        _ran.Should().Equal((s_unlock, host.Window));
        vault.Asked.Should().Equal("check");
        host.Vm.StatusNotice.Should().Be("the vault's own notice");
    }

    [AvaloniaFact]
    public void TheMenusLogIn_DoesNothing_ForAVaultWithoutOne()
    {
        var vault = Vault();
        using var host = Host(vault);
        host.Choose("action.vault.bitwardenLogin");
        _ran.Should().BeEmpty();
        vault.Asked.Should().BeEmpty();
    }

    [AvaloniaFact]
    public async Task Refresh_AsksTheVaultWhetherItStillHolds_AndOtherActionsOnlyCheck()
    {
        var vault = Vault();
        using var host = Host(vault);

        (await host.Window.Vault.RunVaultActionAsync(VaultAction.Refresh)).Should().BeTrue();
        vault.Asked.Should().Equal("verify", "check");
        _ran.Should().BeEmpty();

        vault.Asked.Clear();
        (await host.Window.Vault.RunVaultActionAsync(s_unlock)).Should().BeTrue();
        vault.Asked.Should().Equal("check");
    }

    [AvaloniaFact]
    public async Task AnActionThatDoesNotGoAhead_SaysSo_AndTheVaultIsStillChecked()
    {
        var vault = Vault(goesAhead: false);
        using var host = Host(vault);
        (await host.Window.Vault.RunVaultActionAsync(s_unlock)).Should().BeFalse();
        vault.Asked.Should().Equal("check");

        using var without = Host();
        (await without.Window.Vault.RunVaultActionAsync(s_unlock)).Should().BeFalse("there's no vault to run it");
    }

    [AvaloniaFact]
    public async Task AnActionThatFails_ShowsANotice_IsLogged_AndDoesNotThrow()
    {
        var vault = new FakeActiveVault { Run = (_, _, _) => throw new InvalidOperationException("no luck") };
        using var host = Host(vault);

        (await host.Window.Vault.RunVaultActionAsync(s_unlock)).Should().BeFalse();

        host.Vm.StatusNotice.Should().Be("Unlock failed: no luck");
        _log.Lines.Should().Equal("Warning PolyTerm.App.Views.MainWindow: Vault action test.unlock failed. (no luck)");
        vault.Asked.Should().BeEmpty();
    }

    // ----- The credential picker -----

    /// <summary>The picker opens over the dialog it was opened from, and the vault's own dialogs over the picker (issue #491).</summary>
    [AvaloniaTheory]
    [InlineData("new")]
    [InlineData("edit")]
    [InlineData("folder")]
    public void AVaultActionFromTheCredentialPicker_RunsOverThePicker(string from)
    {
        var vault = Vault(primary: s_unlock);
        using var host = Host(vault);
        Window dialog;
        switch (from)
        {
            case "new":
                host.PressNewConnection();
                dialog = Dialog<NewConnectionWindow>(host);
                _ = ((NewConnectionViewModel)dialog.DataContext!).OpenCredentialPickerAsync!();
                break;
            case "edit":
                host.Vm.ConnectionTree.RequestEdit(new ConnectionProfile { Name = "one", ProtocolId = "ssh" });
                dialog = Dialog<NewConnectionWindow>(host);
                _ = ((NewConnectionViewModel)dialog.DataContext!).OpenCredentialPickerAsync!();
                break;
            default:
                host.Vm.ConnectionTree.RequestEdit(new ConnectionProfile { Name = "one", IsFolder = true, ProtocolId = "" });
                dialog = Dialog<EditFolderWindow>(host);
                _ = ((EditFolderViewModel)dialog.DataContext!).OpenCredentialPickerAsync!();
                break;
        }

        var picker = Dialog<CredentialPickerDialog>(host, over: dialog);
        vault.Asked.Clear();
        picker.FindControl<Button>("VaultActionButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        host.Settle();
        _ran.Should().Equal((s_unlock, picker));
        vault.Asked.Should().Equal("check");

        // The one window that no vault opens itself.
        var pickerVault = dialog is EditFolderWindow folder ? folder.PickerVault : ((NewConnectionWindow)dialog).PickerVault;
        _ = pickerVault!.RunAction(VaultAction.OpenVaultProvider, picker);
        Dialog<VaultSettingsWindow>(host, over: picker).Close();
        host.Window.OwnedWindows.Should().Equal(dialog);
        picker.Close();
        dialog.Close();
    }

    [AvaloniaFact]
    public async Task TheVaultsOwnAction_GetsTheWindowItWasStartedFrom()
    {
        using var host = Host(Vault());
        host.PressNewConnection();
        var dialog = Dialog<NewConnectionWindow>(host);

        (await dialog.PickerVault!.RunAction(s_unlock, dialog)).Should().BeTrue();

        _ran.Should().Equal((s_unlock, dialog));
        dialog.PickerVault.Monitor.Should().BeSameAs(_vault);
        dialog.Close();
    }

    [AvaloniaFact]
    public void ThePicker_HasNoVaultPart_WithoutAVaultInUse()
    {
        using var host = Host();
        host.PressNewConnection();
        var dialog = Dialog<NewConnectionWindow>(host);
        dialog.PickerVault.Should().BeNull();
        dialog.Close();
    }

    // ----- Offering to fix the vault when a connect fails -----

    private static VaultUnavailableException Problem => new(VaultProblem.Locked, "locked");

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVaultThatCanFixItself_RunsItsActionOverTheMainWindow(bool goesAhead)
    {
        var vault = Vault(goesAhead, fix: (_, run, _) => run(s_unlock));
        using var host = Host(vault);

        (await host.Vm.ConnectionTree.FixVault!(Problem)).Should().Be(goesAhead);

        _ran.Should().Equal((s_unlock, host.Window));
        vault.Asked.Should().Equal("check");
    }

    [AvaloniaTheory]
    [InlineData("Retry", true)]
    [InlineData("Cancel", false)]
    public async Task AVaultTheUserHasToFix_OffersRetry_OverTheMainWindow(string answer, bool again)
    {
        var vault = Vault(fix: (_, _, askRetry) => askRetry("Start it."));
        using var host = Host(vault);

        var fix = host.Vm.ConnectionTree.FixVault!(Problem);
        var question = Dialog<ConfirmDialog>(host);
        question.Title.Should().Be("Bitwarden");
        question.FindControl<TextBlock>("MessageLabel")!.Text.Should().Be("Start it.");
        Press(host, question, answer);

        (await fix).Should().Be(again);
        vault.Asked.Should().Equal(again ? ["verify", "check"] : []);
    }

    [AvaloniaFact]
    public async Task AFixThatFails_IsLogged_AndCountsAsCancelled()
    {
        using var host = Host(new FakeActiveVault { Fix = (_, _, _) => throw new InvalidOperationException("no luck") });

        (await host.Vm.ConnectionTree.FixVault!(Problem)).Should().BeFalse();

        _log.Lines.Should().Equal("Warning PolyTerm.App.Views.MainWindow: Offering to fix the vault (Locked) failed. (no luck)");
        host.Vm.StatusNotice.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task WithNoVaultInUse_ThereIsNothingToFix()
    {
        using var host = Host();
        (await host.Vm.ConnectionTree.FixVault!(Problem)).Should().BeFalse();
    }

    // ----- The keyring's status bar item -----

    [AvaloniaTheory]
    [InlineData(true, "Keyring unlocked")]
    [InlineData(false, null)]
    public void UnlockKeyring_SaysSoOnlyIfItWasUnlocked_AndChecksAgain(bool unlocked, string? notice)
    {
        var keyring = new FakeKeyring(KeyringProblem.Locked) { Unlock = () => Task.FromResult(unlocked) };
        using var host = Host(keyring: keyring);
        var before = keyring.Checks;

        ClickItem(host, "KeyringStatus");

        host.Vm.StatusNotice.Should().Be(notice);
        keyring.Checks.Should().Be(before + 1);
    }

    [AvaloniaFact]
    public void AnUnlockThatFails_ShowsANotice_AndIsLogged()
    {
        var keyring = new FakeKeyring(KeyringProblem.Locked) { Unlock = () => throw new InvalidOperationException("no luck") };
        using var host = Host(keyring: keyring);
        var before = keyring.Checks;

        ClickItem(host, "KeyringStatus");

        host.Vm.StatusNotice.Should().Be("Unlock Keyring failed: no luck");
        _log.Lines.Should().Equal("Warning PolyTerm.App.Views.MainWindow: Keyring action keyring.unlock failed. (no luck)");
        keyring.Checks.Should().Be(before);
    }

    [AvaloniaTheory]
    [InlineData("Check Again", 1)]
    [InlineData("Cancel", 0)]
    public async Task WhatToDo_ExplainsOverTheMainWindow_AndChecksOnlyIfAsked(string answer, int checks)
    {
        var keyring = new FakeKeyring(KeyringProblem.SecretToolMissing);
        using var host = Host(keyring: keyring);

        var action = host.Window.Vault.RunKeyringActionAsync(VaultAction.KeyringHelp);
        var help = Dialog<ConfirmDialog>(host);
        help.Title.Should().Be("Linux Keyring");
        help.FindControl<TextBlock>("MessageLabel")!.Text.Should().Be(KeyringStatusDescriber.Help(_keyring!.State!));
        var before = keyring.Checks;
        Press(host, help, answer);
        await action;

        keyring.Checks.Should().Be(before + checks + 1, "the window checks as well when it gets the focus back");
    }

    [AvaloniaFact]
    public void RefreshFromTheKeyringsMenu_OnlyChecks()
    {
        var keyring = new FakeKeyring(KeyringProblem.NoDefaultKeyring);
        using var host = Host(keyring: keyring);
        var before = keyring.Checks;
        ChooseFrom(host, "KeyringStatus", VaultAction.Refresh);
        keyring.Checks.Should().Be(before + 1);
        host.Window.OwnedWindows.Should().BeEmpty();
    }
}
